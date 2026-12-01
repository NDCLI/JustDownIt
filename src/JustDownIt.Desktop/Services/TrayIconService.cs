using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using JustDownIt.Desktop.Localization;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Desktop.Services;

public interface ITrayIconService : IDisposable
{
    event EventHandler? OpenRequested;
    event EventHandler? AddDownloadRequested;
    event EventHandler? PauseAllRequested;
    event EventHandler? ToggleMiniWidgetRequested;
    event EventHandler? ToggleDropZoneRequested;
    event EventHandler? ExitRequested;

    bool IsRegistered { get; }
    void Initialize();
    void UpdateTooltip(string tooltipText);
}

/// <summary>
/// Native Win32 <c>Shell_NotifyIconW</c> background system tray integration with a themed WPF <see cref="ContextMenu"/>.
/// Ensures JustDownIt always appears cleanly inside Windows' Hidden Background Apps / Notification Area
/// when minimized or hidden, and removes its icon synchronously on exit.
/// </summary>
public sealed partial class TrayIconService : ITrayIconService
{
    private const int WmAppTray = 0x8001;
    private const int WmNull = 0x0000;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int NinSelect = 0x0400;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint ImageIcon = 1;
    private const uint LrShared = 0x00008000;
    private const int IdiApplication = 32512;

    private readonly ILocalizationService _localization;
    private readonly ILogger<TrayIconService> _logger;
    private readonly uint _taskbarCreatedMsg;
    private readonly Func<uint, nint, uint, bool>? _nativeInvoker;

    private HwndSource? _hwndSource;
    private nint _iconHandle;
    private string _currentTooltip = "JustDownIt";
    private bool _added;
    private bool _disposed;
    private ContextMenu? _contextMenu;

    public TrayIconService(
        ILogger<TrayIconService> logger,
        ILocalizationService? localization = null)
        : this(logger, localization, null)
    {
    }

