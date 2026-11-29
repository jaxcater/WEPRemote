# WEP — Antigravity, Codex & Live Cursor Remote (Windows + iPhone)

## Chuyển tài khoản Antigravity và gửi ảnh từ iPhone

- Giữ **Antigravity Tools / Manager** đang chạy trên PC. WEP Host tự đọc cổng và khóa API từ `%USERPROFILE%\.antigravity_tools\gui_config.json`, kết nối qua `127.0.0.1`. Khóa và token đăng nhập không được gửi về điện thoại.
- Trên iPhone vào **Settings → Antigravity Manager trên PC → Tài khoản & chuyển tài khoản** để xem email, tài khoản hiện tại, quota và chuyển tài khoản. WEP dùng API `/api/accounts/switch` với `targetIde: "agy"` dành cho CLI; thao tác bị chặn khi Host còn tác vụ đang chạy. Nếu Manager đang tắt API, bật lại trên PC rồi tải lại danh sách.
- Trong khung chat, bấm biểu tượng **ảnh**, chọn tối đa **4 ảnh**, nhập yêu cầu rồi gửi. Có thể xem trước và bỏ từng ảnh. Ảnh được giảm kích thước tối đa 2048 px và tải vào `.wep-attachments` trong workspace trên PC (mỗi ảnh tối đa 6 MB). Cần kết nối PC để tải ảnh; nếu gửi lỗi, nội dung và ảnh vẫn được giữ để thử lại.
- Codex nhận ảnh qua `--image`. Antigravity CLI nhận đường dẫn ảnh trong prompt cùng yêu cầu mở ảnh bằng công cụ xem file/ảnh; model và công cụ đang dùng phải hỗ trợ đọc ảnh. Ảnh đã tải được giữ trên PC để các lượt tiếp theo còn tham chiếu được; có thể dọn `.wep-attachments` sau khi kết thúc hội thoại.
- IPA lưu riêng phiên bản/build phát hành để không phụ thuộc số build do ứng dụng ký lại chỉnh sửa. Kiểm tra cập nhật đối chiếu version, build và commit; thông báo từ Host chỉ kích hoạt kiểm tra manifest iOS. Workflow kiểm tra metadata bên trong IPA, phát hành URL riêng cho từng phiên bản và tuần tự hóa các lần phát hành để tránh lệch IPA/manifest ở `latest`.

Kiểm tra Host và hợp đồng API Manager:

```powershell
dotnet build windows/WEP.Host/WEP.Host.csproj -c Release
dotnet run --project windows/WEP.Host.Tests/WEP.Host.Tests.csproj
# Tùy chọn: chỉ đọc danh sách từ Manager đang cài, không chuyển tài khoản
dotnet run --project windows/WEP.Host.Tests/WEP.Host.Tests.csproj -- --live-readonly
```

Các kiểm thử iOS chạy bằng Xcode trên macOS trong workflow build IPA.

**WEP** là hệ thống điều khiển **Google Antigravity (`agy`)**, **OpenAI Codex (`codex`)** và **phiên làm việc Cursor đang mở** trên máy tính Windows ở nhà thông qua ứng dụng **WEP trên iPhone**.

> Mở máy tính Windows (và Cursor) ở nhà -> bật **WEP Studio Host** -> cầm iPhone đi bất cứ đâu (Wi-Fi / 4G / 5G) vẫn có thể đồng bộ trực tiếp thư mục Cursor đang mở, chọn riêng **Engine (`Antigravity` / `Codex`)**, **Model**, và **Mức độ nỗ lực (`Low / Medium / High / XHigh / Max / Ultra`)**, quản lý **Extensions & Plugins**, mở thư mục, sửa code trực tiếp và chạy terminal PowerShell.

---

## Tải Nhanh (Pre-built Releases)

