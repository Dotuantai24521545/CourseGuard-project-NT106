# CourseGuard

CourseGuard là ứng dụng Windows quản lý khóa học, bài tập, bài thi và lớp học trực tuyến. Ứng dụng WinForms gọi API ASP.NET Core. Server xử lý đăng nhập, phân quyền và truy cập PostgreSQL trên Supabase.

## Chức năng

| Vai trò | Thao tác chính |
| --- | --- |
| Quản trị viên | Quản lý tài khoản, phê duyệt khóa học, tra cứu sinh viên theo khóa và xem báo cáo. |
| Giảng viên | Quản lý nội dung và ghi danh, tạo đề từ ngân hàng câu hỏi, mở lớp trực tuyến, điểm danh, xem kết quả và giám sát bài thi. |
| Sinh viên | Ghi danh, xem tài liệu, nộp bài, làm bài thi và tham gia lớp trực tuyến. |

Trong khóa học, thành viên có thể trao đổi qua chat, gửi tệp và tham gia bình chọn. Lớp trực tuyến dùng WebView2 và WebRTC cho mic, camera và chia sẻ màn hình.

## Cài app để sử dụng hoặc kiểm thử

1. Nhận `CourseGuard-Windows-x64.zip` từ nhóm hoặc tải từ [GitHub Releases](https://github.com/Dotuantai24521545/CourseGuard-project-NT106/releases) khi đã có bản phát hành.
2. Giải nén toàn bộ rồi mở `CourseGuard.exe`. Máy cần Windows x64 và WebView2 Runtime. ZIP đã đóng gói .NET cho app.
3. Đăng nhập bằng tài khoản được cấp. OTP gửi đến email của tài khoản. Mục **Ghi nhớ tên đăng nhập** điền lại tên ở lần mở sau.
4. Nếu ZIP đã cấu hình URL HTTPS của server thử nghiệm, bạn có thể dùng từ mạng khác mà không cần chạy server riêng. Gói client dùng `COURSEGUARD_API_URL` trong file `.env` cạnh ứng dụng.

Gói có bộ cập nhật kiểm tra GitHub Releases khi mở app và hỏi trước khi tải phiên bản mới. Sau khi tải thành công, app giữ địa chỉ API hiện có và mở bản mới. Chi tiết đóng gói và phát hành ở [hướng dẫn kỹ thuật](docs/README.md#cập-nhật-app-windows-qua-github-releases).

## Kiến trúc

```mermaid
flowchart LR
    A["App Windows · WinForms"] <-->|"HTTPS API"| B["ASP.NET Core Server"]
    A <-->|"WebSocket: signaling và giám sát"| B
    B <-->|"Npgsql / TLS"| C[("Supabase PostgreSQL")]
    B --> D["SMTP gửi OTP"]
    B --> E["OpenRouter AI"]
    A <-->|"WebRTC: mic, cam, chia sẻ màn hình"| F["App của người tham gia khác"]
    F <-->|"API / WebSocket"| B
```

Server kiểm tra quyền trước khi đọc hoặc ghi dữ liệu. Tệp chat, bài nộp và bằng chứng giám sát được lưu thông qua server. Chat và trạng thái lớp cập nhật định kỳ qua API. WebSocket chuyển tín hiệu lớp học và khung hình giám sát. Media WebRTC đi giữa các thiết bị, có thể qua TURN khi kết nối trực tiếp bị chặn. Xem [sơ đồ và chi tiết kiến trúc](docs/architecture.md).

## Chạy local để phát triển

Cần Windows, Git, .NET SDK 10, WebView2 Runtime và PostgreSQL dev đã có schema. Chạy các lệnh PowerShell từ thư mục gốc của repo.

```powershell
git clone https://github.com/Dotuantai24521545/CourseGuard-project-NT106.git
cd CourseGuard-project-NT106
Copy-Item CourseGuard/CourseGuard.Server/.env.example CourseGuard/CourseGuard.Server/.env
```

Điền kết nối database và SMTP trong [file cấu hình mẫu của server](CourseGuard/CourseGuard.Server/.env.example). Nếu nhóm đã cấp file cấu hình dev, đặt file đó tại `CourseGuard/CourseGuard.Server/.env`. Cấu hình AI và TURN nằm ở server và có thể bổ sung theo nhu cầu kiểm thử.

```powershell
powershell.exe -ExecutionPolicy Bypass -File scripts/Start-CourseGuard.ps1
```

Script build khi chưa có bản chạy, khởi động API ở `http://127.0.0.1:5080` và mở app. Chạy lại lệnh để mở thêm cửa sổ app dùng chung server local. Hai bản chạy và log nằm trong `.local`. Nếu API chưa khởi động, kiểm tra `.local/server-error.log`. Mở `http://127.0.0.1:5080/health` để kiểm tra server có phản hồi.

Sau khi pull hoặc sửa code, đóng các cửa sổ app rồi build lại.

```powershell
powershell.exe -ExecutionPolicy Bypass -File scripts/Stop-CourseGuardServer.ps1
powershell.exe -ExecutionPolicy Bypass -File scripts/Start-CourseGuard.ps1 -BuildOnly
powershell.exe -ExecutionPolicy Bypass -File scripts/Start-CourseGuard.ps1
```

Dùng `-ServerOnly` nếu chỉ chạy API local. Dùng `-ClientOnly -ApiUrl https://api.example.com` nếu cần mở client từ mã nguồn và kết nối tới server đã triển khai.

## Kiểm thử và đóng góp

```powershell
dotnet build CourseGuard/CourseGuard/CourseGuard.sln
dotnet run --project tests/CourseGuard.FeatureTests -- --offline
dotnet run --project tests/CourseGuard.ExamTests
dotnet run --project tests/CourseGuard.ApiClientTests
dotnet run --project tests/CourseGuard.ServerSecurityTests
node --test tests/webrtc/classroom.test.js
```

Các bài kiểm thử WebRTC dùng Node.js. Để kiểm tra môi trường triển khai, dùng hai máy ở hai mạng khác nhau, đăng nhập vào cùng lớp và thử mic/cam hai chiều, tắt cam rồi mở cam ở app khác, bỏ phiếu qua hai bình chọn liên tiếp và đóng cửa sổ giám sát khi đang xem camera.

Tạo nhánh từ `main` mới nhất và gửi PR về `main`. Ghi cách tái hiện và kết quả kiểm thử trong PR. Giữ `.env`, log, gói build và thông tin đăng nhập ngoài Git. Khi dùng database dev chung, dùng lớp hoặc tài khoản dành riêng cho kiểm thử và tránh chạy script reset schema.

## Triển khai và phát hành

- **Backend:** Triển khai ASP.NET Core trên Windows, cấp HTTPS/WSS cho client và giữ cấu hình database, SMTP, AI, TURN ở VPS. Kiểm tra `/health` qua URL công khai sau khi cập nhật. Khi cần giữ phiên qua các lần khởi động, lưu khóa ASP.NET Data Protection ở vị trí bền vững.
- **App Windows:** Chạy `Publish-CourseGuardWindows.ps1` với phiên bản mới và URL API HTTPS, rồi tải ZIP lên GitHub Release ổn định, dùng tag khớp số phiên bản. Nếu sửa hợp đồng API, cập nhật backend trước bản app cần thay đổi đó.

Xem thêm [cấu hình và phát hành](docs/README.md), [WebRTC, chat và tệp](docs/REALTIME_STORAGE.md), [kết quả chuyển đổi sang API](docs/SERVER_MIGRATION.md) và [phân công của nhóm](docs/TEAM_HANDOFF.md).
