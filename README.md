<div align="center">
  <img src="src/JustDownIt.Desktop/Resources/AppIconSource.png" alt="JustDownIt Logo" width="88" />
  <h1>JustDownIt</h1>
  <p><strong>From Longtygu with Luv &lt;3</strong></p>
  <p>
    Trình quản lý tải xuống tốc độ cực cao, tối ưu tài nguyên cho Windows 10/11<br />
    High-performance, resource-smart Windows 10/11 Download Manager
  </p>
  <p>
    <a href="https://github.com/longtygu/JustDownIt/releases/latest">
      <img src="https://img.shields.io/badge/Release-v0.1.0%20Stable-16A34A?style=for-the-badge" alt="Release v0.1.0 Stable" />
    </a>
    <img src="https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge" alt=".NET 8.0" />
    <img src="https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-0078D4?style=for-the-badge" alt="Windows 10/11" />
    <img src="https://img.shields.io/badge/Package-Installer%20%7C%20Portable-0D9488?style=for-the-badge" alt="Installer or Portable" />
  </p>
  <p>
    <a href="#-tiếng-việt">🇻🇳 Tiếng Việt</a> •
    <a href="#-english">🇬🇧 English</a> •
    <a href="https://github.com/longtygu/JustDownIt/releases/latest">⬇️ Download v0.1.0 Stable</a>
  </p>
</div>

---

<div align="center">
  <img width="1218" height="764" alt="image" src="https://github.com/user-attachments/assets/53ec2605-cc65-42e8-86b3-86d6a31ea19f" />

  <br />
  <sub><em>Giao diện chính JustDownIt — Tải song song nhiều tệp 5 GB, biểu đồ thông lượng trực tiếp, chi tiết tệp tải & cụm 5 chế độ phát sáng.</em></sub>
</div>

---

## 🇻🇳 Tiếng Việt

**JustDownIt** là trình quản lý tải xuống (Download Manager) dành cho **Windows 10 (19041+) và Windows 11**, xây dựng trên `.NET 8.0`, `WPF` (`WPF-UI`) và `SQLite WAL`, theo triết lý **Portable-First** (không rác Registry, chạy ngay khi giải nén) với tốc độ tải tối đa tới **100+ MB/s** nhưng vẫn giữ máy nhẹ nhàng và bền bỉ khi treo tải dài ngày.

### Tính năng nổi bật

- **Động cơ tải đa luồng thông minh (tới 48 kết nối đa IP):**
  - **Multi-IP Round-Robin DNS + HTTP/1.1 song song & HTTP/2–HTTP/3 tự động dự phòng:** Khai thác tối đa đường truyền băng thông lớn (Google Drive, CDN, S3, GitHub...) vượt **100+ MB/s**.
  - **ACK-Paced Slow-Start & Tự nhận diện trần kết nối theo máy chủ:** Khởi động êm từ `1 → 2 → 4 → 8 → 16 → 32 → 48` theo phản hồi thực tế. Tương thích mượt mà với cả các host siết kết nối nghiêm ngặt như **Fshare (`limit_conn = 1/2/8`)**, 1fichier, Rapidgator… — tự rút luồng dư êm đẹp, không gây `Failed` hay bão retry.
  - **Ưu tiên tốc độ từng tệp (Lead-File Priority Boost) & Co giãn luồng động:** Khi tải đồng thời nhiều tệp nặng (ví dụ 5 tệp × 5 GB), dồn công suất tối đa cho tệp về đích sớm nhất và **tự động tăng tốc ngay lập tức cho tệp kế tiếp** trong `< 400 ms` ngay khi tệp trước hoàn tất.
  - **Ghi đĩa Zero-Merge (`RandomAccess`) + NTFS Sparse + Double-Buffering:** Không cần bước ghép file sau khi tải xong, giảm tối đa giật lag và hao mòn SSD.
- **5 chế độ vận hành trực quan (phát sáng nhịp nhẹ ngay trên thanh trạng thái):**
  - **Eco (Tiết kiệm):** Bật Windows `EcoQoS`, tối đa 6 kết nối, gom ghi SSD `4 MB` — giảm tối đa ảnh hưởng lên máy.
  - **Balance (Cân bằng):** Tới 24 kết nối/tệp — tải tệp lớn nhanh mà vẫn làm việc, lướt web mượt mà.
  - **Turbo (Hiệu năng cao):** Bung hết công suất tới 48 kết nối đa IP để đạt tốc độ tối đa.
  - **Heavy 24/7 (Treo tải nặng):** Chuyên cho 100+ tệp chạy liên tục nhiều ngày — khóa 2 tệp/lượt, 16 luồng ổn định, chống Sleep (`ES_SYSTEM_REQUIRED`), gom ghi SSD `4 MB`, chờ rớt mạng 60 phút, tự thử lại & bảo trì SQLite tự động.
  - **Auto (Tự động thích ứng):** Tự hạ xuống **Eco** khi thu nhỏ chạy ngầm, dùng pin hoặc phát hiện game/ứng dụng nặng; chạy **Balance** khi lướt web & tải tệp nhỏ; tự tăng tốc **Turbo** khi máy rảnh trên nguồn AC.