    internal TrayIconService(
        ILogger<TrayIconService> logger,
        ILocalizationService? localization,
        Func<uint, nint, uint, bool>? nativeInvoker)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _localization = localization ?? LocalizationManager.Instance;
        _nativeInvoker = nativeInvoker;
        _taskbarCreatedMsg = OperatingSystem.IsWindows() ? RegisterWindowMessageW("TaskbarCreated") : 0;
    }

    public event EventHandler? OpenRequested;
    public event EventHandler? AddDownloadRequested;
    public event EventHandler? PauseAllRequested;
    public event EventHandler? ToggleMiniWidgetRequested;
    public event EventHandler? ToggleDropZoneRequested;
    public event EventHandler? ExitRequested;

    public bool IsRegistered => _added;

    public void Initialize()
    {
        if (_hwndSource is not null || _disposed || !OperatingSystem.IsWindows())
        {
            return;
        }

        var parameters = new HwndSourceParameters("JustDownItTraySink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _iconHandle = LoadAppIcon();
        AddOrUpdateIcon(NimAdd);
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public void UpdateTooltip(string tooltipText)
    {
        _currentTooltip = string.IsNullOrWhiteSpace(tooltipText) ? "JustDownIt" : tooltipText.Trim();
        if (_added && !_disposed)
        {
            AddOrUpdateIcon(NimModify);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _localization.LanguageChanged -= OnLanguageChanged;

        if (_added && _hwndSource is { Handle: var hwnd } && hwnd != nint.Zero)
        {
            DeleteNotifyIcon(hwnd);
            _added = false;
        }

        _hwndSource?.Dispose();
        _hwndSource = null;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_added && !_disposed)
        {
            AddOrUpdateIcon(NimModify);
        }
    }

    private unsafe void AddOrUpdateIcon(uint action)
    {
        if (_hwndSource is not { Handle: var hwnd } || hwnd == nint.Zero)
        {
            return;
        }

        var data = CreateNotifyIconData(hwnd, _currentTooltip);
        var ok = _nativeInvoker is not null
            ? _nativeInvoker(action, hwnd, data.CbSize)
            : Shell_NotifyIconW(action, &data);

        if (ok)
        {
            _added = true;
        }
        else if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Shell_NotifyIconW({Action}) returned false.", action);
        }
    }

    private unsafe void DeleteNotifyIcon(nint hwnd)
    {
        var data = CreateNotifyIconData(hwnd, string.Empty);
        _ = _nativeInvoker is not null
            ? _nativeInvoker(NimDelete, hwnd, data.CbSize)
            : Shell_NotifyIconW(NimDelete, &data);
    }

    private unsafe NotifyIconData CreateNotifyIconData(nint hwnd, string tip)
    {
        var flags = NifMessage | NifTip;
        if (_iconHandle != nint.Zero)
        {
            flags |= NifIcon;
        }

        var data = new NotifyIconData
        {
            CbSize = (uint)sizeof(NotifyIconData),
            HWnd = hwnd,
            UId = 1,
            UFlags = flags,
            UCallbackMessage = WmAppTray,
            HIcon = _iconHandle
        };

        var span = new Span<char>(data.SzTip, 128);
        span.Clear();
        if (!string.IsNullOrEmpty(tip))
        {
            var len = Math.Min(tip.Length, 127);
            tip.AsSpan(0, len).CopyTo(span);
        }

        return data;
    }

    private static nint LoadAppIcon()
    {
        var module = GetModuleHandleW(null);
        if (module != nint.Zero)
        {
            // MSBuild embeds <ApplicationIcon> at Win32 resource ID 32512 (IDI_APPLICATION).
            var hIcon = LoadImageW(module, new nint(IdiApplication), ImageIcon, 0, 0, LrShared);
            if (hIcon != nint.Zero)
            {
                return hIcon;
            }
        }

        return LoadIconW(nint.Zero, new nint(IdiApplication));
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            _added = false;
            AddOrUpdateIcon(NimAdd);
        }
        else if (msg == WmAppTray)
        {
            var eventId = unchecked((int)lParam.ToInt64()) & 0xFFFF;
            switch (eventId)
            {
                case WmLButtonUp:
                case NinSelect:
                case WmLButtonDblClk:
                    OpenRequested?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case WmRButtonUp:
                case WmContextMenu:
                    ShowContextMenu(hwnd);
                    handled = true;
                    break;
            }
        }

        return nint.Zero;
    }

    private void ShowContextMenu(nint hwnd)
    {
        var menu = BuildContextMenu(hwnd);
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_contextMenu, menu))
            {
                _contextMenu = null;
            }
        };

        _contextMenu = menu;
        _ = SetForegroundWindow(hwnd);
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    internal ContextMenu BuildContextMenu(nint hwnd = 0)
    {
        var menu = new ContextMenu();

        var openItem = CreateItem(_localization.Get("Tray_Open"), () => OpenRequested?.Invoke(this, EventArgs.Empty), isBold: true);
        var addItem = CreateItem(_localization.Get("Tray_AddDownload"), () => AddDownloadRequested?.Invoke(this, EventArgs.Empty));
        var pauseAllItem = CreateItem(_localization.Get("Tray_PauseAll"), () => PauseAllRequested?.Invoke(this, EventArgs.Empty));
        var widgetItem = CreateItem(_localization.Get("Tray_ToggleWidget"), () => ToggleMiniWidgetRequested?.Invoke(this, EventArgs.Empty));
        var dropZoneItem = CreateItem(_localization.Get("Tray_ToggleDropZone"), () => ToggleDropZoneRequested?.Invoke(this, EventArgs.Empty));
        var exitItem = CreateItem(_localization.Get("Tray_Exit"), () => ExitRequested?.Invoke(this, EventArgs.Empty));

        menu.Items.Add(openItem);
        menu.Items.Add(addItem);
        menu.Items.Add(pauseAllItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(widgetItem);
        menu.Items.Add(dropZoneItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);

        if (hwnd != nint.Zero)
        {
            menu.Closed += (_, _) => PostMessageW(hwnd, WmNull, nint.Zero, nint.Zero);
        }

        return menu;
    }

    private static MenuItem CreateItem(string header, Action onClick, bool isBold = false)
    {
        var item = new MenuItem { Header = header };
        if (isBold)
        {
            item.FontWeight = FontWeights.SemiBold;
        }

        item.Click += (_, _) => onClick();
        return item;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NotifyIconData
    {
        public uint CbSize;
        public nint HWnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public nint HIcon;
        public fixed char SzTip[128];
        public uint DwState;
        public uint DwStateMask;
        public fixed char SzInfo[256];
        public uint UTimeoutOrVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public fixed byte GuidItem[16];
        public nint HBalloonIcon;
    }

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Shell_NotifyIconW(uint dwMessage, NotifyIconData* lpData);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("user32.dll")]
    private static partial nint LoadImageW(nint hInst, nint name, uint type, int cx, int cy, uint fuLoad);

    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint hInstance, nint lpIconName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint hWnd, int msg, nint wParam, nint lParam);
}
