# CourseGuard

CourseGuard là ứng dụng Windows quản lý khóa học, bài tập, bài thi và lớp học trực tuyến. Ứng dụng WinForms gọi API ASP.NET Core. Server xử lý đăng nhập, phân quyền và truy cập PostgreSQL trên Supabase.

## Chức năng

| Vai trò | Thao tác chính |
| --- | --- |
| Quản trị viên | Quản lý tài khoản, phê duyệt khóa học, tra cứu sinh viên theo khóa, xem báo cáo và điều chỉnh điểm bài thi. |
| Giảng viên | Quản lý nội dung và ghi danh, tạo đề từ ngân hàng câu hỏi, sinh câu hỏi bằng AI theo số câu từng mức độ, mở lớp trực tuyến, điểm danh, xem kết quả và giám sát màn hình sinh viên khi thi. |
| Sinh viên | Ghi danh, xem tài liệu, nộp bài, làm bài thi và tham gia lớp trực tuyến. |

Trong khóa học, thành viên có thể trao đổi qua chat, gửi tệp và tham gia bình chọn.

Lớp trực tuyến dùng WebView2 và WebRTC cho mic, camera và chia sẻ màn hình. Mỗi lớp nhận tối đa 5 sinh viên cùng giảng viên; mọi người thấy và nghe nhau, có thể ghim một khung hình. Thanh điều khiển ở cuối khung lớp học có mic, camera, giơ tay, chat và rời lớp; giảng viên có thêm nút chia sẻ màn hình. Nếu âm thanh lớp không tự phát, bấm **Phát âm thanh lớp học**.

## Cài app để sử dụng hoặc kiểm thử

