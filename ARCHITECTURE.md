# JustDownIt — System Architecture Specification

## 1. Ecosystem Identity & Portable Layout

**JustDownIt** is a minimalist, battery-conscious, high-performance Windows 10/11 download manager built in `.NET 8.0` to complement `JustCryptDns`. It shares the same engineering ethos: portable-first execution, zero background bloat, adaptive Fluent UI, and strict separation of concerns.

### Portable Directory Layout (`AppContext.BaseDirectory`)
```text
JustDownIt/
├── JustDownIt.exe                 # JustDownIt.Desktop (WPF + Win32 + Tray + Mini-Widget)
├── JustDownIt.NativeHost.exe      # Lightweight stdin/stdout <-> Named Pipe bridge
├── config.json                    # Portable user settings
├── justdownit.db                  # SQLite database (WAL mode: -wal / -shm alongside)
├── bin/
│   ├── yt-dlp.exe                 # Optional external media extractor
│   └── ffmpeg.exe                 # Optional muxer/transcoder
├── logs/                          # Rolling Serilog diagnostics
└── extension/                     # Unpacked Manifest V3 extension (Chrome/Edge/Brave/Firefox)
```

### Project Dependency Graph
```mermaid
flowchart TD
    Desktop["JustDownIt.Desktop<br/>(net8.0-windows10.0.19041.0, WPF-UI)"]
    Data["JustDownIt.Data<br/>(net8.0, SQLite WAL + Dapper)"]
    WebApi["JustDownIt.WebApi<br/>(net8.0, Kestrel + SignalR)"]
    Core["JustDownIt.Core<br/>(net8.0, Engine & Domain)"]
    NativeHost["JustDownIt.NativeHost<br/>(net8.0, Console IPC Bridge)"]
    Ext["JustDownIt.BrowserExtension<br/>(Manifest V3 JS)"]
    Tests["JustDownIt.Tests<br/>(xUnit)"]

    Desktop --> Core
    Desktop --> Data
    Desktop --> WebApi
    Data --> Core
    WebApi --> Core
    Ext -. "Native Messaging (4B LE + JSON)" .-> NativeHost
    NativeHost -. "Named Pipe: JustDownItPipe" .-> Desktop
    Tests --> Core
    Tests --> Data
    Tests --> WebApi
    Tests --> NativeHost
    Tests --> Desktop
```

---

## 2. SQLite Schema & Resilience Design (WAL Mode)

### Connection Configuration & `SQLITE_BUSY` Retry Policy
Every connection opened by `JustDownIt.Data` applies:
```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA busy_timeout = 5000;
PRAGMA foreign_keys = ON;
PRAGMA temp_store = MEMORY;
PRAGMA cache_size = -8000;
```
All write operations wrap execution in a jittered exponential backoff retry policy targeting `SqliteErrorCode == 5` (`SQLITE_BUSY`) and `6` (`SQLITE_LOCKED`) up to 5 attempts (25 ms → 50 ms → 100 ms → 200 ms → 400 ms + random jitter).

