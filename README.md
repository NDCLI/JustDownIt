# JustDownIt

High-performance, battery-conscious Windows 10 (Build 19041+) and Windows 11 download manager built with `.NET 8.0`, `WPF` (`WPF-UI`), and `SQLite` WAL persistence, belonging to the minimalist desktop utility ecosystem alongside `JustCryptDns`.

## Core Capabilities

- **Dynamic Multi-Segment Engine & Work-Stealing (`JustDownIt.Core`):** 1–32 concurrent connections per task, automatic range probing with single-stream fallback, seamless > 512 KB range splitting, and Zero-Merge `System.IO.RandomAccess` + `ArrayPool<byte>` buffered disk I/O.
- **Multi-Protocol & Integrity:** HTTP/1.1, HTTP/2, HTTP/3 (silent automatic fallback on Windows 10), FTP (`FluentFTP`), SFTP (`SSH.NET`), SOCKS5/HTTP/HTTPS proxies, Basic/Bearer auth, Custom Headers, Cookies, Token Bucket rate limiting, and async MD5/SHA-1/SHA-256 verification.
- **Crash-Safe SQLite WAL Persistence (`JustDownIt.Data`):** Jittered `SQLITE_BUSY` retry handling, periodic chunk offset checkpoints, expired link refresh (`RefreshDownloadUrlAsync`) without byte loss.
- **Eco & Battery Engine:** Win32 `EcoQoS` (`SetProcessInformation`), AC vs. Battery vs. Battery Saver dynamic throttling (8/6 connections, 4 MB write flush buffer, 1000 ms UI updates), True Zero-CPU idle when no tasks are active, and `WM_CLIPBOARDUPDATE` event hooks.
- **Adaptive Windows 10 & 11 Fluent Desktop UI (`JustDownIt.Desktop`):** Win11 Mica/Acrylic + rounded corners with clean Win10 fallback, 4-edge Taskbar Mini-Widget (`SHAppBarMessage`, Per-Monitor V2 DPI, Auto-Hide & fullscreen hide), Floating Drop Zone, Live Chunk Visualization, and System Tray minimization.
- **Automation, Media & Torrents:** Regex/Extension auto-categorization, batch URL expansion, per-queue concurrency & midnight-wrapping scheduler, optional Defender scan / `.zip`/`.rar`/`.7z` extraction / auto-move, `yt-dlp` + `FFmpeg` media capture, and selective `.torrent`/`magnet:` downloads (`MonoTorrent`).
- **Browser Extension & Opt-In LAN Web UI:** Manifest V3 extension (`JustDownIt.BrowserExtension`) bridged via `JustDownIt.NativeHost` + user-SID ACL Named Pipe, plus disabled-by-default Kestrel/SignalR remote web UI (`JustDownIt.WebApi`).

## Portable-First Storage Layout

By default, all mutable runtime files stay beside the executable directory:

```text
JustDownIt/
├── JustDownIt.exe
├── JustDownIt.NativeHost.exe
├── config.json              # Portable user settings
├── justdownit.db            # SQLite WAL database
├── logs/                    # Daily rolling Serilog logs
├── bin/                     # Optional yt-dlp.exe & ffmpeg.exe
└── extension/               # Unpacked MV3 browser extension
```

No Registry keys are written unless you explicitly enable **Start with Windows** or install **Browser Native Messaging** from **Settings**.

## Build, Test & Package

```powershell
# Restore, build, and run all automated tests (Debug / Release)
dotnet build JustDownIt.sln -c Release
dotnet test JustDownIt.sln -c Release --no-build

# Build self-contained win-x64 portable ZIP + SHA256SUMS.txt
.\tools\Build-Release.ps1 -Version 1.0.0
```

## Browser Extension Setup (Chrome / Edge / Brave)

1. Open `chrome://extensions` (or `edge://extensions`), enable **Developer mode**, and click **Load unpacked**.
2. Select `src\JustDownIt.BrowserExtension` (or the `extension\` folder inside a portable release).
3. Copy the generated Extension ID into **JustDownIt → Settings → Browser Native Messaging Integration → Install**.