- **Giao diện Fluent hiện đại & chi tiết trực quan:**
  - Bấm vào từng hàng trong danh sách để mở rộng khay **Phân đoạn động** với **2 kiểu hiển thị** (*Kiểu chi tiết* từng ô phân đoạn và *Kiểu rút gọn* 1 thanh ngang xanh lá liền mạch) kèm nút dẹt thu gọn khay.
  - Khu vực giám sát trực tiếp gồm **Biểu đồ thông lượng** độ tương phản cao và ô **Chi tiết tệp tải** (tên tệp, dung lượng, nguồn, vị trí lưu + mở nhanh thư mục, trạng thái, `%` và link tải có nút **Sao chép link**).
  - Tùy biến sâu **Chủ đề Tối/Sáng**, màu Accent, độ trong suốt, kính mờ (Mica/Acrylic/Blur), Mini-Widget thanh tác vụ, Vùng thả nổi (Drop Zone) và nút `?` giải thích chi tiết từng thiết đặt.
- **Đa giao thức & Hệ sinh thái mở rộng:**
  - Hỗ trợ **HTTP/HTTPS, FTP, SFTP**, tải video/nhạc qua **yt-dlp + FFmpeg** (có trình cập nhật tích hợp), tải **Torrent / Magnet** (`MonoTorrent`), hàng đợi hẹn giờ, phân loại tự động theo đuôi/Regex, giải nén tự động, quét Windows Defender, **Tiện ích trình duyệt MV3** (Chrome/Edge/Brave/Firefox) và **Web UI LAN** tùy chọn (tắt mặc định, bảo vệ bằng API Key).
- **Cập nhật tự động qua GitHub Releases:**
  - Tích hợp sẵn trong **Cài đặt → Cập nhật ứng dụng**: tự kiểm tra phiên bản mới, xác thực SHA-256, tải về, thay thế binary **giữ nguyên 100% cấu hình & dữ liệu người dùng** và tự khởi động lại ngay.

### Cài đặt & Sử dụng nhanh

