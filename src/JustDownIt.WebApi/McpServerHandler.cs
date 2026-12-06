using System.Text.Json;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using Microsoft.AspNetCore.Http;

namespace JustDownIt.WebApi;

/// <summary>
/// Model Context Protocol (MCP) JSON-RPC 2.0 server endpoint (<c>POST /mcp</c>) enabling AI agents
/// to safely list, enqueue, pause, resume, remove downloads, inspect stats, and browse Remote ZIP
/// catalogs over authenticated HTTP.
/// </summary>
internal sealed class McpServerHandler
{
    private const string ProtocolVersion = "2024-11-05";

    private readonly IDownloadEngine _engine;
    private readonly IDownloadRepository _repository;
    private readonly ICategorizationService _categorizer;
    private readonly IEcoPowerService _ecoPowerService;
    private readonly PortableSettings _settings;
    private readonly IRemoteZipService? _remoteZipService;

    public McpServerHandler(
        IDownloadEngine engine,
        IDownloadRepository repository,
        ICategorizationService categorizer,
        IEcoPowerService ecoPowerService,
        PortableSettings settings,
        IRemoteZipService? remoteZipService = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _categorizer = categorizer ?? throw new ArgumentNullException(nameof(categorizer));
        _ecoPowerService = ecoPowerService ?? throw new ArgumentNullException(nameof(ecoPowerService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _remoteZipService = remoteZipService;
    }

    public async Task HandleAsync(HttpContext context, CancellationToken ct)
    {
        if (!_settings.EnableMcpServer)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "MCP server endpoint is disabled." }, ct)
                .ConfigureAwait(false);
            return;
        }

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(BuildError(null, -32700, "Parse error"), ct).ConfigureAwait(false);
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            object? id = root.TryGetProperty("id", out var idEl) ? ExtractId(idEl) : null;
            var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() : null;

            if (string.IsNullOrWhiteSpace(method))
            {
                await context.Response.WriteAsJsonAsync(BuildError(id, -32600, "Invalid Request"), ct).ConfigureAwait(false);
                return;
            }

            if (method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            object response = method switch
            {
                "initialize" => BuildResult(id, new
                {
                    protocolVersion = ProtocolVersion,
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "JustDownIt", version = "0.2.0" }
                }),

                "ping" => BuildResult(id, new { }),

                "tools/list" => BuildResult(id, new { tools = BuildToolDefinitions() }),

                "tools/call" => await HandleToolCallAsync(id, root, ct).ConfigureAwait(false),

                _ => BuildError(id, -32601, $"Unsupported MCP method: {method}")
            };

