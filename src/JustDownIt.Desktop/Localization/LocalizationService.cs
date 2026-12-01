using System.ComponentModel;
using System.Globalization;

namespace JustDownIt.Desktop.Localization;

public interface ILocalizationService : INotifyPropertyChanged
{
    string CurrentLanguageCode { get; }
    string EffectiveLanguage { get; }
    CultureInfo Culture { get; }
    event EventHandler? LanguageChanged;
    string this[string key] { get; }
    string Get(string key);
    string Format(string key, params object[] args);
    void SetLanguage(string? languageCode);
}

/// <summary>
/// Runtime-switchable bilingual string provider (English / Tiếng Việt).
/// XAML binds via <see cref="LocExtension"/> to <c>Instance[Key]</c> so language changes
/// update every open window immediately without requiring an application restart.
/// </summary>
public sealed class LocalizationManager : ILocalizationService
{
    private CultureInfo _culture;
    private string _currentLanguageCode = "system";
    private string _effectiveLanguage;

    private LocalizationManager()
    {
        _effectiveLanguage = ResolveEffectiveLanguage("system", SystemCulture);
        _culture = CultureInfo.GetCultureInfo(_effectiveLanguage == "vi" ? "vi-VN" : "en-US");
    }

    public static CultureInfo SystemCulture { get; } = CultureInfo.CurrentUICulture;
    public static LocalizationManager Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? LanguageChanged;

    public string CurrentLanguageCode => _currentLanguageCode;
    public string EffectiveLanguage => _effectiveLanguage;
    public CultureInfo Culture => _culture;

    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        var map = _effectiveLanguage == "vi" ? VietnameseStrings : EnglishStrings;
        if (map.TryGetValue(key, out var localized))
        {
            return localized;
        }