### Database Schema (Migration `001_InitialSchema`)
```sql
CREATE TABLE IF NOT EXISTS schema_migrations (
    version     INTEGER PRIMARY KEY,
    name        TEXT NOT NULL,
    applied_at  TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS queues (
    id                TEXT PRIMARY KEY,
    name              TEXT NOT NULL UNIQUE,
    max_concurrent    INTEGER NOT NULL DEFAULT 4,
    schedule_enabled  INTEGER NOT NULL DEFAULT 0,
    start_time        TEXT NULL,          -- HH:mm (24h)
    stop_time         TEXT NULL,          -- HH:mm (24h)
    days_mask         INTEGER NOT NULL DEFAULT 127,
    post_action       INTEGER NOT NULL DEFAULT 0, -- 0=None, 1=Shutdown, 2=Hibernate
    is_default        INTEGER NOT NULL DEFAULT 0,
    created_at        TEXT NOT NULL
);

INSERT OR IGNORE INTO queues (id, name, max_concurrent, schedule_enabled, start_time, stop_time, days_mask, post_action, is_default, created_at)
VALUES
    ('main',  'Main Queue',  4, 0, NULL,    NULL,    127, 0, 1, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
    ('night', 'Night Queue', 2, 1, '00:00', '06:00', 127, 0, 0, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));

CREATE TABLE IF NOT EXISTS downloads (
    id                           TEXT PRIMARY KEY,
    url                          TEXT NOT NULL,
    original_url                 TEXT NOT NULL,
    filename                     TEXT NOT NULL,
    save_directory               TEXT NOT NULL,
    final_path                   TEXT NOT NULL,
    temp_path                    TEXT NOT NULL,
    protocol                     INTEGER NOT NULL, -- 0=Http,1=Ftp,2=Sftp,3=Media,4=Torrent
    status                       INTEGER NOT NULL, -- 0=Queued,1=Probing,2=Downloading,3=Paused,4=Verifying,5=PostProcessing,6=Seeding,7=Completed,8=Failed,9=Canceled
    category                     TEXT NOT NULL DEFAULT 'General',
    queue_id                     TEXT NOT NULL DEFAULT 'main',
    total_bytes                  INTEGER NOT NULL DEFAULT -1,
    downloaded_bytes             INTEGER NOT NULL DEFAULT 0,
    supports_ranges              INTEGER NOT NULL DEFAULT 0,
    etag                         TEXT NULL,
    last_modified                TEXT NULL,
    mime_type                    TEXT NULL,
    headers_json                 TEXT NULL,
    cookies_json                 TEXT NULL,
    auth_type                    INTEGER NOT NULL DEFAULT 0,
    auth_payload                 TEXT NULL,
    proxy_json                   TEXT NULL,
    max_connections              INTEGER NOT NULL DEFAULT 8,
    speed_limit_bps              INTEGER NOT NULL DEFAULT 0,
    expected_hash_algo           TEXT NULL,
    expected_hash_value          TEXT NULL,
    actual_hash_value            TEXT NULL,
    hash_verified                INTEGER NULL,
    media_format_id              TEXT NULL,
    torrent_info_hash            TEXT NULL,
    torrent_selected_files_json  TEXT NULL,
    share_ratio_limit            REAL NULL,
    upload_limit_bps             INTEGER NOT NULL DEFAULT 0,
    error_message                TEXT NULL,
    retry_count                  INTEGER NOT NULL DEFAULT 0,
    created_at                   TEXT NOT NULL,
    started_at                   TEXT NULL,
    completed_at                 TEXT NULL,
    updated_at                   TEXT NOT NULL,
    FOREIGN KEY (queue_id) REFERENCES queues(id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS ix_downloads_status ON downloads(status);
CREATE INDEX IF NOT EXISTS ix_downloads_queue_status ON downloads(queue_id, status);
CREATE INDEX IF NOT EXISTS ix_downloads_category ON downloads(category);

CREATE TABLE IF NOT EXISTS download_chunks (
    download_id     TEXT NOT NULL,
    chunk_index     INTEGER NOT NULL,
    start_offset    INTEGER NOT NULL,
    end_offset      INTEGER NOT NULL,
    current_offset  INTEGER NOT NULL,
    state           INTEGER NOT NULL, -- 0=Pending, 1=Active, 2=Completed, 3=Failed
    updated_at      TEXT NOT NULL,
    PRIMARY KEY (download_id, chunk_index),
    FOREIGN KEY (download_id) REFERENCES downloads(id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS category_rules (
    id                TEXT PRIMARY KEY,
    category_name     TEXT NOT NULL,
    target_directory  TEXT NOT NULL,
    priority          INTEGER NOT NULL DEFAULT 100,
    rule_type         INTEGER NOT NULL, -- 0=Extension, 1=RegexFilename, 2=RegexDomain
    pattern           TEXT NOT NULL,
    is_enabled        INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE IF NOT EXISTS download_logs (
    id           INTEGER PRIMARY KEY AUTOINCREMENT,
    download_id  TEXT NOT NULL,
    timestamp    TEXT NOT NULL,
    level        TEXT NOT NULL,
    message      TEXT NOT NULL,
    FOREIGN KEY (download_id) REFERENCES downloads(id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS ix_download_logs_download_id ON download_logs(download_id, id DESC);

CREATE TABLE IF NOT EXISTS app_settings (
    key         TEXT PRIMARY KEY,
    value       TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);
```