- **Bộ cài Windows (`WEPHOST_SETUP.exe`)**:
  - Tải trực tiếp trong repo: [`releases/WEPHOST_SETUP.exe`](releases/WEPHOST_SETUP.exe) *(Cài thẳng lên máy Windows, có giao diện cấu hình, tùy chọn khởi động cùng Windows & hỗ trợ tự cập nhật từ GitHub — cần [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/9.0))*
  - Hoặc tải từ **Releases**: [GitHub Releases (`latest`)](https://github.com/jaxcater/WEPRemote/releases/tag/latest)
- **iOS App (`WEP.ipa`)**:
  - Tải từ [GitHub Releases (`latest`)](https://github.com/jaxcater/WEPRemote/releases/download/latest/WEP.ipa)

---

## Phần 1 — Cài Đặt & Thiết Lập Trên Windows (`WEPHOST_SETUP.exe`)

### Yêu cầu máy Windows ở nhà
1. **Windows 10 / 11 (64-bit)**.
2. **[.NET 9 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/9.0)**.
3. **Google Antigravity CLI (`agy.exe`)** đã cài và đăng nhập sẵn tại `%USERPROFILE%\.gemini\bin\agy.exe` (chạy thử `agy models` trong PowerShell để kiểm tra).
4. **Git** *(khuyến nghị cài sẵn để xem `Files Changed` & `Git Diff` trên iPhone)*.

### Các bước cài đặt WEP Host ở nhà
1. Tải và mở **`WEPHOST_SETUP.exe`** ([`releases/WEPHOST_SETUP.exe`](releases/WEPHOST_SETUP.exe)):
   - Nếu Windows SmartScreen hiện cảnh báo *"Windows protected your PC"*, bấm **More info -> Run anyway**.
   - Trong giao diện cài đặt:
     - Chọn thư mục cài đặt (mặc định `%LOCALAPPDATA%\Programs\WEPHost`).
     - Tích chọn **Khởi động cùng Windows**, **Desktop Shortcut**, **Mở Windows Firewall**, **Khóa cứng 1-1 với iPhone**, **Chống Sleep 24/7**, và cấu hình tên PC / Port / Tunnel.
     - Nhấn **Cài Đặt & Khởi Chạy Ngay**.
2. **Khóa Cứng 1:1 Với iPhone**:
   - Lần đầu tiên, WEP Host sẽ tự động tải `cloudflared.exe` về `%LOCALAPPDATA%\WEP\bin\cloudflared.exe` và mở **Cloudflare Tunnel 24/7** có cơ chế tự kiểm tra & tự phục hồi.
   - Mở app **WEP** trên iPhone -> Quét **mã QR** trên WEP Host để **khóa cứng 1-1** giữa PC này và iPhone của bạn (mọi thiết bị lạ khác đều bị từ chối).
   - Khi đi xa (4G/5G) hoặc ở nhà (LAN/Wi-Fi) hoặc để lâu: PC tự giữ thức (`PowerCreateRequest`), `TunnelService` tự phục hồi, và `RendezvousService` (mã hóa AES-256-GCM) giúp iPhone luôn tự tìm lại được PC nếu Quick Tunnel đổi URL.
3. **Tự động cập nhật khi có push mới lên GitHub**:
   - Khi có bản release mới từ GitHub Actions, cả **WEP Studio Host trên PC** (System Tray + Banner trên app) và **app WEP trên iPhone** (Thông báo iOS + Banner) đều tự hiện thông báo cập nhật 1 chạm.

### Mẹo: Dùng Domain cố định với Cloudflare Named Tunnel (tùy chọn)
Quick Tunnel (`trycloudflare.com`) rất tiện để dùng ngay nhưng mỗi lần tắt/bật lại PC sẽ đổi URL mới (cần quét lại QR hoặc dán URL mới). Nếu muốn **URL cố định mãi mãi**:
1. Tạo tài khoản Cloudflare miễn phí -> vào **Zero Trust -> Networks -> Tunnels -> Create a tunnel** (`Cloudflared`).
2. Copy **Tunnel Token** và gắn Public Hostname trỏ về `http://127.0.0.1:8420` (ví dụ `https://wep.tenmiencuaban.com`).
3. Trong `WEP.Host` -> tab **Gateway & Tunnel**:
   - Chọn **Cloudflare Tunnel Mode** = `Named Tunnel`.
   - Dán **Cloudflare Named Tunnel Token** và **Custom Public Domain**.
   - Bấm **Save & Apply Settings** -> **Stop Tunnel** -> **Start Tunnel**.

---

## Phần 2 — Cài Đặt App `WEP.ipa` Lên iPhone

File `WEP.ipa` được GitHub Actions biên dịch dạng **Unsigned / Ad-hoc** để bạn cài miễn phí không cần tài khoản Apple Developer $99/năm:

### Cách 1: Cài bằng Sideloadly (từ Windows, dễ nhất)
1. Tải **Sideloadly** trên Windows tại https://sideloadly.io và cài **iTunes** (bản non-Microsoft Store) + **iCloud** nếu chưa có.
2. Cắm iPhone vào PC qua cáp USB -> chọn **Trust This Computer** trên iPhone.
3. Kéo file `WEP.ipa` vào Sideloadly -> nhập Apple ID của bạn -> bấm **Start**.
4. Trên iPhone vào **Settings -> General -> VPN & Device Management** -> chọn Apple ID của bạn -> **Trust**.
5. Nếu iOS yêu cầu bật chế độ nhà phát triển: **Settings -> Privacy & Security -> Developer Mode -> ON** (khởi động lại iPhone).

### Cách 2: AltStore / SideStore / TrollStore
- **SideStore / AltStore**: Chọn `+` trong app trên iPhone và trỏ tới file `WEP.ipa` (hỗ trợ tự refresh chứng chỉ 7 ngày qua Wi-Fi).
- **TrollStore** *(nếu iOS hỗ trợ)*: Mở `WEP.ipa` bằng TrollStore để cài vĩnh viễn không hết hạn 7 ngày.

---

## Phần 3 — Ghép Nối & Sử Dụng Hàng Ngày Trên iPhone

1. Mở app **WEP** trên iPhone.
2. Chọn **Scan QR Code on WEP Host** -> đưa camera quét mã QR đang hiển thị trên cửa sổ `WEP Host` ở Windows.
   - *Mẹo*: App sẽ tự động kiểm tra **LAN URL** trước (nếu ở nhà cùng Wi-Fi cho tốc độ cực nhanh), và tự chuyển sang **Cloudflare Tunnel** khi bạn ra ngoài dùng 4G/5G.
3. **Các màn hình chính trên WEP iOS** (giao diện Antigravity):
   - **Agent (Chat Canvas)**:
     - Nhắn yêu cầu cho Antigravity như trên desktop.
     - Xem **Thought Process**, thẻ **Tool Execution** (`run_command`, `view_file`, `replace_file_content`,...), Markdown & code.
     - Bấm `@` để đính kèm file từ project Windows, `/` để chọn slash commands (`/plan`, `/fix`, `/review`, `/test`, `/explain`), đổi Model (`Gemini 4 Hydrogen`, `Gemini 4 Argon`, `Claude Opus/Sonnet 5.5`,...) và Mode (`Auto`, `Accept Edits`, `Plan`).
   - **Folders (Duyệt thư mục Windows)**:
     - Xem ổ đĩa `C:\`, `D:\`, tạo mới file/folder.
     - Bấm **Open This Folder in Antigravity** để chuyển workspace đang điều khiển.
   - **Code (Sửa code trực tiếp)**:
     - Chạm vào bất kỳ file mã nguồn nào để mở trình soạn thảo monospace có thanh ký tự lập trình (`{ } ( ) [ ] = ; / _`), chỉnh sửa và bấm **Save** để ghi trực tiếp xuống máy Windows.
   - **Terminal**:
     - Chạy lệnh PowerShell trực tiếp trong thư mục workspace trên PC (`git status`, `dotnet build`, `npm run dev`,...).
   - **Auxiliary Pane** *(icon bảng bên phải góc trên)*:
     - Xem **Files Changed** (`git status` + `git diff` tô màu xanh/đỏ) và **Tool Timeline**.

---

## Phần 4 — Tự Build Từ Mã Nguồn (Dành cho Developer)

### Build Windows Host
```powershell
# Chạy / build bản thường
dotnet build windows/WEP.Host/WEP.Host.csproj -c Release

# Đóng gói thành 1 file WEP.Host.exe duy nhất (cần .NET 9 Desktop Runtime)
dotnet publish windows/WEP.Host/WEP.Host.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/single
```

### Build iOS `.ipa`
Workflow [.github/workflows/build-ipa.yml](.github/workflows/build-ipa.yml) tự chạy trên `macos-latest` mỗi khi push lên `main`:
1. Cài `xcodegen` và tạo `WEP.xcodeproj` từ `ios/WEP/project.yml`.
2. Compile `WEP.app` (`Release`, `iphoneos`, unsigned).
3. Đóng gói `Payload/WEP.app` thành `WEP.ipa` và publish lên **Artifacts** + **Releases (`latest`)**.

---

## Bảo mật khi mở máy ở nhà
- Mọi API và WebSocket (trừ `/api/health`) đều yêu cầu `Authorization: Bearer <token>` (so sánh constant-time).
- Nếu nghi ngờ lộ token hoặc mất điện thoại: bấm nút **Rotate** bên cạnh Access Token trong `WEP Host` để vô hiệu hóa toàn bộ phiên cũ ngay lập tức.
- Có thể giới hạn các thư mục được phép truy cập từ xa trong tab **Workspaces & Access** (`AllowedRoots`).