        return EnglishStrings.TryGetValue(key, out var fallback) ? fallback : $"[{key}]";
    }

    public string Format(string key, params object[] args) =>
        string.Format(_culture, Get(key), args);

    public void SetLanguage(string? languageCode)
    {
        var normalizedCode = NormalizeCode(languageCode);
        var effective = ResolveEffectiveLanguage(normalizedCode, SystemCulture);
        var nextCulture = CultureInfo.GetCultureInfo(effective == "vi" ? "vi-VN" : "en-US");

        if (string.Equals(_currentLanguageCode, normalizedCode, StringComparison.Ordinal) &&
            string.Equals(_effectiveLanguage, effective, StringComparison.Ordinal))
        {
            return;
        }

        _currentLanguageCode = normalizedCode;
        _effectiveLanguage = effective;
        _culture = nextCulture;
        CultureInfo.CurrentUICulture = nextCulture;
        CultureInfo.DefaultThreadCurrentUICulture = nextCulture;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguageCode)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EffectiveLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Culture)));
        LanguageChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string NormalizeCode(string? languageCode)
    {
        if (string.Equals(languageCode, "vi", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(languageCode, "vi-VN", StringComparison.OrdinalIgnoreCase))
        {
            return "vi";
        }

        if (string.Equals(languageCode, "en", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(languageCode, "en-US", StringComparison.OrdinalIgnoreCase))
        {
            return "en";
        }

        return "system";
    }

    public static string ResolveEffectiveLanguage(string? code, CultureInfo? systemCulture = null)
    {
        var normalized = NormalizeCode(code);
        if (normalized == "vi")
        {
            return "vi";
        }

        if (normalized == "en")
        {
            return "en";
        }

        var sys = systemCulture ?? SystemCulture;
        return string.Equals(sys.TwoLetterISOLanguageName, "vi", StringComparison.OrdinalIgnoreCase)
            ? "vi"
            : "en";
    }

    internal static IReadOnlyDictionary<string, string> EnglishStrings { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Common
        ["App_Name"] = "JustDownIt",
        ["Common_Cancel"] = "Cancel",
        ["Common_Save"] = "Save",
        ["Common_Close"] = "Close",
        ["Common_Browse"] = "Browse",
        ["Common_Download"] = "Download",
        ["Common_Delete"] = "Delete",
        ["Common_New"] = "New",
        ["Common_Add"] = "Add",
        ["Common_Reset"] = "Reset to Defaults",
        ["Common_Install"] = "Install",
        ["Common_Uninstall"] = "Uninstall",
        ["Common_Preview"] = "Preview",
        ["Common_NewKey"] = "New Key",

        // Main Window Toolbar
        ["Nav_AddUrl"] = "Add URL",
        ["Nav_Media"] = "Media",
        ["Nav_Torrent"] = "Torrent",
        ["Nav_Batch"] = "Batch",
        ["Nav_Queues"] = "Queues",
        ["Nav_Rules"] = "Rules",
        ["Nav_Start"] = "Start",
        ["Nav_Pause"] = "Pause",
        ["Nav_StopAll"] = "Stop All",
        ["Nav_MiniWidget"] = "Widget",
        ["Nav_DropZone"] = "Drop Zone",
        ["Nav_Settings"] = "Settings",
        ["Main_SearchPlaceholder"] = "Search filename or URL...",

        // Sidebar & Filters
        ["Sidebar_Status"] = "STATUS",
        ["Sidebar_Categories"] = "CATEGORIES",
        ["Sidebar_Queues"] = "QUEUES",
        ["Main_AllQueues"] = "All Queues",
        ["Filter_Status_All"] = "All Tasks",
        ["Filter_Status_Downloading"] = "Downloading",
        ["Filter_Status_Paused"] = "Paused",
        ["Filter_Status_Completed"] = "Completed",
        ["Filter_Status_Failed"] = "Failed",
        ["Filter_Status_Queued"] = "Queued",
        ["Filter_Category_All"] = "All Categories",
        ["Filter_Category_General"] = "General",
        ["Filter_Category_Video"] = "Video",
        ["Filter_Category_Audio"] = "Audio",
        ["Filter_Category_Documents"] = "Documents",
        ["Filter_Category_Archives"] = "Archives",
        ["Filter_Category_Programs"] = "Programs",
        ["Filter_Category_Torrents"] = "Torrents",

        // DataGrid Columns & Context Menu
        ["Col_Filename"] = "Filename",
        ["Col_Size"] = "Size",
        ["Col_Progress"] = "Progress",
        ["Col_Speed"] = "Speed",
        ["Col_Eta"] = "ETA",
        ["Col_Connections"] = "Conn",
        ["Col_Status"] = "Status",
        ["Col_Category"] = "Category",
        ["Col_Directory"] = "Target Directory",
        ["Col_Url"] = "URL",
        ["Ctx_StartResume"] = "Start / Resume",
        ["Ctx_Pause"] = "Pause",
        ["Ctx_OpenFile"] = "Open File",
        ["Ctx_OpenFolder"] = "Open Containing Folder",
        ["Ctx_TaskDetails"] = "Task Details / Refresh Link",
        ["Ctx_RemoveList"] = "Remove from List",
        ["Ctx_DeleteWithFile"] = "Delete with File",

        // Empty state & Inspector & Status bar
        ["Main_EmptyTitle"] = "Ready for high-speed downloads",
        ["Main_EmptySubtitle"] = "Paste a link, capture streaming media with yt-dlp, add a torrent, or drop URLs into the floating Drop Zone.",
        ["Main_EmptyCta"] = "Add Your First Download",
        ["Inspector_Header"] = "Live Inspector · Speed Graph · Segment Map · Connection Logs",
        ["Inspector_TabSpeedChunks"] = "Speed & Chunk Map",
        ["Inspector_TabLogs"] = "Connection Logs",
        ["Inspector_SpeedTitle"] = "Live Throughput",
        ["Inspector_ChunksTitle"] = "Dynamic Segments (Work-Stealing)",
        ["Status_TotalSpeed"] = "Total Speed",
        ["Status_TasksLabel"] = "Tasks",
        ["Power_Ac"] = "AC Power · Full Speed",
        ["Power_Battery"] = "On Battery · Eco",
        ["Power_BatterySaver"] = "Battery Saver · EcoQoS",

        // Tray Menu
        ["Tray_Open"] = "Open JustDownIt",
        ["Tray_AddDownload"] = "Add Download...",
        ["Tray_PauseAll"] = "Pause All",
        ["Tray_ToggleWidget"] = "Toggle Mini-Widget",
        ["Tray_ToggleDropZone"] = "Toggle Drop Zone",
        ["Tray_Exit"] = "Exit",

        // Settings Hub
        ["Settings_Title"] = "JustDownIt Settings",
        ["Settings_Tab_General"] = "General",
        ["Settings_Tab_Appearance"] = "Appearance & Language",
        ["Settings_Tab_Downloads"] = "Engine & Limits",
        ["Settings_Tab_PostProcessing"] = "Post-Processing",
        ["Settings_Tab_Integrations"] = "Integrations & Web UI",
        ["Settings_Section_Behavior"] = "Application Behavior",
        ["Settings_Section_Storage"] = "Default Storage & Connections",
        ["Settings_Section_Language"] = "Display Language",
        ["Settings_Section_Theme"] = "Color Theme",
        ["Settings_Section_Accent"] = "Accent Color",
        ["Settings_Section_Backdrop"] = "Window Material & Corners",
        ["Settings_Section_Density"] = "Layout Density & Typography",
        ["Settings_Section_Preview"] = "Live Visual Preview",
        ["Settings_DefaultDir"] = "Default Download Directory",
        ["Settings_MaxConnections"] = "Default Connections (1–48)",
        ["Settings_SpeedLimit"] = "Global Speed Cap (KB/s, 0 = Unlimited)",
        ["Settings_EnableWidget"] = "Always show Mini-Widget",
        ["Settings_EnableDropZone"] = "Always show Dropzone",
        ["Settings_PromptBrowserDownload"] = "Show confirmation popup for browser downloads",
        ["Settings_ClipboardMonitor"] = "Monitor Clipboard for URLs (WM_CLIPBOARDUPDATE)",
        ["Settings_ToastNotifications"] = "Enable Windows Toast Notifications",
        ["Settings_MinimizeTray"] = "Minimize to System Tray on Close",
        ["Settings_StartWithWindows"] = "Start with Windows (HKCU Run Registry)",
        ["Settings_Section_EngineReliability"] = "Turbo Acceleration, Stability & System Impact",
        ["Settings_PerformanceModeLabel"] = "Operating Mode (5-Mode Selector)",
        ["Mode_Eco"] = "Eco",
        ["Mode_Balance"] = "Balance",
        ["Mode_Turbo"] = "Turbo",
        ["Mode_Heavy24x7"] = "Heavy 24/7",
        ["Mode_Auto"] = "Auto",
        ["Mode_Eco_Desc"] = "Low system impact (Windows EcoQoS, up to 6 sockets, 4 MB coalesced SSD writes). Keeps your PC silky smooth.",
        ["Mode_Balance_Desc"] = "Balanced speed for large files without noticeably impacting daily work or browsing (up to 24 sockets/file).",
        ["Mode_Turbo_Desc"] = "Maximum performance & speed (up to 48 parallel multi-IP sockets, double-buffered disk I/O).",
        ["Mode_Heavy24x7_Desc"] = "Built for 100+ files across 5+ days: strict 2-file queue, steady 16 sockets, anti-Sleep, 4 MB SSD batching, 60m outage wait, auto-retry & SQLite maintenance.",
        ["Mode_Auto_Desc"] = "Adaptive mode: automatically uses Eco when minimized or when games/heavy apps run, Balance for web browsing/small files, and scales up when idle.",
        ["Mode_Auto_ActiveTooltip"] = "Auto (currently running: {0}) — adapts live to games, heavy apps, background state, and file size.",
        ["Settings_PreventSleep"] = "Keep Windows awake while downloading (display can still sleep)",
        ["Settings_MinFreeDiskMb"] = "Minimum free disk reserve before starting a task (MB)",
        ["Settings_TurboAutoScaling"] = "Turbo Auto-Acceleration (scale up to 48 multi-IP sockets on large files)",
        ["Settings_AutoReconnect"] = "Auto-reconnect and resume cleanly when network drops",
        ["Settings_LowImpactMode"] = "Low-impact Eco mode (Windows EcoQoS + coalesced SSD writes)",
        ["Settings_ReadTimeout"] = "Stall read timeout (seconds before socket reconnect)",
        ["Settings_BlurStrength"] = "Backdrop Blur Intensity",
        ["Sidebar_Media"] = "MEDIA",
        ["Sidebar_Torrent"] = "TORRENT",
        ["Sidebar_MediaItem"] = "Media Downloads",
        ["Sidebar_TorrentItem"] = "Torrent Downloads",
        ["Sidebar_MediaAddTooltip"] = "Open Media Extractor (yt-dlp)",
        ["Sidebar_TorrentAddTooltip"] = "Add Torrent or Magnet link",
        ["Common_DownloadShort"] = "Download",
        ["BrowserPopup_Title"] = "Download Confirmation",
        ["BrowserPopup_Subtitle"] = "Browser download intercepted by JustDownIt",
        ["BrowserPopup_Probing"] = "Inspecting file metadata & server capabilities...",
        ["BrowserPopup_Filename"] = "Filename",
        ["BrowserPopup_Url"] = "Download URL",
        ["BrowserPopup_FileSize"] = "File Size",
        ["BrowserPopup_Eta"] = "Estimated Time",
        ["BrowserPopup_SavePath"] = "Save Location",
        ["BrowserPopup_Unknown"] = "Unknown",
        ["BrowserPopup_InvalidUrl"] = "The intercepted URL is invalid.",
        ["Settings_LanguageLabel"] = "Interface Language (instant switch)",
        ["Settings_Lang_System"] = "Follow Windows OS Language",
        ["Settings_Lang_En"] = "English (US)",
        ["Settings_Lang_Vi"] = "Tiếng Việt (Vietnamese)",
        ["Settings_ThemeLabel"] = "Theme Mode",
        ["Settings_Theme_System"] = "System (Follow Windows)",
        ["Settings_Theme_Dark"] = "Dark",
        ["Settings_Theme_Light"] = "Light",
        ["Settings_UseSystemAccent"] = "Use Windows System Accent Color",
        ["Settings_AccentPresets"] = "Curated Palette Presets",
        ["Settings_CustomAccentHex"] = "Custom Accent Hex (#RRGGBB)",
        ["Settings_BackdropLabel"] = "Window Material (Backdrop)",
        ["Settings_Backdrop_Auto"] = "Auto (Mica on Win11 / Solid on Win10)",
        ["Settings_Backdrop_Mica"] = "Mica / Blur – requires Windows Transparency effects",
        ["Settings_Backdrop_Acrylic"] = "Acrylic – requires Windows Transparency effects",
        ["Settings_Backdrop_Tabbed"] = "Mica Alt (Tabbed) – requires Windows Transparency effects",
        ["Settings_Backdrop_Blur"] = "Blur Glass – requires Windows Transparency effects",
        ["Settings_Backdrop_None"] = "Pure Glass Transparency (No Blur)",
        ["Settings_Win10BackdropHint"] = "Supports true 1%–70% window transparency on both Windows 10 & 11. For background Blur / Acrylic, enable 'Transparency effects' in Windows Settings → Personalization → Colors.",
        ["Settings_AppearanceHeader"] = "Display Customization (Live Instant Preview)",
        ["Settings_ApplyColor"] = "Apply Color",
        ["Settings_BaseFontSize"] = "Interface Font Size",
        ["Settings_CardMaxWidth"] = "Card Max Width",
        ["Settings_SidebarWidth"] = "Navigation Sidebar Width",
        ["Settings_CardCornerRadius"] = "Card Corner Radius",
        ["Settings_CardPadding"] = "Card Inner Padding",
        ["Settings_WindowTransparency"] = "Window Transparency",
        ["Settings_WindowOpacityLabel"] = "Surface Opacity",
        ["Settings_ApplyPercent"] = "Apply %",
        ["Settings_OpacityPresetSolid"] = "0% (Solid)",
        ["Settings_WindowTransparencyHint"] = "0% = fully opaque window; 1%–70% = see-through background even when Windows glass blur is off.",
        ["Settings_CardTransparency"] = "Card Transparency",
        ["Settings_CardTintStrength"] = "Card Accent Tint Blend",
        ["Settings_LiveAppliedStatus"] = "Applied live. Effective material: {0}",
        ["Settings_InvalidTransparencyInput"] = "Please enter a valid transparency percentage (0 to 70).",
        ["Settings_AccentApplied"] = "Applied accent color {0}.",
        ["Settings_ResetApplied"] = "Restored default appearance settings.",
        ["Material_OpaqueDisabledNote"] = " — {0} paused at 0% transparency",
        ["Material_Solid"] = "100% Solid (0% transparent{0}) — Windows build {1}",
        ["Material_PureGlass"] = "Pure Glass Transparency ({0}% transparent) — Windows build {1}",
        ["Material_WinTransparencyOff"] = "Pure Glass ({0}% — Windows 'Transparency effects' off, {1} blur skipped) — Windows build {2}",
        ["Material_Combined"] = "{0} + {1}% transparent — Windows build {2}",
        ["Settings_DensityLabel"] = "Row & Card Density",
        ["Settings_Density_Compact"] = "Compact",
        ["Settings_Density_Comfortable"] = "Comfortable",
        ["Settings_Density_Spacious"] = "Spacious",
        ["Settings_TextSizeLabel"] = "Typography Scale",
        ["Settings_TextSize_Small"] = "Small",
        ["Settings_TextSize_Normal"] = "Normal",
        ["Settings_TextSize_Large"] = "Large",
        ["Settings_EnableAnimations"] = "Enable smooth UI transitions & animations",
        ["Settings_ShowSpeedGraph"] = "Show live speed telemetry graph in Inspector",
        ["Settings_PreviewSampleTitle"] = "ubuntu-24.04-desktop-amd64.iso",
        ["Settings_PreviewSampleMeta"] = "12.4 MB/s · 8 active segments · ETA 01:18",
        ["Settings_AutoExtract"] = "Auto-extract archives (.zip, .rar, .7z) on completion",
        ["Settings_DefenderScan"] = "Scan completed files with Windows Defender (MpCmdRun.exe)",
        ["Settings_AutoMoveDir"] = "Auto-Move Completed Files Directory (optional)",
        ["Settings_AutoMovePlaceholder"] = "Leave empty to keep inside category folder",
        ["Settings_BrowserTitle"] = "Browser Native Messaging (Chrome / Edge / Brave / Firefox)",
        ["Settings_BrowserExtPlaceholder"] = "Unpacked Chromium Extension ID",
        ["Settings_ExtRulesTitle"] = "Browser Interception Filters (Synced to Extension)",
        ["Settings_ExtMinSizeMb"] = "Minimum auto-intercept size (MB)",
        ["Settings_ExtMonitoredExts"] = "Monitored file extensions (comma-separated)",
        ["Settings_ExtIgnoredDomains"] = "Ignored domains / blacklist (never intercept)",
        ["Settings_ExtIgnoredDomainsPlaceholder"] = "localhost, 127.0.0.1, banking.example.com",
        ["Settings_MediaToolsTitle"] = "Media Engine Tools (yt-dlp & FFmpeg)",
        ["Settings_MediaToolsCheck"] = "Check Versions",
        ["Settings_MediaToolsUpdateYtDlp"] = "Update yt-dlp",
        ["Settings_MediaToolsUpdateFfmpeg"] = "Update FFmpeg",
        ["Settings_MediaToolNotInstalled"] = "Not installed (bin/)",
        ["Settings_MediaToolInstalled"] = "Installed ({0})",
        ["Settings_MediaToolChecking"] = "Checking media tools...",
        ["Settings_MediaToolUpdating"] = "Downloading latest {0}...",
        ["Settings_WebApiEnable"] = "Enable LAN Remote Web UI & REST API (Disabled by default)",
        ["Settings_WebApiKeyPlaceholder"] = "API Key",

        // Quick Refresh Address
        ["Ctx_RefreshAddress"] = "Refresh Download Address...",
        ["Refresh_Title"] = "Refresh Download Address",
        ["Refresh_ProgressInfo"] = "Downloaded {0} / {1} — existing progress will be preserved.",
        ["Refresh_NewUrlLabel"] = "New Download URL",
        ["Refresh_CookiesLabel"] = "Updated Cookies (optional)",
        ["Refresh_CookiesPlaceholder"] = "Leave unchanged or paste fresh Cookie header",
        ["Refresh_ApplyAndResume"] = "Update & Resume",
        ["Refresh_TaskNotFound"] = "Download task could not be found.",
        ["Refresh_InvalidUrl"] = "Enter a valid HTTP, HTTPS, FTP, FTPS, or SFTP URL.",

        // Secondary Dialogs & Overlays
        ["Add_Title"] = "Add New Download",
        ["Add_UrlLabel"] = "Download URL",
        ["Add_SaveDir"] = "Save Directory",
        ["Add_FilenameOpt"] = "Filename (optional)",
        ["Add_Connections"] = "Connections (1–32)",
        ["Add_SpeedLimit"] = "Speed Limit (KB/s)",
        ["Add_Category"] = "Category",
        ["Add_Advanced"] = "Advanced (Headers, Cookies, Auth, Proxy, Checksum)",
        ["Add_Cookies"] = "Cookies",
        ["Add_CustomHeaders"] = "Custom Headers (Key: Value per line)",
        ["Add_AutoStart"] = "Start download immediately",

        ["Batch_Title"] = "Batch Download & Wildcard Expander",
        ["Batch_Hint"] = "URLs or wildcard patterns (e.g. https://example.com/part_[01-50].zip)",
        ["Batch_PasteClipboard"] = "Paste Clipboard",
        ["Batch_ImportTxt"] = "Import .txt",
        ["Batch_AutoStart"] = "Auto Start",
        ["Batch_QueueAll"] = "Queue All",

        ["Media_Title"] = "Media Extractor (yt-dlp + FFmpeg)",
        ["Media_StreamUrl"] = "Video / Stream URL",
        ["Media_ProbeFormats"] = "Probe Formats",
        ["Media_ExtractAudio"] = "Extract Audio",
        ["Media_EmbedSubtitles"] = "Embed Subtitles",
        ["Media_ColFormat"] = "Quality / Codec",
        ["Media_ColExt"] = "Ext",

        ["Torrent_Title"] = "BitTorrent & Magnet",
        ["Torrent_SourceLabel"] = ".torrent File Path or Magnet URI",
        ["Torrent_Inspect"] = "Inspect",
        ["Torrent_UploadCap"] = "Upload Cap (KB/s)",
        ["Torrent_StopRatio"] = "Stop Ratio",
        ["Torrent_SelectAll"] = "Select All",
        ["Torrent_SelectNone"] = "Select None",
        ["Torrent_ColGet"] = "Get",
        ["Torrent_ColFile"] = "File",
        ["Torrent_Start"] = "Start Torrent",

        ["Queues_Title"] = "Queues & Scheduler",
        ["Queues_Name"] = "Queue Name",
        ["Queues_MaxConcurrent"] = "Max Concurrent Downloads (1–16)",
        ["Queues_EnableSchedule"] = "Enable Time Window Schedule",
        ["Queues_StartTime"] = "Start Time (HH:mm)",
        ["Queues_StopTime"] = "Stop Time (HH:mm)",
        ["Queues_PostAction"] = "Action on Queue Completion",
        ["Queues_Save"] = "Save Queue",

        ["Rules_Title"] = "Auto-Categorization Rules",
        ["Rules_CategoryName"] = "Category Name",
        ["Rules_RuleType"] = "Rule Type (RegexFilename > RegexDomain > Extension)",
        ["Rules_Priority"] = "Priority",
        ["Rules_Pattern"] = "Pattern (e.g. .iso, .tar.gz or ^ubuntu.*\\.iso$)",
        ["Rules_TargetDir"] = "Target Directory",
        ["Rules_EnableRule"] = "Enable this categorization rule",
        ["Rules_SaveRule"] = "Save Rule",

        ["Details_Title"] = "Task Details",
        ["Details_RefreshLabel"] = "Refresh Download URL (keeps downloaded bytes)",
        ["Details_RefreshBtn"] = "Refresh Link",
        ["Details_TabChunks"] = "Chunk Map",
        ["Details_TabLogs"] = "Connection Logs",

        ["Power_Title"] = "Scheduled Power Action",
        ["Power_RunNow"] = "Run Now",

        ["Widget_OpenApp"] = "Open App",
        ["Widget_ActiveDownloads"] = "Active Downloads",
        ["Widget_HideToTray"] = "Hide to Tray",
        ["Widget_ExitApp"] = "Exit App",
        ["Widget_HideTooltip"] = "Hide widget (keep running in background tray)",
        ["Widget_ExitTooltip"] = "Exit JustDownIt completely",
        ["DropZone_DefaultText"] = "Drop URL"
    };

    internal static IReadOnlyDictionary<string, string> VietnameseStrings { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Common
        ["App_Name"] = "JustDownIt",
        ["Common_Cancel"] = "Hủy",
        ["Common_Save"] = "Lưu",
        ["Common_Close"] = "Đóng",
        ["Common_Browse"] = "Chọn tệp...",
        ["Common_Download"] = "Tải xuống",
        ["Common_Delete"] = "Xóa",
        ["Common_New"] = "Tạo mới",
        ["Common_Add"] = "Thêm",
        ["Common_Reset"] = "Khôi phục mặc định",
        ["Common_Install"] = "Cài đặt",
        ["Common_Uninstall"] = "Gỡ cài đặt",
        ["Common_Preview"] = "Xem trước",
        ["Common_NewKey"] = "Tạo khóa mới",

        // Main Window Toolbar
        ["Nav_AddUrl"] = "Thêm URL",
        ["Nav_Media"] = "Media",
        ["Nav_Torrent"] = "Torrent",
        ["Nav_Batch"] = "Hàng loạt",
        ["Nav_Queues"] = "Hàng đợi",
        ["Nav_Rules"] = "Quy tắc",
        ["Nav_Start"] = "Tiếp tục",
        ["Nav_Pause"] = "Tạm dừng",
        ["Nav_StopAll"] = "Dừng tất cả",
        ["Nav_MiniWidget"] = "Widget",
        ["Nav_DropZone"] = "Vùng thả",
        ["Nav_Settings"] = "Cài đặt",
        ["Main_SearchPlaceholder"] = "Tìm tên tệp hoặc đường dẫn URL...",

        // Sidebar & Filters
        ["Sidebar_Status"] = "TRẠNG THÁI",
        ["Sidebar_Categories"] = "DANH MỤC",
        ["Sidebar_Queues"] = "HÀNG ĐỢI",
        ["Main_AllQueues"] = "Tất cả hàng đợi",
        ["Filter_Status_All"] = "Tất cả tác vụ",
        ["Filter_Status_Downloading"] = "Đang tải",
        ["Filter_Status_Paused"] = "Tạm dừng",
        ["Filter_Status_Completed"] = "Hoàn tất",
        ["Filter_Status_Failed"] = "Thất bại",
        ["Filter_Status_Queued"] = "Đang chờ",
        ["Filter_Category_All"] = "Tất cả danh mục",
        ["Filter_Category_General"] = "Chung",
        ["Filter_Category_Video"] = "Video",
        ["Filter_Category_Audio"] = "Âm thanh",
        ["Filter_Category_Documents"] = "Tài liệu",
        ["Filter_Category_Archives"] = "Tệp nén",
        ["Filter_Category_Programs"] = "Phần mềm",
        ["Filter_Category_Torrents"] = "Torrents",

        // DataGrid Columns & Context Menu
        ["Col_Filename"] = "Tên tệp",
        ["Col_Size"] = "Dung lượng",
        ["Col_Progress"] = "Tiến độ",
        ["Col_Speed"] = "Tốc độ",
        ["Col_Eta"] = "Còn lại",
        ["Col_Connections"] = "Luồng",
        ["Col_Status"] = "Trạng thái",
        ["Col_Category"] = "Danh mục",
        ["Col_Directory"] = "Thư mục lưu",
        ["Col_Url"] = "URL",
        ["Ctx_StartResume"] = "Bắt đầu / Tiếp tục",
        ["Ctx_Pause"] = "Tạm dừng",
        ["Ctx_OpenFile"] = "Mở tệp",
        ["Ctx_OpenFolder"] = "Mở thư mục chứa tệp",
        ["Ctx_TaskDetails"] = "Chi tiết tác vụ / Làm mới liên kết",
        ["Ctx_RemoveList"] = "Xóa khỏi danh sách",
        ["Ctx_DeleteWithFile"] = "Xóa kèm tệp trên ổ đĩa",

        // Empty state & Inspector & Status bar
        ["Main_EmptyTitle"] = "Sẵn sàng tăng tốc tải xuống",
        ["Main_EmptySubtitle"] = "Dán liên kết HTTP/FTP/SFTP, bắt video với yt-dlp, tải Torrent hoặc kéo thả URL vào Vùng thả nổi.",
        ["Main_EmptyCta"] = "Thêm lượt tải đầu tiên",
        ["Inspector_Header"] = "Giám sát trực tiếp · Biểu đồ tốc độ · Bản đồ phân đoạn · Nhật ký kết nối",
        ["Inspector_TabSpeedChunks"] = "Tốc độ & Phân đoạn",
        ["Inspector_TabLogs"] = "Nhật ký kết nối",
        ["Inspector_SpeedTitle"] = "Thông lượng trực tiếp",
        ["Inspector_ChunksTitle"] = "Phân đoạn động (Work-Stealing)",
        ["Status_TotalSpeed"] = "Tổng tốc độ",
        ["Status_TasksLabel"] = "Tác vụ",
        ["Power_Ac"] = "Nguồn AC · Hiệu năng tối đa",
        ["Power_Battery"] = "Dùng pin · Chế độ Eco",
        ["Power_BatterySaver"] = "Tiết kiệm pin · EcoQoS",

        // Tray Menu
        ["Tray_Open"] = "Mở JustDownIt",
        ["Tray_AddDownload"] = "Thêm lượt tải...",
        ["Tray_PauseAll"] = "Tạm dừng tất cả",
        ["Tray_ToggleWidget"] = "Bật/Tắt Mini-Widget",
        ["Tray_ToggleDropZone"] = "Bật/Tắt Vùng thả nổi",
        ["Tray_Exit"] = "Thoát",

        // Settings Hub
        ["Settings_Title"] = "Cài đặt JustDownIt",
        ["Settings_Tab_General"] = "Chung",
        ["Settings_Tab_Appearance"] = "Giao diện & Ngôn ngữ",
        ["Settings_Tab_Downloads"] = "Động cơ & Giới hạn",
        ["Settings_Tab_PostProcessing"] = "Hậu kỳ tự động",
        ["Settings_Tab_Integrations"] = "Trình duyệt & Web UI",
        ["Settings_Section_Behavior"] = "Hành vi ứng dụng",
        ["Settings_Section_Storage"] = "Thư mục lưu & Kết nối mặc định",
        ["Settings_Section_Language"] = "Ngôn ngữ hiển thị",
        ["Settings_Section_Theme"] = "Chủ đề màu sắc",
        ["Settings_Section_Accent"] = "Màu nhấn (Accent)",
        ["Settings_Section_Backdrop"] = "Vật liệu cửa sổ & Bo góc",
        ["Settings_Section_Density"] = "Mật độ bố cục & Cỡ chữ",
        ["Settings_Section_Preview"] = "Xem trước trực quan",
        ["Settings_DefaultDir"] = "Thư mục tải về mặc định",
        ["Settings_MaxConnections"] = "Số kết nối mặc định (1–48)",
        ["Settings_SpeedLimit"] = "Giới hạn tốc độ tổng (KB/s, 0 = Không giới hạn)",
        ["Settings_EnableWidget"] = "Luôn hiển thị widget",
        ["Settings_EnableDropZone"] = "Luôn hiển thị Dropzone",
        ["Settings_PromptBrowserDownload"] = "Hiện hộp thoại xác nhận khi tự động bắt link từ trình duyệt",
        ["Settings_ClipboardMonitor"] = "Theo dõi Clipboard để bắt URL tự động (WM_CLIPBOARDUPDATE)",
        ["Settings_ToastNotifications"] = "Bật thông báo Windows Toast",
        ["Settings_MinimizeTray"] = "Thu nhỏ xuống khay hệ thống khi đóng cửa sổ",
        ["Settings_StartWithWindows"] = "Khởi động cùng Windows (HKCU Run Registry)",
        ["Settings_Section_EngineReliability"] = "Tăng tốc Turbo, Độ ổn định & Hiệu năng hệ thống",
        ["Settings_PerformanceModeLabel"] = "Chế độ vận hành (5 chế độ)",
        ["Mode_Eco"] = "Eco",
        ["Mode_Balance"] = "Balance",
        ["Mode_Turbo"] = "Turbo",
        ["Mode_Heavy24x7"] = "Heavy 24/7",
        ["Mode_Auto"] = "Auto",
        ["Mode_Eco_Desc"] = "Tiết kiệm — hiệu năng thấp (Windows EcoQoS, tối đa 6 kết nối, gom ghi SSD 4 MB), giảm tối đa ảnh hưởng đến máy.",
        ["Mode_Balance_Desc"] = "Cân bằng — đủ nhanh để tải tệp lớn (tối đa 24 kết nối/tệp) mà vẫn giữ máy mượt khi làm việc & lướt web.",
        ["Mode_Turbo_Desc"] = "Hiệu năng cao — bung hết công suất (tới 48 kết nối đa IP, ghi đĩa double-buffer) để đạt tốc độ tải tối đa.",
        ["Mode_Heavy24x7_Desc"] = "Treo tải nặng — chuyên cho 100+ tệp chạy 5+ ngày: xếp hàng chặt 2 tệp/lượt, 16 luồng ổn định, chống Sleep, gom ghi SSD 4 MB, tự thử lại khi rớt mạng lâu & tự dọn SQLite.",
        ["Mode_Auto_Desc"] = "Tự động thích ứng — tự chạy Eco khi thu nhỏ chạy ngầm hoặc có game/chương trình nặng; chạy Cân bằng khi lướt web & tải tệp nhỏ; tự tăng tốc khi máy rảnh.",
        ["Mode_Auto_ActiveTooltip"] = "Tự động (đang chạy: {0}) — tự điều chỉnh theo game, ứng dụng nặng, trạng thái chạy ngầm và kích thước tệp.",
        ["Settings_PreventSleep"] = "Chống Windows tự ngủ khi đang tải (màn hình vẫn tự tắt tiết kiệm điện)",
        ["Settings_MinFreeDiskMb"] = "Dung lượng đĩa trống tối thiểu dự phòng trước khi tải (MB)",
        ["Settings_TurboAutoScaling"] = "Tăng tốc Turbo tự động (mở rộng đến 48 kết nối đa IP cho tệp lớn)",
        ["Settings_AutoReconnect"] = "Tự động kết nối lại và tiếp tục tải khi mất mạng",
        ["Settings_LowImpactMode"] = "Chế độ tiết kiệm hiệu năng máy (Windows EcoQoS + giảm ghi ổ đĩa)",
        ["Settings_ReadTimeout"] = "Thời gian chờ gói tin tối đa trước khi kết nối lại (giây)",
        ["Settings_BlurStrength"] = "Độ mờ nền (Blur)",
        ["Sidebar_Media"] = "MEDIA",
        ["Sidebar_Torrent"] = "TORRENT",
        ["Sidebar_MediaItem"] = "Tải Media & Video",
        ["Sidebar_TorrentItem"] = "Tải Torrent",
        ["Sidebar_MediaAddTooltip"] = "Mở trình tải Media / Video (yt-dlp)",
        ["Sidebar_TorrentAddTooltip"] = "Thêm Torrent hoặc liên kết Magnet",
        ["Common_DownloadShort"] = "Tải",
        ["BrowserPopup_Title"] = "Xác nhận tải tệp",
        ["BrowserPopup_Subtitle"] = "Trình duyệt vừa gửi yêu cầu tải xuống cho JustDownIt",
        ["BrowserPopup_Probing"] = "Đang kiểm tra thông tin tệp từ máy chủ...",
        ["BrowserPopup_Filename"] = "Tên file",
        ["BrowserPopup_Url"] = "Link tải file",
        ["BrowserPopup_FileSize"] = "Dung lượng",
        ["BrowserPopup_Eta"] = "Thời gian ước tính",
        ["BrowserPopup_SavePath"] = "Vị trí lưu file",
        ["BrowserPopup_Unknown"] = "Chưa xác định",
        ["BrowserPopup_InvalidUrl"] = "Đường dẫn tải xuống không hợp lệ.",
        ["Settings_LanguageLabel"] = "Ngôn ngữ giao diện (áp dụng tức thì)",
        ["Settings_Lang_System"] = "Theo ngôn ngữ Windows",
        ["Settings_Lang_En"] = "English (Tiếng Anh)",
        ["Settings_Lang_Vi"] = "Tiếng Việt",
        ["Settings_ThemeLabel"] = "Chế độ nền",
        ["Settings_Theme_System"] = "Hệ thống (Theo Windows)",
        ["Settings_Theme_Dark"] = "Tối (Dark)",
        ["Settings_Theme_Light"] = "Sáng (Light)",
        ["Settings_UseSystemAccent"] = "Dùng màu nhấn hệ thống của Windows",
        ["Settings_AccentPresets"] = "Bảng màu gợi ý",
        ["Settings_CustomAccentHex"] = "Mã màu nhấn tùy chỉnh (#RRGGBB)",
        ["Settings_BackdropLabel"] = "Chất liệu nền cửa sổ (Material)",
        ["Settings_Backdrop_Auto"] = "Tự động (Mica trên Win11 / Phẳng trên Win10)",
        ["Settings_Backdrop_Mica"] = "Mica / Kính mờ – cần bật Transparency của Windows",
        ["Settings_Backdrop_Acrylic"] = "Acrylic – cần bật Transparency của Windows",
        ["Settings_Backdrop_Tabbed"] = "Mica Alt / Kính mờ – cần bật Transparency của Windows",
        ["Settings_Backdrop_Blur"] = "Kính mờ (Blur) – cần bật Transparency của Windows",
        ["Settings_Backdrop_None"] = "Trong suốt thuần (Không làm mờ)",
        ["Settings_Win10BackdropHint"] = "Cửa sổ hỗ trợ trong suốt thật 1%–70% trên mọi máy Windows 10/11. Để bật thêm hiệu ứng làm mờ nền (Blur / Acrylic), hãy bật 'Transparency effects' trong Windows Settings → Personalization → Colors.",
        ["Settings_AppearanceHeader"] = "Tùy chỉnh hiển thị (Áp dụng trực tiếp tức thì)",
        ["Settings_ApplyColor"] = "Áp dụng màu",
        ["Settings_BaseFontSize"] = "Cỡ chữ giao diện",
        ["Settings_CardMaxWidth"] = "Độ rộng tối đa các thẻ",
        ["Settings_SidebarWidth"] = "Độ rộng thanh điều hướng",
        ["Settings_CardCornerRadius"] = "Bo góc các thẻ",
        ["Settings_CardPadding"] = "Khoảng đệm bên trong thẻ",
        ["Settings_WindowTransparency"] = "Độ trong suốt cửa sổ",
        ["Settings_WindowOpacityLabel"] = "Độ đậm nền",
        ["Settings_ApplyPercent"] = "Áp %",
        ["Settings_OpacityPresetSolid"] = "0% (Đặc)",
        ["Settings_WindowTransparencyHint"] = "0% = cửa sổ đặc hoàn toàn; 1%–70% = nhìn xuyên thấu nền phía sau ngay cả khi Windows tắt hiệu ứng kính mờ.",
        ["Settings_CardTransparency"] = "Độ trong suốt của thẻ",
        ["Settings_CardTintStrength"] = "Pha màu chủ đề vào thẻ",
        ["Settings_LiveAppliedStatus"] = "Đã áp dụng trực tiếp. Chất liệu thực tế: {0}",
        ["Settings_InvalidTransparencyInput"] = "Vui lòng nhập số % độ trong suốt hợp lệ (từ 0 đến 70).",
        ["Settings_AccentApplied"] = "Đã áp dụng màu chủ đề {0}.",
        ["Settings_ResetApplied"] = "Đã khôi phục cài đặt giao diện mặc định.",
        ["Material_OpaqueDisabledNote"] = " — tạm tắt hiệu ứng {0}",
        ["Material_Solid"] = "Đặc 100% (0% trong suốt{0}) — Windows build {1}",
        ["Material_PureGlass"] = "Trong suốt kính thuần ({0}% trong suốt) — Windows build {1}",
        ["Material_WinTransparencyOff"] = "Trong suốt kính thuần ({0}% — Windows đang tắt 'Transparency effects' nên tạm không làm mờ {1}) — Windows build {2}",
        ["Material_Combined"] = "{0} + Trong suốt {1}% — Windows build {2}",
        ["Settings_DensityLabel"] = "Mật độ hàng và thẻ",
        ["Settings_Density_Compact"] = "Gọn (Compact)",
        ["Settings_Density_Comfortable"] = "Cân đối (Comfortable)",
        ["Settings_Density_Spacious"] = "Thoáng (Spacious)",
        ["Settings_TextSizeLabel"] = "Tỷ lệ kích thước chữ",
        ["Settings_TextSize_Small"] = "Nhỏ",
        ["Settings_TextSize_Normal"] = "Tiêu chuẩn",
        ["Settings_TextSize_Large"] = "Lớn",
        ["Settings_EnableAnimations"] = "Bật hiệu ứng chuyển cảnh mượt mà",
        ["Settings_ShowSpeedGraph"] = "Hiển thị biểu đồ tốc độ trực tiếp ở thanh Giám sát",
        ["Settings_PreviewSampleTitle"] = "ubuntu-24.04-desktop-amd64.iso",
        ["Settings_PreviewSampleMeta"] = "12.4 MB/s · 8 phân đoạn hoạt động · Còn lại 01:18",
        ["Settings_AutoExtract"] = "Tự động giải nén tệp lưu trữ (.zip, .rar, .7z) khi tải xong",
        ["Settings_DefenderScan"] = "Quét tệp sau khi tải bằng Windows Defender (MpCmdRun.exe)",
        ["Settings_AutoMoveDir"] = "Thư mục tự động di chuyển tệp hoàn tất (tùy chọn)",
        ["Settings_AutoMovePlaceholder"] = "Để trống nếu giữ trong thư mục theo danh mục",
        ["Settings_BrowserTitle"] = "Tích hợp trình duyệt Native Messaging (Chrome / Edge / Brave / Firefox)",
        ["Settings_BrowserExtPlaceholder"] = "Chromium Extension ID đã tải",
        ["Settings_ExtRulesTitle"] = "Bộ lọc bắt link trình duyệt (Tự đồng bộ sang Extension)",
        ["Settings_ExtMinSizeMb"] = "Dung lượng tối thiểu tự bắt (MB)",
        ["Settings_ExtMonitoredExts"] = "Định dạng tệp theo dõi (ngăn cách dấu phẩy)",
        ["Settings_ExtIgnoredDomains"] = "Tên miền bỏ qua / Blacklist (không bắt link)",
        ["Settings_ExtIgnoredDomainsPlaceholder"] = "localhost, 127.0.0.1, nganhang.example.com",
        ["Settings_MediaToolsTitle"] = "Công cụ trích xuất Media (yt-dlp & FFmpeg)",
        ["Settings_MediaToolsCheck"] = "Kiểm tra phiên bản",
        ["Settings_MediaToolsUpdateYtDlp"] = "Cập nhật yt-dlp",
        ["Settings_MediaToolsUpdateFfmpeg"] = "Cập nhật FFmpeg",
        ["Settings_MediaToolNotInstalled"] = "Chưa cài đặt (bin/)",
        ["Settings_MediaToolInstalled"] = "Đã cài ({0})",
        ["Settings_MediaToolChecking"] = "Đang kiểm tra công cụ media...",
        ["Settings_MediaToolUpdating"] = "Đang tải bản mới nhất của {0}...",
        ["Settings_WebApiEnable"] = "Bật giao diện Web LAN & REST API (Tắt mặc định)",
        ["Settings_WebApiKeyPlaceholder"] = "Khóa API",

        // Quick Refresh Address
        ["Ctx_RefreshAddress"] = "Làm mới địa chỉ tải...",
        ["Refresh_Title"] = "Làm mới địa chỉ tải hết hạn",
        ["Refresh_ProgressInfo"] = "Đã tải {0} / {1} — dữ liệu đã tải sẽ được giữ nguyên.",
        ["Refresh_NewUrlLabel"] = "Địa chỉ tải mới (URL)",
        ["Refresh_CookiesLabel"] = "Cookie mới (tùy chọn)",
        ["Refresh_CookiesPlaceholder"] = "Để trống nếu giữ nguyên hoặc dán Cookie mới",
        ["Refresh_ApplyAndResume"] = "Cập nhật & Tải tiếp",
        ["Refresh_TaskNotFound"] = "Không tìm thấy tác vụ tải xuống.",
        ["Refresh_InvalidUrl"] = "Vui lòng nhập liên kết HTTP, HTTPS, FTP, FTPS hoặc SFTP hợp lệ.",

        // Secondary Dialogs & Overlays
        ["Add_Title"] = "Thêm lượt tải mới",
        ["Add_UrlLabel"] = "Địa chỉ tải xuống (URL)",
        ["Add_SaveDir"] = "Thư mục lưu",
        ["Add_FilenameOpt"] = "Tên tệp (tùy chọn)",
        ["Add_Connections"] = "Số luồng (1–32)",
        ["Add_SpeedLimit"] = "Giới hạn tốc độ (KB/s)",
        ["Add_Category"] = "Danh mục",
        ["Add_Advanced"] = "Nâng cao (Headers, Cookies, Xác thực, Proxy, Checksum)",
        ["Add_Cookies"] = "Cookies",
        ["Add_CustomHeaders"] = "Headers tùy chỉnh (Key: Value mỗi dòng)",
        ["Add_AutoStart"] = "Bắt đầu tải xuống ngay",

        ["Batch_Title"] = "Tải hàng loạt & Mở rộng ký tự đại diện",
        ["Batch_Hint"] = "Danh sách URL hoặc mẫu đại diện (VD: https://example.com/part_[01-50].zip)",
        ["Batch_PasteClipboard"] = "Dán Clipboard",
        ["Batch_ImportTxt"] = "Nhập tệp .txt",
        ["Batch_AutoStart"] = "Tự động tải",
        ["Batch_QueueAll"] = "Đưa tất cả vào hàng đợi",

        ["Media_Title"] = "Trình trích xuất Media (yt-dlp + FFmpeg)",
        ["Media_StreamUrl"] = "Liên kết Video / Stream",
        ["Media_ProbeFormats"] = "Quét định dạng",
        ["Media_ExtractAudio"] = "Tách âm thanh",
        ["Media_EmbedSubtitles"] = "Nhúng phụ đề",
        ["Media_ColFormat"] = "Chất lượng / Codec",
        ["Media_ColExt"] = "Đuôi",

        ["Torrent_Title"] = "BitTorrent & Magnet",
        ["Torrent_SourceLabel"] = "Đường dẫn .torrent hoặc liên kết Magnet",
        ["Torrent_Inspect"] = "Phân tích",
        ["Torrent_UploadCap"] = "Giới hạn Upload (KB/s)",
        ["Torrent_StopRatio"] = "Tỷ lệ dừng Seed",
        ["Torrent_SelectAll"] = "Chọn hết",
        ["Torrent_SelectNone"] = "Bỏ chọn",
        ["Torrent_ColGet"] = "Tải",
        ["Torrent_ColFile"] = "Tệp",
        ["Torrent_Start"] = "Bắt đầu Torrent",

        ["Queues_Title"] = "Quản lý Hàng đợi & Lịch trình",
        ["Queues_Name"] = "Tên hàng đợi",
        ["Queues_MaxConcurrent"] = "Số lượt tải đồng thời (1–16)",
        ["Queues_EnableSchedule"] = "Bật khung giờ chạy tự động",
        ["Queues_StartTime"] = "Giờ bắt đầu (HH:mm)",
        ["Queues_StopTime"] = "Giờ kết thúc (HH:mm)",
        ["Queues_PostAction"] = "Hành động khi hoàn tất hàng đợi",
        ["Queues_Save"] = "Lưu hàng đợi",

        ["Rules_Title"] = "Quy tắc tự động phân loại",
        ["Rules_CategoryName"] = "Tên danh mục",
        ["Rules_RuleType"] = "Loại quy tắc (RegexFilename > RegexDomain > Extension)",
        ["Rules_Priority"] = "Độ ưu tiên",
        ["Rules_Pattern"] = "Mẫu khớp (VD: .iso, .tar.gz hoặc ^ubuntu.*\\.iso$)",
        ["Rules_TargetDir"] = "Thư mục đích",
        ["Rules_EnableRule"] = "Kích hoạt quy tắc phân loại này",
        ["Rules_SaveRule"] = "Lưu quy tắc",

        ["Details_Title"] = "Chi tiết tác vụ",
        ["Details_RefreshLabel"] = "Làm mới đường dẫn tải (giữ nguyên dữ liệu đã tải)",
        ["Details_RefreshBtn"] = "Làm mới link",
        ["Details_TabChunks"] = "Bản đồ phân đoạn",
        ["Details_TabLogs"] = "Nhật ký kết nối",

        ["Power_Title"] = "Hành động nguồn theo lịch",
        ["Power_RunNow"] = "Thực thi ngay",

        ["Widget_OpenApp"] = "Mở ứng dụng",
        ["Widget_ActiveDownloads"] = "Đang tải xuống",
        ["Widget_HideToTray"] = "Ẩn xuống khay chạy ngầm",
        ["Widget_ExitApp"] = "Tắt hoàn toàn",
        ["Widget_HideTooltip"] = "Ẩn widget (vẫn chạy ngầm dưới khay hệ thống)",
        ["Widget_ExitTooltip"] = "Tắt hoàn toàn JustDownIt",
        ["DropZone_DefaultText"] = "Thả URL"
    };
}