---

## 3. Core C# Interfaces (`JustDownIt.Core`)

```csharp
namespace JustDownIt.Core.Abstractions;

public interface IDownloadEngine : IAsyncDisposable
{
    event EventHandler<EngineSnapshot>? SnapshotUpdated;
    Task InitializeAsync(CancellationToken ct = default);
    Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default);
    Task StartAsync(string downloadId, CancellationToken ct = default);
    Task PauseAsync(string downloadId, CancellationToken ct = default);
    Task ResumeAsync(string downloadId, CancellationToken ct = default);
    Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default);
    Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default);
    IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots();
}

public interface IDownloadProtocolHandler
{
    DownloadProtocol Protocol { get; }
    bool CanHandle(Uri uri);
    Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct);
    Task DownloadAsync(DownloadTaskContext context, CancellationToken ct);
}

public interface ISegmentCoordinator
{
    void InitializeSegments(IReadOnlyList<DownloadChunk> initialChunks);
    bool TryAcquireNextSegment(int workerId, out SegmentLease? lease);
    bool TryStealWork(int workerId, out SegmentLease? stolenLease);
    void ReportProgress(int chunkIndex, long newCurrentOffset);
    void MarkCompleted(int chunkIndex);
    IReadOnlyList<DownloadChunk> GetSnapshot();
}

public interface IBandwidthLimiter
{
    long GlobalLimitBytesPerSecond { get; set; }
    void SetDownloadLimit(string downloadId, long bytesPerSecond);
    ValueTask ThrottleAsync(string downloadId, int byteCount, CancellationToken ct);
}

public interface IHashVerifier
{
    Task<string> ComputeAsync(string filePath, HashAlgorithmType algorithm, IProgress<double>? progress = null, CancellationToken ct = default);
    Task<HashVerificationResult> VerifyAsync(string filePath, HashAlgorithmType algorithm, string expectedHash, IProgress<double>? progress = null, CancellationToken ct = default);
}

public interface IEcoPowerService : IDisposable
{
    PowerProfile CurrentProfile { get; }
    event EventHandler<PowerProfile>? ProfileChanged;
    EcoPolicy GetCurrentPolicy();
    void SetActiveDownloadCount(int activeCount);
}

public interface IEcoQoSController
{
    bool IsSupported { get; }
    void SetEcoMode(bool enable);
}

public interface IQueueManager
{
    Task<IReadOnlyList<DownloadQueue>> GetQueuesAsync(CancellationToken ct = default);
    Task SaveQueueAsync(DownloadQueue queue, CancellationToken ct = default);
    Task DeleteQueueAsync(string queueId, CancellationToken ct = default);
    Task DispatchPendingAsync(CancellationToken ct = default);
}

public interface ISchedulerService : IAsyncDisposable
{
    void Start();
    void Stop();
}

public interface ICategorizationService
{
    Task<CategorizationResult> ResolveAsync(string filename, Uri sourceUri, string defaultRootDir, CancellationToken ct = default);
}

public interface IPostProcessor
{
    Task ExecuteAsync(DownloadItem item, PostProcessOptions options, CancellationToken ct = default);
}

public interface IMediaEngine
{
    bool IsAvailable { get; }
    Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default);
    Task DownloadMediaAsync(DownloadTaskContext context, string formatId, CancellationToken ct = default);
}

public interface ITorrentEngine : IAsyncDisposable
{
    Task<TorrentMetadata> InspectTorrentAsync(string sourcePathOrMagnet, CancellationToken ct = default);
    Task DownloadTorrentAsync(DownloadTaskContext context, IReadOnlyList<int>? selectedFileIndices, CancellationToken ct = default);
}

public interface IRemoteWebHostService : IAsyncDisposable
{
    bool IsRunning { get; }
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}

public interface IDownloadRepository
{
    Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(DownloadItem item, CancellationToken ct = default);
    Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default);
    Task DeleteAsync(string downloadId, CancellationToken ct = default);
    Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default);
    Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default);
}

public interface IQueueRepository
{
    Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default);
    Task DeleteAsync(string queueId, CancellationToken ct = default);
}

public interface ICategoryRuleRepository
{
    Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(CategoryRule rule, CancellationToken ct = default);
    Task DeleteAsync(string ruleId, CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default);
}
```

