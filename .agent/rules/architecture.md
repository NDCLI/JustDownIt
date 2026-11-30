# JustDownIt Architectural Rules & Constraints

These rules are non-negotiable across every milestone. Any PR, refactor, or generated code violating these boundaries must be rejected.

## 1. OS Compatibility (Windows 10 Build 19041+ & Windows 11)
- Target `net8.0-windows10.0.19041.0` (`TargetPlatformMinVersion` = `10.0.19041.0`) for Desktop/Tests and `net8.0` for Core/Data/WebApi/NativeHost.
- Every Windows 11-specific API (`Mica`, `DWMWA_WINDOW_CORNER_PREFERENCE`, HTTP/3 `MsQuic`, EcoQoS `ProcessPowerThrottling`, WinRT Toast nuances) **MUST** be guarded by OS version checks (`OperatingSystem.IsWindowsVersionAtLeast(10, 0, ...)` / `Environment.OSVersion`) and `try/catch` fallbacks so Windows 10 (2004 / 19041 through 22H2) runs cleanly with zero crashes or visual glitches.
- Taskbar Mini-Widget **MUST** explicitly support all 4 docking edges (`ABE_BOTTOM`, `ABE_TOP`, `ABE_LEFT`, `ABE_RIGHT`), Taskbar Auto-Hide, Per-Monitor V2 DPI scaling, and fullscreen suppression (`SHQueryUserNotificationState`).

## 2. Clean Architecture & Project Dependency Boundaries
- `JustDownIt.Core` (`net8.0`): Zero dependencies on WPF, WinUI, ASP.NET Core, or SQLite. Houses domain models, interfaces, download engine, protocol handlers, Eco abstractions, queue/scheduler, categorization, media/torrent abstractions, and post-processing.
- `JustDownIt.Data` (`net8.0`): Depends **only** on `JustDownIt.Core`. Houses SQLite WAL persistence (`Microsoft.Data.Sqlite` + `Dapper`), migrations, `SQLITE_BUSY` retry wrapper, and repositories.
- `JustDownIt.WebApi` (`net8.0`, Library): Depends **only** on `JustDownIt.Core` and `Microsoft.AspNetCore.App`. Embedded Kestrel + SignalR remote UI/API. **Disabled by default** (`RemoteWebHostOptions.Enabled == false`).
- `JustDownIt.NativeHost` (`net8.0`, Exe): Lightweight Native Messaging host (`stdin`/`stdout` ↔ Named Pipe `JustDownItPipe`). Zero WPF, SQLite, or WebApi dependencies to guarantee sub-50 ms cold start.
- `JustDownIt.Desktop` (`net8.0-windows10.0.19041.0`, WinExe): Composition Root, WPF Views (`WPF-UI`), ViewModels (`CommunityToolkit.Mvvm`), Win32 interop, System Tray, Taskbar Mini-Widget, Drop Zone.
- `JustDownIt.BrowserExtension`: Manifest V3 extension supporting Chrome, Edge, Brave, and Firefox.

## 3. Strict MVVM (`CommunityToolkit.Mvvm`)
- **Zero business logic in code-behind (`.xaml.cs`).**
- Code-behind is restricted strictly to `InitializeComponent()`, DI/`DataContext` wiring, and unavoidable Win32/HWND/DragDrop/Window lifecycle interop (`HwndSource`, `SHAppBarMessage`, `WM_CLIPBOARDUPDATE`).
- All engine-to-ViewModel updates must go through strict UI throttling: **300 ms on AC power**, **1000 ms on DC / Battery Saver**.

## 4. High-Throughput I/O & Low GC Pressure
- **Zero-Merge I/O:** Pre-allocate target temp files (`.jdi.part`) and write concurrently at exact byte offsets using thread-safe `System.IO.RandomAccess` (`SafeFileHandle`). Never split into temp part files that require post-download concatenation.
- **Buffer Pooling:** Rent buffers from `ArrayPool<byte>.Shared` and batch flush to disk (**1 MB on AC**, **4 MB on DC**) to reduce SSD wakeups and Gen2 GC collections.
- **Dynamic Work-Stealing:** When a worker finishes its assigned range, locate the active segment with the largest remaining byte range **> 512 KB** (`524_288` bytes), atomically bisect its remaining range, and hand the second half to the idle worker.

## 5. Eco Engine & True Zero-CPU Idle
- When zero downloads are active, **all** periodic engine/UI/speed timers must be completely stopped (0% idle CPU).
- Clipboard URL detection must use Win32 `AddClipboardFormatListener` / `WM_CLIPBOARDUPDATE` hooks—never polling loops.
- Background workers and idle state leverage Win32 EcoQoS (`SetProcessInformation` with `ProcessPowerThrottling` / `PROCESS_POWER_THROTTLING_EXECUTION_SPEED`) guarded safely for Windows 10/11 compatibility.
- Closing `MainWindow` minimizes to System Tray and unloads heavy visual resources/charts.

## 6. Portable-First Persistence
- Resolve `config.json`, `justdownit.db`, `logs/`, and `bin/` (`yt-dlp.exe`, `ffmpeg.exe`) relative to `AppContext.BaseDirectory` by default.
- Never write to the Windows Registry automatically on startup. Registry writes are permitted **only** when the user explicitly toggles *Startup with Windows* (`HKCU\...\Run`) or *Install Browser Native Messaging* (`HKCU\Software\Google\Chrome\NativeMessagingHosts\...`, Edge, Brave, Firefox).

## 7. Verification Gate
- After every milestone, run `dotnet build JustDownIt.sln` and `dotnet test JustDownIt.sln`.
- Do not advance to the next milestone until builds and tests pass cleanly with zero regressions.

## 8. Git Workflow Rule
- Every completed and verified milestone must be committed using **Conventional Commits** (`chore:`, `feat(core):`, `feat(ui):`, `fix(...):`, etc.) and pushed to `origin main` **only** after `dotnet build JustDownIt.sln` and `dotnet test JustDownIt.sln` pass with **0 warnings and 0 errors**.
