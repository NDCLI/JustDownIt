# JustDownIt — Implementation Plan (7 Milestones)

All milestones strictly follow `.agent/rules/architecture.md` and `ARCHITECTURE.md`. Every milestone concludes with a **Verification Gate** (`dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`) before advancing.

---

## Phase 0: Foundation, Architecture & Solution Scaffolding
- **Deliverables:**
  - `.agent/rules/architecture.md`
  - `ARCHITECTURE.md`
  - `IMPLEMENTATION_PLAN.md`
  - `Directory.Build.props`, `.gitignore`, `JustDownIt.sln`
  - All 6 C# projects (`Core`, `Data`, `WebApi`, `NativeHost`, `Desktop`, `Tests`) + `JustDownIt.BrowserExtension` skeleton.
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln` pass cleanly.

---

## Milestone 1: Core Download Engine & SQLite Persistence + xUnit Tests
- **Goal:** High-throughput, crash-resilient multi-protocol download engine backed by SQLite WAL.
- **Deliverables (`JustDownIt.Core` & `JustDownIt.Data`):**
  - Domain models (`DownloadItem`, `DownloadChunk`, `DownloadRequest`, `ProbeResult`, `DownloadQueue`, `CategoryRule`, `DownloadStatus`, `DownloadProtocol`).
  - `SqliteConnectionFactory` (WAL mode, `busy_timeout=5000`, `SQLITE_BUSY`/`SQLITE_LOCKED` jittered retry wrapper) + `DatabaseMigrator` (`001_InitialSchema`).
  - Dapper repositories (`DownloadRepository`, `QueueRepository`, `CategoryRuleRepository`, `SettingsRepository`).
  - `SegmentCoordinator` with dynamic work-stealing (> 512 KB split threshold, atomic range handoff).
  - `ZeroMergeFileWriter` using `File.OpenHandle` pre-allocation, `ArrayPool<byte>.Shared` rented buffers, and `RandomAccess.WriteAsync`.
  - Protocol handlers:
    - `HttpProtocolHandler` (`SocketsHttpHandler`, HTTP/3 QUIC with silent HTTP/2→HTTP/1.1 fallback, proxy, custom headers, cookies, Basic/Bearer auth, exponential backoff retry, `RefreshDownloadUrlAsync`).
    - `FtpProtocolHandler` (`FluentFTP`).
    - `SftpProtocolHandler` (`SSH.NET`).
  - `TokenBucketBandwidthLimiter` (global + per-download speed caps).
  - `HashVerifier` (async MD5, SHA-1, SHA-256).
  - `DownloadEngine` orchestrator + `PortableSettingsStore` (`config.json`).
- **Tests (`JustDownIt.Tests`):**
  - In-process mock HTTP `Range` server tests (16-32 connections, work-stealing verification, byte-for-byte SHA-256 match).
  - Non-range fallback test (single-stream fallback when `Accept-Ranges` absent).
  - Disconnect/crash simulation + SQLite chunk offset resume + `RefreshDownloadUrlAsync` URL swap test.
  - Token Bucket bandwidth throttling & SQLite WAL concurrent write stress test.
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`.

---

## Milestone 2: Eco / Battery Engine & Clipboard Hook
- **Goal:** Battery-aware resource scaling, Win32 EcoQoS, True Zero-CPU Idle, and event-driven clipboard monitoring.
- **Deliverables (`JustDownIt.Core` & `JustDownIt.Desktop`):**
  - `Win32EcoQoSController` (`SetProcessInformation` with `ProcessPowerThrottling`, OS-guarded for Win10/11).
  - `EcoPowerService` listening to `SystemEvents.PowerModeChanged` + `GetSystemPowerStatus` (AC vs DC/Battery Saver policy: concurrency cap, 1 MB vs 4 MB flush buffer, 300 ms vs 1000 ms UI cadence, animation toggle).
  - Zero-CPU Idle coordinator in `DownloadEngine` (stops all periodic speed/checkpoint timers when active count == 0).
  - `ClipboardMonitorService` using hidden message-only HWND + `AddClipboardFormatListener` / `WM_CLIPBOARDUPDATE` (zero polling).
- **Tests (`JustDownIt.Tests`):**
  - Eco policy switching unit tests (AC vs DC concurrency/buffer/UI interval).
  - Idle timer shutdown verification (zero timer ticks when idle).
  - EcoQoS P/Invoke safety test on current Windows host (never throws).
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`.

---

## Milestone 3: Adaptive Desktop UI (Win10/11), Taskbar Mini-Widget & Drop Zone
- **Goal:** Minimalist Fluent WPF application with zero code-behind business logic and Win10/11 visual/shell parity.
- **Deliverables (`JustDownIt.Desktop`):**
  - `Win32WindowHelper` (Mica/Acrylic on Win11 >= 22000; solid Fluent + crisp border on Win10; dark titlebar fallback).
  - `MainWindow` + `MainViewModel`: Left Sidebar (Categories, Statuses, Queues, Torrent), Top Bar (Add URL, Start, Pause, Stop All, Settings, Search), Data Grid (Filename + shell icon, Size, Progress, Speed, ETA, Connections, Status, full Context Menu), Collapsible Inspector (live speed graph, visual **Chunk Map**, Connection Logs), `TaskbarItemInfo` progress overlay.
  - `TaskbarMiniWidget` + `MiniWidgetViewModel`: `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`, `SHAppBarMessage` docking across **all 4 edges** (`ABE_BOTTOM`, `ABE_TOP`, `ABE_LEFT`, `ABE_RIGHT`), Auto-Hide awareness, Per-Monitor V2 DPI scaling, fullscreen auto-hide (`SHQueryUserNotificationState`), Quick Flyout for Pause/Resume.
  - `DropZoneWindow` (optional always-on-top drag-and-drop URL target).
  - Decoupled dialogs/windows: `AddDownloadDialog`, `SettingsWindow`, `TaskDetailsWindow`.
  - System Tray (`WPF-UI.Tray`), close-to-tray visual unloading, `ToastNotificationService` (`CommunityToolkit.WinUI.Notifications` + Tray fallback), strict 300 ms AC / 1000 ms DC UI throttling.
- **Tests (`JustDownIt.Tests`):**
  - ViewModel unit tests (`MainViewModel`, `AddDownloadViewModel`, `SettingsViewModel`), UI throttling tests, and 4-edge Mini-Widget geometry calculation tests across mock monitor/DPI bounds.
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`.

