using System.Diagnostics;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace JustDownIt.Core.Automation;

/// <summary>
/// Executes post-download pipeline: Windows Defender CLI scan, safe archive extraction
/// (.zip, .rar, .7z via SharpCompress), and auto-move.
/// </summary>
public sealed class PostProcessor : IPostProcessor
{
    private static readonly HashSet<string> SupportedArchives = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z"
    };

    private readonly ILogger<PostProcessor> _logger;
    private readonly Func<string, string, CancellationToken, Task<int>> _processRunner;
    private readonly Func<string?> _defenderPathResolver;

    public PostProcessor(
        ILogger<PostProcessor> logger,
        Func<string, string, CancellationToken, Task<int>>? processRunner = null,
        Func<string?>? defenderPathResolver = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _processRunner = processRunner ?? RunProcessAsync;
        _defenderPathResolver = defenderPathResolver ?? ResolveDefenderCliPath;
    }

    public async Task<PostProcessResult> ExecuteAsync(
        DownloadItem item,
        PostProcessOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(options);

        var currentPath = item.FinalPath;
        if (string.IsNullOrWhiteSpace(currentPath) || !File.Exists(currentPath))
        {
            return new PostProcessResult(false, null, false, null, currentPath, "Target file not found.");
        }

        var virusScanExecuted = false;
        bool? virusScanClean = null;

        if (options.ScanWithWindowsDefender)
        {
            var mpCmdRun = _defenderPathResolver();
            if (!string.IsNullOrWhiteSpace(mpCmdRun))
            {
                virusScanExecuted = true;
                var safePath = Path.GetFullPath(currentPath).Replace("\"", string.Empty, StringComparison.Ordinal);
                var args = $"-Scan -ScanType 3 -File \"{safePath}\"";
                var exitCode = await _processRunner(mpCmdRun, args, ct).ConfigureAwait(false);
                virusScanClean = exitCode == 0;

                if (exitCode != 0)
                {
                    return new PostProcessResult(
                        Extracted: false,
                        ExtractedDirectory: null,
                        VirusScanExecuted: true,
                        VirusScanClean: false,
                        FinalPathAfterMove: currentPath,
                        DiagnosticMessage: $"Windows Defender flagged file (exit code {exitCode}); post-processing halted.");
                }
            }
            else if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("MpCmdRun.exe not located; skipping Windows Defender CLI scan.");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.AutoMoveDirectory))
        {
            var destDir = Path.GetFullPath(options.AutoMoveDirectory);
            Directory.CreateDirectory(destDir);
            var destPath = GetUniquePath(Path.Combine(destDir, Path.GetFileName(currentPath)));
            await MoveFileAsync(currentPath, destPath, ct).ConfigureAwait(false);
            currentPath = destPath;
        }

        var extracted = false;
        string? extractedDir = null;

        if (options.AutoExtractArchives && SupportedArchives.Contains(Path.GetExtension(currentPath)))
        {
            var parentDir = Path.GetDirectoryName(currentPath) ?? AppContext.BaseDirectory;
            var folderName = Path.GetFileNameWithoutExtension(currentPath);
            extractedDir = Path.Combine(parentDir, string.IsNullOrWhiteSpace(folderName) ? "Extracted" : folderName);
            Directory.CreateDirectory(extractedDir);

            await ExtractSafelyAsync(currentPath, extractedDir, ct).ConfigureAwait(false);
            extracted = true;
        }

        return new PostProcessResult(
            Extracted: extracted,
            ExtractedDirectory: extractedDir,
            VirusScanExecuted: virusScanExecuted,
            VirusScanClean: virusScanClean,
            FinalPathAfterMove: currentPath,
            DiagnosticMessage: null);
    }

    private static async Task MoveFileAsync(string sourcePath, string destPath, CancellationToken ct)
    {
        var sourceRoot = Path.GetPathRoot(Path.GetFullPath(sourcePath));
        var destRoot = Path.GetPathRoot(Path.GetFullPath(destPath));
        if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(sourcePath, destPath);
            return;
        }

        // Cross-volume move: stream copy asynchronously with CancellationToken, then remove source.
        var tempDest = destPath + ".jdi.moving";
        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 262_144, useAsync: true))
            await using (var dst = new FileStream(tempDest, FileMode.Create, FileAccess.Write, FileShare.None, 262_144, useAsync: true))
            {
                await src.CopyToAsync(dst, 262_144, ct).ConfigureAwait(false);
                await dst.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempDest, destPath, overwrite: true);
            File.Delete(sourcePath);
        }
        catch
        {
            if (File.Exists(tempDest))
            {
                try
                {
                    File.Delete(tempDest);
                }
                catch (IOException)
                {
                    // Best-effort temp cleanup.
                }
            }

            throw;
        }
    }

    private const long MaxSafeExtractBytes = 50L * 1024 * 1024 * 1024; // 50 GB zip-bomb ceiling

    private static async Task ExtractSafelyAsync(string archivePath, string destinationDir, CancellationToken ct)
    {
        var fullDestDir = Path.GetFullPath(destinationDir);
        var fullDestPrefix = fullDestDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullDestDir
            : fullDestDir + Path.DirectorySeparatorChar;

        using var archive = ArchiveFactory.Open(archivePath);

        long totalUncompressedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
            {
                continue;
            }

            var targetPath = Path.GetFullPath(Path.Combine(fullDestDir, entry.Key));
            if (!targetPath.StartsWith(fullDestPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Archive entry '{entry.Key}' escapes destination directory.");
            }

            if (entry.Size > 0)
            {
                totalUncompressedBytes += entry.Size;
                if (totalUncompressedBytes > MaxSafeExtractBytes)
                {
                    throw new InvalidOperationException("Archive uncompressed size exceeds safety ceiling (possible zip bomb).");
                }
            }
        }

        // Verify available disk space before extraction (keep 100 MB safety headroom)
        var root = Path.GetPathRoot(fullDestDir);
        if (!string.IsNullOrWhiteSpace(root) && totalUncompressedBytes > 0)
        {
            try
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < totalUncompressedBytes + (100L * 1024 * 1024))
                {
                    throw new IOException($"Insufficient free disk space to extract archive ({totalUncompressedBytes / (1024 * 1024)} MB required).");
                }
            }
            catch (ArgumentException)
            {
                // Ignore UNC paths where DriveInfo is not applicable.
            }
        }

        await archive.WriteToDirectoryAsync(
            fullDestDir,
            new ExtractionOptions
            {
                ExtractFullPath = true,
                Overwrite = true
            },
            progress: null,
            cancellationToken: ct).ConfigureAwait(false);
    }

    public static string? ResolveDefenderCliPath()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var classic = Path.Combine(programFiles, "Windows Defender", "MpCmdRun.exe");
        if (File.Exists(classic))
        {
            return classic;
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var platformRoot = Path.Combine(programData, "Microsoft", "Windows Defender", "Platform");
        if (!Directory.Exists(platformRoot))
        {
            return null;
        }

        return Directory.GetDirectories(platformRoot)
            .OrderByDescending(static d => d, StringComparer.OrdinalIgnoreCase)
            .Select(static d => Path.Combine(d, "MpCmdRun.exe"))
            .FirstOrDefault(File.Exists);
    }

    private static async Task<int> RunProcessAsync(string fileName, string arguments, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);
        _ = await stderrTask.ConfigureAwait(false);
        return process.ExitCode;
    }

    private static string GetUniquePath(string candidate)
    {
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var dir = Path.GetDirectoryName(candidate) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(candidate);
        var ext = Path.GetExtension(candidate);

        for (var i = 1; i < 10_000; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next))
            {
                return next;
            }
        }

        return candidate;
    }
}
