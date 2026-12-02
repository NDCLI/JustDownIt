using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Desktop.Services;

/// <summary>
/// Event-driven clipboard URL monitor backed by Win32 <c>AddClipboardFormatListener</c>
/// and <c>WM_CLIPBOARDUPDATE</c> on a hidden message-only HWND (zero polling loops).
/// </summary>
public sealed partial class ClipboardMonitorService : IClipboardMonitorService
{
    private const int WmClipboardUpdate = 0x031D;
    private static readonly nint HwndMessage = new(-3);

    private readonly ILogger<ClipboardMonitorService> _logger;
    private readonly Func<string?> _clipboardTextReader;
    private readonly object _sync = new();

    private HwndSource? _hwndSource;
    private bool _listenerAttached;
    private string? _lastProcessedText;
    private int _disposed;

    public ClipboardMonitorService(
        ILogger<ClipboardMonitorService> logger,
        Func<string?>? clipboardTextReader = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clipboardTextReader = clipboardTextReader ?? ReadWpfClipboardTextWithRetry;
    }

    public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected;

    public bool IsMonitoring
    {
        get
        {
            lock (_sync)
            {
                return _listenerAttached && _hwndSource is not null && !_hwndSource.IsDisposed;
            }
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            if (_listenerAttached)
            {
                return;
            }

            var parameters = new HwndSourceParameters("JustDownItClipboardSink")
            {
                ParentWindow = HwndMessage,
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };

            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);

            if (!AddClipboardFormatListener(_hwndSource.Handle))
            {
                var err = Marshal.GetLastWin32Error();
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning("AddClipboardFormatListener failed with Win32 error {Error}.", err);
                }

                CleanupHwnd_NoLock();
                return;
            }

            _listenerAttached = true;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            CleanupHwnd_NoLock();
        }
    }

    internal void ProcessClipboardText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (_sync)
        {
            if (string.Equals(_lastProcessedText, text, StringComparison.Ordinal))
            {
                return;
            }

            _lastProcessedText = text;
        }

        var urls = ClipboardUrlParser.ExtractDownloadableUrls(text);
        if (urls.Count > 0)
        {
            UrlsDetected?.Invoke(this, new ClipboardUrlDetectedEventArgs(text, urls, DateTimeOffset.UtcNow));
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                var text = _clipboardTextReader();
                ProcessClipboardText(text);
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "Ignoring transient clipboard read error.");
                }
            }
        }

        return nint.Zero;
    }

    private static string? ReadWpfClipboardTextWithRetry()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return Clipboard.ContainsText() ? Clipboard.GetText() : null;
            }
            catch (COMException) when (attempt < 2)
            {
                Thread.Sleep(15);
            }
            catch (ExternalException) when (attempt < 2)
            {
                Thread.Sleep(15);
            }
        }

        return null;
    }

    private void CleanupHwnd_NoLock()
    {
        var source = _hwndSource;
        var attached = _listenerAttached;
        _hwndSource = null;
        _listenerAttached = false;

        if (source is null)
        {
            return;
        }

        void Destroy()
        {
            if (attached && source.Handle != nint.Zero)
            {
                RemoveClipboardFormatListener(source.Handle);
            }

            source.RemoveHook(WndProc);
            if (!source.IsDisposed)
            {
                source.Dispose();
            }
        }

        if (source.Dispatcher.CheckAccess())
        {
            Destroy();
        }
        else if (!source.Dispatcher.HasShutdownStarted)
        {
            _ = source.Dispatcher.BeginInvoke(Destroy);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Stop();
        }
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(nint hwnd);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(nint hwnd);
}