---

## Milestone 4: Queues, Scheduler, Regex Categorization, Batch Wildcards & Post-Processing
- **Goal:** Full automation pipeline from URL batching to post-download extraction, Defender scanning, and system power actions.
- **Deliverables:**
  - `QueueManager` & `SchedulerService` (Main Queue, Night Queue, custom queues, per-queue concurrency, start/stop time windows, completion action).
  - `QueueManagerWindow` & `QueueManagerViewModel`.
  - `CategorizationService` (priority: RegexFilename > RegexDomain > Extension > Default).
  - `BatchUrlExpander` (`.txt` import, Clipboard list, numeric/alpha wildcard expansion e.g. `part_[01-50].zip` with live preview in `BatchDownloadDialog`).
  - `PostProcessor` (`SharpCompress` archive extraction `.zip`/`.rar`/`.7z`, Windows Defender `MpCmdRun.exe -Scan -ScanType 3`, auto-move, 30-second cancellable `PowerCountdownDialog` for Shutdown/Hibernate).
- **Tests (`JustDownIt.Tests`):**
  - Wildcard expansion tests, Regex vs Extension precedence tests, Queue concurrency/schedule window evaluation tests, `SharpCompress` auto-extract integration test.
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`.

---

## Milestone 5: `NativeHost`, Manifest V3 Browser Extension & `yt-dlp`/`FFmpeg` Media Engine
- **Goal:** Seamless browser download capture, media stream sniffing, and 4K/8K media/audio extraction.
- **Deliverables:**
  - `JustDownIt.NativeHost`: 4-byte LE framing `stdin`/`stdout` ↔ Named Pipe `JustDownItPipe` client with auto-launch (`JustDownIt.exe --minimized`).
  - `NamedPipeIpcServer` in `JustDownIt.Desktop` + `NativeMessagingInstaller` (one-click HKCU Registry manifest setup for Chrome, Edge, Brave, Firefox in `SettingsWindow`).
  - `JustDownIt.BrowserExtension` (MV3): `downloads.onCreated` interception (extension + > 5 MB threshold), `Alt`/`Ctrl` click bypass via `content.js`, `webRequest` media stream sniffer (`.m3u8`, `.mpd`, video streams), Extension Popup showing sniffed streams & Desktop connection status.
  - `YtDlpMediaEngine`: `yt-dlp -J` JSON format parser, resolution/audio (MP3/FLAC/M4A) & subtitle embedding selection dialog, `FFmpeg` muxing, live stdout progress/speed parsed into the main Data Grid.
- **Tests (`JustDownIt.Tests`):**
  - Native Messaging 4-byte LE framing round-trip tests, Named Pipe IPC client/server integration test, `yt-dlp -J` JSON parser & stdout progress regex tests.
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`.

---

## Milestone 6: BitTorrent (`MonoTorrent`) & Optional LAN Remote Web UI / REST API
- **Goal:** Full torrent/magnet client integration and disabled-by-default LAN remote control.
- **Deliverables:**
  - `MonoTorrentEngine` (`.torrent` & `magnet:` inspection, selective file tree checkboxes in `TorrentFileSelectionDialog`, Seeders/Peers metrics, upload bandwidth limit, auto-stop seeding at Share Ratio target).
  - `JustDownIt.WebApi`: `RemoteWebHostService` (disabled by default; Kestrel + SignalR `/hubs/downloads`, constant-time `X-Api-Key` / `access_token` auth, `GET/POST/DELETE /api/downloads`, `pause`/`resume`, `GET /api/stats`, embedded mobile-responsive Dark Mode single-file HTML/CSS/JS Web UI).
- **Tests (`JustDownIt.Tests`):**
  - Torrent metadata/selective-download unit tests, WebApi default-disabled test, `WebApplicationFactory`/Kestrel API Key auth + REST + SignalR tests.
- **Verification Gate:** `dotnet build JustDownIt.sln` + `dotnet test JustDownIt.sln`.

---

## Milestone 7: Deep Code Audit, Stress Verification & Release Readiness
- **Goal:** Rigorous end-to-end audit and stress testing across every architectural invariant.
- **Audit Checklist:**
  1. Concurrency & Work-Stealing safety under 32 active threads (`SegmentCoordinator` + `RandomAccess` stress test).
  2. Crash-recovery test: abort mid-download with 32 active chunks, reload from SQLite WAL, resume to completion, verify SHA-256.
  3. Memory & handle disposal audit (zero leaked `SafeFileHandle`, `HttpResponseMessage`, `ArrayPool` buffers, or `CancellationTokenSource`).
  4. True Zero-CPU Idle verification (no active timers or background loops when queue is idle).
  5. Windows 10 (19041+) fallback verification (UI backdrop, HTTP/3 fallback, EcoQoS guard, 4-edge Mini-Widget geometry).
  6. MVVM code-behind compliance audit (zero business logic in `.xaml.cs`).
- **Verification Gate:** Full `dotnet build JustDownIt.sln -c Release` and `dotnet test JustDownIt.sln -c Release` pass 100%.