---

## 4. Dynamic Segmentation, Work-Stealing & Zero-Merge I/O

1. **Pre-Allocation:** When `Content-Length > 0`, open `SafeFileHandle` via `File.OpenHandle(tempPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, FileOptions.Asynchronous, preallocationSize: totalBytes)`. If the filesystem rejects preallocation or size is unknown, fall back cleanly to growing writes. On completion, close handle and atomically rename `.jdi.part` → final path.
2. **Pooled Buffered RandomAccess Writes:**
   - Each worker rents a flush buffer from `ArrayPool<byte>.Shared` (`1 MB` on AC, `4 MB` on DC/Battery Saver).
   - Network stream reads accumulate in the rented buffer until full, chunk ends, or cancellation/pause is requested, then flush via `RandomAccess.WriteAsync(handle, memory, writeOffset, ct)` at the exact byte offset—requiring **zero** post-download file merging.
3. **Thread-Safe Work-Stealing Protocol (`MinStealThreshold = 524_288` bytes / 512 KB):**
   - `SegmentCoordinator` maintains a lock-protected table of `SegmentLease` records (`ChunkIndex`, `StartOffset`, `CurrentOffset`, `EndOffset`, `State`).
   - When Worker B finishes its chunk, it calls `TryStealWork`:
     - Under coordinator lock, find the `Active` segment `V` with maximum `(V.EndOffset - V.CurrentOffset + 1)`.
     - If remaining bytes `> 524_288`, compute `mid = V.CurrentOffset + (remaining / 2)`.
     - Shrink `V.EndOffset = mid` and issue new `SegmentLease` `[mid + 1, oldEnd]` to Worker B.
   - Worker A reads its `EndOffset` atomically on every read/write iteration and truncates/stops immediately when `CurrentOffset > EndOffset`, guaranteeing **zero overlapping writes** and **zero lost bytes**.
4. **Crash-Safe Offset Checkpointing:** Every flush updates `CurrentOffset` in memory and triggers debounced SQLite WAL batch persistence so abrupt process termination loses at most the unflushed in-memory window and resumes cleanly on restart.

---

## 5. IPC JSON Protocol (Browser Extension ↔ `NativeHost` ↔ `Desktop`)

- **Wire Framing (both Native Messaging `stdin`/`stdout` and Named Pipe `\\.\pipe\JustDownItPipe`):**
  - 4-byte Little-Endian unsigned integer (`uint32`) payload length `L` (`1 <= L <= 1_048_576`).
  - `L` bytes of UTF-8 JSON.
- **Pipe Security & Auto-Launch:**
  - `Desktop` creates `NamedPipeServerStream("JustDownItPipe", PipeDirection.InOut, maxNumberOfServerInstances: 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous)` restricted to the current Windows user SID (`PipeSecurity`).
  - `NativeHost` attempts connection with 300 ms timeout. If unavailable, it locates `JustDownIt.exe` in `AppContext.BaseDirectory`, spawns it with `--minimized`, and retries connection up to 5 seconds.
- **Message Types:**
  ```json
  // Browser -> Desktop
  { "type": "ping", "requestId": "uuid" }
  {
    "type": "add_download",
    "requestId": "uuid",
    "url": "https://cdn.example.com/archive.zip",
    "filename": "archive.zip",
    "cookies": "session=abc",
    "userAgent": "Mozilla/5.0 ...",
    "referer": "https://example.com/",
    "mimeType": "application/zip",
    "fileSize": 104857600,
    "headers": { "Authorization": "Bearer ..." }
  }
  {
    "type": "sniffed_media",
    "requestId": "uuid",
    "pageUrl": "https://example.com/watch",
    "pageTitle": "Sample Video",
    "streamUrl": "https://cdn.example.com/master.m3u8",
    "streamType": "hls",
    "headers": {}
  }
  { "type": "get_config", "requestId": "uuid" }

  // Desktop -> Browser
  { "type": "pong", "requestId": "uuid", "version": "0.1.0" }
  { "type": "ack", "requestId": "uuid", "ok": true, "downloadId": "dl_123" }
  {
    "type": "config_sync",
    "requestId": "uuid",
    "interceptEnabled": true,
    "minFileSizeBytes": 5242880,
    "monitoredExtensions": [".zip", ".rar", ".7z", ".iso", ".exe", ".msi", ".mp4", ".mkv", ".mp3", ".pdf"]
  }
  { "type": "error", "requestId": "uuid", "code": "PIPE_UNAVAILABLE", "message": "..." }
  ```