1. Nhận `CourseGuard-Windows-x64.zip` từ nhóm hoặc tải từ [GitHub Releases](https://github.com/Dotuantai24521545/CourseGuard-project-NT106/releases) khi đã có bản phát hành.
2. Giải nén toàn bộ rồi mở `CourseGuard.exe`. Máy cần Windows x64 và WebView2 Runtime. ZIP đã đóng gói .NET cho app. Mỗi phiên Windows chỉ chạy một cửa sổ app; mở lại sẽ đưa cửa sổ đang chạy lên trước.
3. Đăng nhập bằng tài khoản được cấp. OTP gửi đến email của tài khoản. Mục **Ghi nhớ tên đăng nhập** điền lại tên ở lần mở sau.
4. Nếu ZIP đã cấu hình URL HTTPS của server thử nghiệm, bạn có thể dùng từ mạng khác mà không cần chạy server riêng. Gói client dùng `COURSEGUARD_API_URL` trong file `.env` cạnh ứng dụng.

Gói có bộ cập nhật kiểm tra GitHub Releases khi mở app và hỏi trước khi tải phiên bản mới. Sau khi tải thành công, app giữ địa chỉ API hiện có và mở bản mới. Chi tiết đóng gói và phát hành ở [hướng dẫn kỹ thuật](docs/README.md#cập-nhật-app-windows-qua-github-releases).

## Kiến trúc

```mermaid
flowchart LR
    A["App Windows · WinForms"] <-->|"HTTPS API"| B["ASP.NET Core Server"]
    A <-->|"WebSocket: signaling, giám sát, relay dự phòng"| B
    B <-->|"Npgsql / TLS"| C[("Supabase PostgreSQL")]
    B --> D["SMTP gửi OTP"]
    B --> E["OpenRouter AI"]
    A <-->|"WebRTC: mic, cam, chia sẻ màn hình"| F["App của người tham gia khác"]
    F <-->|"API / WebSocket"| B
```

Server kiểm tra quyền trước khi đọc hoặc ghi dữ liệu. Tệp chat, bài nộp và bằng chứng giám sát được lưu thông qua server. Chat và trạng thái lớp cập nhật định kỳ qua API. WebSocket chuyển tín hiệu lớp học và ảnh chụp màn hình của sinh viên khi thi. Xem [sơ đồ và chi tiết kiến trúc](docs/architecture.md).

Media WebRTC đi thẳng giữa các thiết bị, hoặc qua TURN khi kết nối trực tiếp bị chặn. Server chỉ cấp TURN khi đã cấu hình `WEBRTC_TURN_URLS` cùng `WEBRTC_TURN_SECRET` (coturn) hoặc cặp `WEBRTC_TURN_USERNAME` và `WEBRTC_TURN_CREDENTIAL` (dịch vụ TURN bên ngoài). Nếu WebRTC báo lỗi hoặc vẫn chưa kết nối được sau 6 giây (thường do chưa có TURN), app chuyển sang relay qua WebSocket của server: hình gửi thành ảnh JPEG, tiếng thành PCM 16-bit. Relay giúp người dùng sau CGNAT (một số Wi-Fi gia đình, mạng 4G) vẫn thấy và nghe nhau, nhưng chất lượng thấp hơn và tốn băng thông server. Khi WebRTC kết nối lại được, app tự tắt relay.

## Chạy local để phát triển

Cần Windows, Git, .NET SDK 10, WebView2 Runtime và PostgreSQL dev đã có schema. Chạy các lệnh PowerShell từ thư mục gốc của repo.

```powershell
git clone https://github.com/Dotuantai24521545/CourseGuard-project-NT106.git
cd CourseGuard-project-NT106
Copy-Item CourseGuard/CourseGuard.Server/.env.example CourseGuard/CourseGuard.Server/.env
```

Điền kết nối database và SMTP trong [file cấu hình mẫu của server](CourseGuard/CourseGuard.Server/.env.example). Nếu nhóm đã cấp file cấu hình dev, đặt file đó tại `CourseGuard/CourseGuard.Server/.env`. Cấu hình AI và TURN nằm ở server và có thể bổ sung theo nhu cầu kiểm thử. AI cần `OPENROUTER_API_KEY`; `OPENROUTER_QUESTION_MODEL` là tùy chọn. Nếu model đầu tiên báo lỗi 429 hoặc 502, server tự thử model miễn phí tiếp theo trong danh sách.

```powershell
powershell.exe -ExecutionPolicy Bypass -File scripts/Start-CourseGuard.ps1
```

Script build khi chưa có bản chạy, khởi động API ở `http://127.0.0.1:5080` và mở app. Bản chạy và log nằm trong `.local`. Nếu API chưa khởi động, kiểm tra `.local/server-error.log`. Mở `http://127.0.0.1:5080/health` để kiểm tra server có phản hồi.

Mỗi phiên Windows chỉ chạy một cửa sổ app, nên chạy lại script chỉ đưa cửa sổ đang mở lên trước. Để thử hai tài khoản cùng lúc, mở app thứ hai trên máy khác, máy ảo hoặc một phiên đăng nhập Windows khác, trỏ tới cùng server.

Sau khi pull hoặc sửa code, đóng app rồi build lại.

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
node tests/webrtc/classroom.test.js
```

Các bài kiểm thử WebRTC dùng Node.js. Để kiểm tra môi trường triển khai, dùng hai máy ở hai mạng khác nhau, đăng nhập vào cùng lớp và thử mic/cam hai chiều. Thử thêm:

- lớp có từ ba người trở lên, để xác nhận mọi người thấy và nghe nhau;
- một máy dùng 4G khi server chưa có TURN, để xác nhận lớp chuyển sang relay;
- tắt cam rồi mở cam ở app khác;
- bỏ phiếu qua hai bình chọn liên tiếp;
- đóng cửa sổ giám sát khi đang xem màn hình sinh viên.

Tạo nhánh từ `main` mới nhất và gửi PR về `main`. Ghi cách tái hiện và kết quả kiểm thử trong PR. Giữ `.env`, log, gói build và thông tin đăng nhập ngoài Git. Khi dùng database dev chung, dùng lớp hoặc tài khoản dành riêng cho kiểm thử và tránh chạy script reset schema.

## Triển khai và phát hành

- **Backend:** Triển khai ASP.NET Core trên Windows, cấp HTTPS/WSS cho client và giữ cấu hình database, SMTP, AI, TURN ở VPS. Kiểm tra `/health` qua URL công khai sau khi cập nhật. Khi cần giữ phiên qua các lần khởi động, lưu khóa ASP.NET Data Protection ở vị trí bền vững.
- **App Windows:** Chạy `Publish-CourseGuardWindows.ps1` với phiên bản mới và URL API HTTPS, rồi tải ZIP lên GitHub Release ổn định, dùng tag khớp số phiên bản. Nếu sửa hợp đồng API, cập nhật backend trước bản app cần thay đổi đó.

Xem thêm [cấu hình và phát hành](docs/README.md), [WebRTC, chat và tệp](docs/REALTIME_STORAGE.md), [kết quả chuyển đổi sang API](docs/SERVER_MIGRATION.md) và [phân công của nhóm](docs/TEAM_HANDOFF.md).