            await context.Response.WriteAsJsonAsync(response, ct).ConfigureAwait(false);
        }
    }

    private async Task<object> HandleToolCallAsync(object? id, JsonElement root, CancellationToken ct)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
        {
            return BuildError(id, -32602, "Missing params object.");
        }

        var toolName = p.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
        var args = p.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
            ? aEl
            : default;

        if (string.IsNullOrWhiteSpace(toolName))
        {
            return BuildError(id, -32602, "Missing tool name.");
        }

        try
        {
            object payload = toolName switch
            {
                "list_downloads" => await ToolListDownloadsAsync(args, ct).ConfigureAwait(false),
                "get_download_stats" => await ToolGetStatsAsync(ct).ConfigureAwait(false),
                "add_download" => await ToolAddDownloadAsync(args, ct).ConfigureAwait(false),
                "pause_download" => await ToolPauseAsync(args, ct).ConfigureAwait(false),
                "resume_download" => await ToolResumeAsync(args, ct).ConfigureAwait(false),
                "remove_download" => await ToolRemoveAsync(args, ct).ConfigureAwait(false),
                "inspect_remote_zip" => await ToolInspectRemoteZipAsync(args, ct).ConfigureAwait(false),
                _ => throw new KeyNotFoundException($"Unknown MCP tool '{toolName}'.")
            };

            return BuildResult(id, new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = JsonSerializer.Serialize(payload)
                    }
                },
                isError = false
            });
        }
        catch (Exception ex)
        {
            return BuildResult(id, new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = ex.Message
                    }
                },
                isError = true
            });
        }
    }

    private async Task<object> ToolListDownloadsAsync(JsonElement args, CancellationToken ct)
    {
        var statusFilter = TryGetString(args, "status");
        var all = await _repository.GetAllAsync(ct).ConfigureAwait(false);
        var activeMap = _engine.GetActiveSnapshots().ToDictionary(static s => s.DownloadId, StringComparer.Ordinal);

        var items = all.Select(d =>
        {
            activeMap.TryGetValue(d.Id, out var snap);
            var status = (snap?.Status ?? d.Status).ToString();
            return new
            {
                id = d.Id,
                filename = d.Filename,
                url = d.Url,
                status,
                totalBytes = snap?.TotalBytes ?? d.TotalBytes,
                downloadedBytes = snap?.DownloadedBytes ?? d.DownloadedBytes,
                speedBps = snap?.SpeedBytesPerSecond ?? 0.0,
                category = d.Category,
                sequentialMode = d.SequentialMode
            };
        });

        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            items = items.Where(i => string.Equals(i.status, statusFilter, StringComparison.OrdinalIgnoreCase));
        }

        return items.ToList();
    }

    private async Task<object> ToolGetStatsAsync(CancellationToken ct)
    {
        var snapshots = _engine.GetActiveSnapshots();
        var all = await _repository.GetAllAsync(ct).ConfigureAwait(false);
        return new
        {
            activeCount = snapshots.Count,
            totalCount = all.Count,
            aggregateSpeedBps = snapshots.Sum(static s => s.SpeedBytesPerSecond),
            powerProfile = _ecoPowerService.CurrentProfile.ToString()
        };
    }

    private async Task<object> ToolAddDownloadAsync(JsonElement args, CancellationToken ct)
    {
        var url = TryGetString(args, "url");
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("Valid absolute 'url' is required.");
        }

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("ftp", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("ftps", StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals("sftp", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only http/https/ftp/ftps/sftp URLs are supported.");
        }

        var filename = TryGetString(args, "filename")
                       ?? Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(filename))
        {
            filename = "download.bin";
        }

        var cat = await _categorizer.ResolveAsync(filename, uri, _settings.DefaultDownloadDirectory, ct)
            .ConfigureAwait(false);
        var saveDir = cat.TargetDirectory;

        var requestedDir = TryGetString(args, "saveDirectory");
        if (!string.IsNullOrWhiteSpace(requestedDir))
        {
            if (!RemoteWebHostService.TryResolveAllowedSaveDirectory(_settings.DefaultDownloadDirectory, requestedDir, out var safeDir))
            {
                throw new ArgumentException("saveDirectory must remain inside DefaultDownloadDirectory.");
            }

            saveDir = safeDir;
        }

        var maxConn = TryGetInt(args, "maxConnections") is > 0 and var mc ? Math.Clamp(mc, 1, 48) : _settings.DefaultMaxConnections;
        var sequential = TryGetBool(args, "sequentialMode");
        List<string>? mirrors = null;
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("mirrorUrls", out var mirrorsEl) &&
            mirrorsEl.ValueKind == JsonValueKind.Array)
        {
            mirrors = mirrorsEl.EnumerateArray()
                .Where(static e => e.ValueKind == JsonValueKind.String)
                .Select(static e => e.GetString()?.Trim())
                .Where(static s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .ToList();
        }

        var item = await _engine.EnqueueAsync(new DownloadRequest
        {
            Url = uri.AbsoluteUri,
            SaveDirectory = saveDir,
            Filename = filename,
            Category = cat.CategoryName,
            MaxConnections = maxConn,
            MirrorUrls = mirrors,
            SequentialMode = sequential,
            AutoStart = true
        }, ct).ConfigureAwait(false);

        return new { id = item.Id, filename = item.Filename, saveDirectory = item.SaveDirectory, status = item.Status.ToString() };
    }

    private async Task<object> ToolPauseAsync(JsonElement args, CancellationToken ct)
    {
        var downloadId = RequireId(args);
        await _engine.PauseAsync(downloadId, ct).ConfigureAwait(false);
        return new { id = downloadId, status = "Paused" };
    }

    private async Task<object> ToolResumeAsync(JsonElement args, CancellationToken ct)
    {
        var downloadId = RequireId(args);
        await _engine.ResumeAsync(downloadId, ct).ConfigureAwait(false);
        return new { id = downloadId, status = "Resumed" };
    }

    private async Task<object> ToolRemoveAsync(JsonElement args, CancellationToken ct)
    {
        var downloadId = RequireId(args);
        var deleteFiles = TryGetBool(args, "deleteFiles");
        await _engine.CancelAsync(downloadId, deleteFiles, ct).ConfigureAwait(false);
        await _repository.DeleteAsync(downloadId, ct).ConfigureAwait(false);
        return new { id = downloadId, removed = true };
    }

    private async Task<object> ToolInspectRemoteZipAsync(JsonElement args, CancellationToken ct)
    {
        var url = TryGetString(args, "url");
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("Missing 'url' argument.");
        }

        if (_remoteZipService is not null)
        {
            var catalog = await _remoteZipService.InspectAsync(url, ct: ct).ConfigureAwait(false);
            return new
            {
                url = catalog.Url,
                totalArchiveBytes = catalog.TotalArchiveBytes,
                entryCount = catalog.Entries.Count,
                entries = catalog.Entries.Take(200).Select(static e => new
                {
                    e.Index,
                    e.FullName,
                    e.CompressedSize,
                    e.UncompressedSize,
                    e.IsDirectory
                })
            };
        }

        using var fallback = new RemoteZipService();
        var res = await fallback.InspectAsync(url, ct: ct).ConfigureAwait(false);
        return new
        {
            url = res.Url,
            totalArchiveBytes = res.TotalArchiveBytes,
            entryCount = res.Entries.Count,
            entries = res.Entries.Take(200).Select(static e => new
            {
                e.Index,
                e.FullName,
                e.CompressedSize,
                e.UncompressedSize,
                e.IsDirectory
            })
        };
    }

    private static object[] BuildToolDefinitions() =>
    [
        new
        {
            name = "list_downloads",
            description = "List downloads in JustDownIt with live progress and speeds.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    status = new { type = "string", description = "Optional status filter (Downloading, Paused, Completed, Failed, Queued)." }
                }
            }
        },
        new
        {
            name = "get_download_stats",
            description = "Return aggregate active download count, speed, and power profile.",
            inputSchema = new { type = "object", properties = new { } }
        },
        new
        {
            name = "add_download",
            description = "Enqueue and start a download in JustDownIt, optionally with mirror URLs and sequential mode.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "url" },
                properties = new
                {
                    url = new { type = "string" },
                    filename = new { type = "string" },
                    saveDirectory = new { type = "string" },
                    maxConnections = new { type = "integer" },
                    sequentialMode = new { type = "boolean" },
                    mirrorUrls = new { type = "array", items = new { type = "string" } }
                }
            }
        },
        new
        {
            name = "pause_download",
            description = "Pause a download by ID.",
            inputSchema = new { type = "object", required = new[] { "id" }, properties = new { id = new { type = "string" } } }
        },
        new
        {
            name = "resume_download",
            description = "Resume a paused or failed download by ID.",
            inputSchema = new { type = "object", required = new[] { "id" }, properties = new { id = new { type = "string" } } }
        },
        new
        {
            name = "remove_download",
            description = "Cancel and remove a download by ID.",
            inputSchema = new
            {
                type = "object",
                required = new[] { "id" },
                properties = new
                {
                    id = new { type = "string" },
                    deleteFiles = new { type = "boolean" }
                }
            }
        },
        new
        {
            name = "inspect_remote_zip",
            description = "Inspect entries inside a remote HTTP/HTTPS .zip archive via HTTP Range without downloading the entire file.",
            inputSchema = new { type = "object", required = new[] { "url" }, properties = new { url = new { type = "string" } } }
        }
    ];

    private static string RequireId(JsonElement args)
    {
        var id = TryGetString(args, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Missing 'id' argument.");
        }

        return id;
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()?.Trim()
            : null;

    private static int? TryGetInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var el) &&
        el.TryGetInt32(out var n)
            ? n
            : null;

    private static bool TryGetBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var el) &&
        el.ValueKind == JsonValueKind.True;

    private static object? ExtractId(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out var n) ? n : el.GetDouble(),
        _ => null
    };

    private static object BuildResult(object? id, object result) => new { jsonrpc = "2.0", id, result };

    private static object BuildError(object? id, int code, string message) => new
    {
        jsonrpc = "2.0",
        id,
        error = new { code, message }
    };
}