Chọn 1 trong 2 bản tại [**GitHub Releases**](https://github.com/longtygu/JustDownIt/releases/latest) (cả 2 đều tích hợp sẵn runtime, không cần cài thêm `.NET`):

- **Bản cài đặt nhẹ (Khuyên dùng):** Tải `JustDownIt-0.1.0-win-x64-setup.exe` (~63 MB, nén LZMA2 Ultra bằng Inno Setup) → chạy cài đặt nhanh, tự tạo shortcut Desktop/Start Menu, không bắt buộc quyền Admin.
- **Bản Portable:** Tải `JustDownIt-0.1.0-win-x64-portable.zip` (~87 MB) → giải nén vào bất kỳ đâu → chạy **`JustDownIt.exe`**.
- **Tích hợp Tiện ích trình duyệt (1 chạm):** Mở **Cài đặt → Trình duyệt & Web UI → Tự dò & Cài đặt tự động** — app tự dò Chrome/Edge/Brave/Cốc Cốc/Vivaldi/Opera/Firefox, tự đăng ký NativeHost bằng ID cố định và tự đồng bộ bản cập nhật Extension theo app.

---

## 🇬🇧 English

**JustDownIt** is a high-performance, battery- and resource-conscious download manager for **Windows 10 (Build 19041+) and Windows 11**, engineered with `.NET 8.0`, `WPF` (`WPF-UI`), and crash-safe `SQLite WAL` persistence. Designed **Portable-First** (zero registry pollution, unzip and run), it pushes **100+ MB/s** on fast CDNs while adapting smoothly to strict file hosts and multi-day unattended queues.

### Key Highlights

- **Adaptive Multi-Segment Engine (Up to 48 Multi-IP Parallel Connections):**
  - **Multi-IP Round-Robin DNS + Parallel HTTP/1.1 (with HTTP/2 & HTTP/3 fallback):** Saturates high-bandwidth links (Google Drive, CDNs, S3, GitHub) beyond **100+ MB/s**.
  - **ACK-Paced Slow-Start & Per-Host Concurrency Learning:** Gently ramps `1 → 2 → 4 → 8 → 16 → 32 → 48` based on real HTTP 206 responses. Seamlessly adapts to strict `limit_conn` hosts (Fshare, 1fichier, Rapidgator, Nginx rate-limited servers) by locking the host's optimal cap and cleanly yielding excess workers back to `Pending` — zero retry storms, zero spurious failures.
  - **Lead-File Priority Boost & Elastic Worker Pool:** When downloading multiple large files concurrently (e.g., 5 × 5 GB archives), dedicates peak concurrency to finish the closest file first and **dynamically scales up the next file within `< 400 ms`** as soon as the lead finishes.
  - **Zero-Merge Disk I/O:** `System.IO.RandomAccess` + Windows NTFS Sparse pre-allocation + ping-pong double-buffered async writes eliminate post-download merge pauses and minimize SSD write amplification.
- **5 Glowing Operating Modes (Live Status Bar Switcher):**
  - **Eco:** Windows `EcoQoS` efficiency priority, up to 6 sockets, `4 MB` coalesced SSD writes for minimal system impact.
  - **Balance:** Up to 24 sockets/file — fast large-file transfers while keeping browsing and daily work responsive.
  - **Turbo:** Full performance up to 48 parallel multi-IP sockets for maximum throughput.
  - **Heavy 24/7:** Engineered for 100+ files over 5+ days — strict 2-file concurrency, steady 16 sockets, Win32 anti-Sleep (`ES_SYSTEM_REQUIRED`), 60-minute outage wait, deferred auto-retry, and automatic SQLite log pruning & WAL checkpointing.
  - **Auto:** Real-time workload adaptation — drops to **Eco** when minimized/backgrounded, on battery, or when fullscreen games/heavy apps run; uses **Balance** for casual browsing/small files; scales up to **Turbo** on idle AC large downloads.
- **Modern Fluent UI & Live Telemetry:**
  - Click any download row to expand **Dynamic Segments** with a one-click switcher between **Detailed Segment Cards** and a **Compact Unified Green Segmented Bar**, plus a slim flat pull-handle to tuck the tray away.
  - Collapsible bottom inspector with a high-contrast **Live Throughput Graph** and a **Download File Details** card (filename, size, source host/protocol, save path with open-folder shortcut, status, `%`, and one-click **Copy Link**).
  - Live-preview **Dark/Light/System** themes, custom accent colors, Mica/Acrylic/Blur materials, Taskbar Mini-Widget, Floating Drop Zone, bilingual **EN/VI** switching, and interactive `?` help popups for settings.
- **Multi-Protocol & Automation Ecosystem:**
  - Supports **HTTP/HTTPS, FTP (`FluentFTP`), SFTP (`SSH.NET`)**, **Media capture** (`yt-dlp` + `FFmpeg` with built-in updater), **Torrent / Magnet** (`MonoTorrent`), scheduled queues, auto-categorization, auto-extract, optional Windows Defender scan, **MV3 Browser Extension**, and opt-in API-key-protected **LAN Web UI**.
- **Built-In GitHub Auto-Updater:**
  - Located in **Settings → Updates**: checks GitHub Releases, verifies SHA-256, downloads & swaps binaries atomically while **preserving all portable user data** (`config.json`, `justdownit.db`, `logs/`, `portable/`, `tools/`), and relaunches immediately.

### Quick Start

Choose either package from [**GitHub Releases**](https://github.com/longtygu/JustDownIt/releases/latest) (both are self-contained — no external `.NET` runtime required):

- **Lightweight Installer (Recommended):** Download `JustDownIt-0.1.0-win-x64-setup.exe` (~63 MB, LZMA2 Ultra via Inno Setup) for one-click install with Desktop/Start Menu shortcuts and per-user install support.
- **Portable ZIP:** Download `JustDownIt-0.1.0-win-x64-portable.zip` (~87 MB), extract anywhere, and launch **`JustDownIt.exe`**.
- **One-Click Browser Extension:** Open **Settings → Browser & Web UI → Auto-Detect & Install** to automatically detect installed browsers, register NativeHost with a deterministic Extension ID, and keep extension files synced across updates.

### Portable Directory Layout

```text
JustDownIt/
├── JustDownIt.exe
├── JustDownIt.NativeHost.exe
├── config.json              # Portable user settings (preserved across updates)
├── justdownit.db            # Crash-safe SQLite WAL database
├── logs/                    # Daily rolling Serilog logs
├── bin/                     # Optional yt-dlp.exe & ffmpeg.exe
└── extension/               # Unpacked MV3 browser extension (Chrome/Edge/Brave/Firefox)
```

### Build & Package from Source

```powershell
# Build & run all automated tests (Debug / Release)
dotnet build JustDownIt.sln -c Release
dotnet test JustDownIt.sln -c Release --no-build

# Package self-contained win-x64 portable ZIP + SHA256SUMS.txt
.\tools\Build-Release.ps1 -Version 0.0.1
```

---

<div align="center">
  <sub>Made with ❤️ by <a href="https://github.com/longtygu">Longtygu</a></sub>
</div>