---

## 6. LAN Remote Web API & SignalR (`JustDownIt.WebApi`)

- **Default State:** Disabled (`Enabled = false`). Zero Kestrel/port overhead unless explicitly enabled in Settings.
- **Auth:** Randomly generated 32-byte hex API key validated via `X-Api-Key` HTTP header (or `?access_token=` query string for SignalR `/hubs/downloads`). Constant-time comparison (`CryptographicOperations.FixedTimeEquals`).
- **Endpoints:**
  - `GET /` — Single-file mobile-responsive Dark Mode HTML/CSS/JS control panel.
  - `GET /api/downloads` — Current list & aggregate status.
  - `POST /api/downloads` — Add new download URL.
  - `POST /api/downloads/{id}/pause` — Pause active task.
  - `POST /api/downloads/{id}/resume` — Resume paused/failed task.
  - `DELETE /api/downloads/{id}` — Remove (and optionally delete file).
  - `GET /api/stats` — Aggregate speed, active count, power mode (`AC`/`DC`).
  - `WS /hubs/downloads` — SignalR hub pushing throttled progress snapshots while clients are connected.

---

## 7. Windows 10 (19041+) vs Windows 11 (22000+) Compatibility & Fallback Matrix

| Feature / API | Windows 11 (`Build >= 22000`) | Windows 10 (`Build 19041–21999`) | Guard / Fallback Strategy |
|---|---|---|---|
| **Window Backdrop** | `WPF-UI` `WindowBackdropType.Mica` / `Acrylic` | Clean dark/light solid Fluent surface + crisp 1 px themed border (optional DWM accent blur) | Check `OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)` before applying Mica |
| **Window Corners** | `DwmSetWindowAttribute(DWMWA_WINDOW_CORNER_PREFERENCE)` (`DWMWCP_ROUND`) | Standard sharp/WPF rounded border chrome | Guard with `Build >= 22000`; ignore `HRESULT` failure silently |
| **Immersive Dark Titlebar** | `DWMWA_USE_IMMERSIVE_DARK_MODE` (`attr = 20`) | `attr = 20` on 2004+ (19041+), fallback `attr = 19` if rejected | Try `20` then `19`, never throw on failure |
| **HTTP/3 (QUIC)** | Native `MsQuic` when TLS 1.3 + QUIC available | Automatic, silent fallback to HTTP/2 → HTTP/1.1 in `SocketsHttpHandler` | `HttpVersionPolicy.RequestVersionOrLower` (`HttpVersion.Version30`) wrapped safely |
| **EcoQoS Efficiency Mode** | `SetProcessInformation(ProcessPowerThrottling)` pins background work to E-cores | Best-effort P/Invoke (`PROCESS_POWER_THROTTLING_EXECUTION_SPEED`); silently no-ops if unsupported (`ERROR_INVALID_PARAMETER` / `NOT_SUPPORTED`) | Check `IsWindowsVersionAtLeast(10, 0, 17763)` + catch `EntryPointNotFoundException` / `false` return |
| **Taskbar Mini-Widget** | `WS_EX_TOOLWINDOW \| WS_EX_NOACTIVATE`, bottom-docked tray anchor via `SHAppBarMessage` + Per-Monitor V2 DPI | Supports all 4 Taskbar edges (`ABE_BOTTOM`, `ABE_TOP`, `ABE_LEFT`, `ABE_RIGHT`), Auto-Hide & multi-monitor DPI | Query `ABM_GETTASKBARPOS` + `ABM_GETSTATE` + `MonitorFromRect` + `SHQueryUserNotificationState` |
| **Notifications** | `CommunityToolkit.WinUI.Notifications` native Toast | Native Win10 Action Center Toast; fallback to System Tray balloon tip if Toast fails | Wrap `ToastNotificationManagerCompat` in `try/catch` with `NotifyIcon` balloon fallback |
