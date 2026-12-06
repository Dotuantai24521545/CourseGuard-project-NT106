# Chat, tệp và lớp học trực tuyến — runbook thành viên 4

Phạm vi: chat khóa học, tệp/ảnh trong chat, signaling lớp học WebRTC và cấu hình triển khai. Giám sát thi (camera, ảnh vi phạm) thuộc thành viên 3; tài liệu/bài nộp thuộc thành viên 2. Tài liệu này mô tả bản API hiện tại (WinForms → CourseGuard.Server → PostgreSQL), không phải kiến trúc Supabase Storage/Realtime trước đây.

## Quyết định cấu hình

| Hạng mục | Bản hiện tại | Ghi chú |
|---|---|---|
| Chat | Client gọi `GET /api/courses/{id}/messages?after=` mỗi 2 giây | Không có push realtime; không dùng Supabase Realtime. |
| Tệp/ảnh chat | Lưu trong cột `messages.file_content` (bytea) qua server | Không cần bucket Supabase Storage, không có URL công khai. Mọi lượt tải đều qua API có kiểm tra quyền khóa học. |
| Signaling lớp học | WebSocket `/classroom-relay?ticket=` trên chính CourseGuard.Server | Vé một lần, hạn 30 giây, do WinForms xin bằng phiên đăng nhập. |
| Media (camera/mic/màn hình) | WebRTC P2P giữa các client | Server không chuyển media. Khác mạng cần STUN, NAT chặt cần TURN. |
| STUN/TURN | Server đọc `WEBRTC_*` trong `.env`, client lấy qua `GET /api/classroom/{id}/ice-servers` (kiểm tra quyền phiên lớp, `Cache-Control: no-store`) | Không cần sửa cấu hình từng máy client khi thêm TURN. TURN chỉ cấp credential có hạn từ `WEBRTC_TURN_SECRET`. |
| `CourseGuardRelayApi` | Không dùng trong chế độ API | Giữ để đối chiếu chế độ cũ (`RELAY_WS_URL`). Không cần host, không phát sinh phí. |

Không có thay đổi schema hoặc migration mới trong phần này. Không dùng Supabase Auth; danh tính lấy từ bảng `users` qua cookie phiên của server.

## Interface upload/download (cho thành viên 2/3)

Mọi request ghi phải có header `X-CourseGuard-Client: desktop` (WinForms đã tự gắn qua `ServerApiClient`). Lỗi kiểm tra dữ liệu trả `400` với JSON `{"error":"<thông báo tiếng Việt>"}`; `ServerApiClient` hiển thị nguyên thông báo này thay vì `HTTP 400`.

| Endpoint | Quyền | Giới hạn |
|---|---|---|
| `POST /api/courses/{course}/files` body `{fileName, caption, bytes}` | Giáo viên khóa học hoặc học viên đã duyệt | ≤ 5 MB; chỉ PDF, DOC/DOCX, XLS/XLSX, PPT/PPTX, PNG, JPG/JPEG, TXT, ZIP, RAR. MIME do server suy ra từ đuôi tệp (bỏ qua `mimeType` client gửi). Từ chối tệp PE (`.exe` bị đổi đuôi), ảnh có nội dung không khớp đuôi, tên chứa đường dẫn được cắt về tên tệp. |
| `POST /api/courses/{course}/images` body `{caption, items:[{fileName, mimeType, bytes}]}` | Như trên | 1–5 ảnh PNG/JPEG, tổng ≤ 5 MB, kiểm tra chữ ký tệp. |
| `GET /api/courses/{course}/files/{message}` | Như trên | Trả `null` nếu tin không tồn tại/đã xóa (client coi là không có nội dung). |
| `POST /api/storage/evidence`, `GET /api/monitor/evidence/{id}` | Thành viên 3 sở hữu | Không đổi trong phần này. |
| Tài liệu/bài nộp (`/api/teacher/*Material*`, `/api/student/submissions`, `/documents`) | Thành viên 2 sở hữu | Không đổi trong phần này. Có thể tái dùng `ChatUploadPolicy` làm mẫu kiểm tra loại/kích thước. |

Kestrel giới hạn body 8 MB, đủ cho tệp 5 MB mã hóa base64 trong JSON. Xóa tin nhắn chưa có API; tệp bị gắn với tin nhắn và không có URL công khai để thu hồi.

## Lớp học: hành vi kết nối

- Một cửa sổ lớp học mở hai kết nối: trang WebRTC (`/classroom-relay`) và form lớp học native (`/api/classroom/stream`). Server tách chúng thành hai kênh. Trong mỗi kênh, mỗi người dùng chỉ có một kết nối: kết nối mới (reconnect hoặc mở cửa sổ thứ hai) thay kết nối cũ cùng kênh; kết nối cũ nhận mã đóng `4000` và không tự kết nối lại, tránh tín hiệu bị chuyển hai lần. Hai kênh của cùng một cửa sổ không thay nhau.
- Khi một người mất kết nối mà không kịp gửi `participant-leave` (tắt app, rớt mạng), server tự báo `participant-leave` cho những người còn lại nên ô video cũ được gỡ.
- Khi giáo viên đóng lớp (`UpdateSessionStatusAsync` hoặc `POST /api/classroom/{id}/status` với `isOpened=false`), server tăng phiên bản đóng lớp trong `ClassroomRoster`, đóng kết nối của học viên với mã `4001` và hủy các vé chưa dùng của học viên. Kết nối chụp phiên bản này trước khi kiểm tra quyền trong database và chỉ được đăng ký nếu phiên bản chưa đổi (cùng một khóa với thao tác đóng), nên học viên đang vào đúng lúc giáo viên đóng lớp cũng bị từ chối với mã `4001`, không bị bỏ sót. Máy giáo viên vẫn nhận `participant-leave` của từng học viên bị ngắt. Trang lớp học của học viên báo `room-closed`, dọn camera/mic và trạng thái `left`.
- Client tự kết nối lại tối đa 8 lần (1, 2, 4, 8 rồi 10 giây/lần). Sau khi kết nối lại, client gửi lại `participant-join` để đối phương thương lượng lại nếu đã gỡ. Hết lượt thử thì báo lỗi “Mất kết nối máy chủ lớp học”.
- Học viên không được gửi `teacher-*`, `room-full` hoặc tín hiệu `CLOSE`; server bỏ qua. Danh tính, vai trò và phiên của người gửi luôn do server ghi đè.
- Tối đa 32 kết nối mỗi lớp ở server; giao diện WebRTC giới hạn 5 học viên có video.
- Trước khi mở/vào lớp, `ClassroomPreJoinDialog` cho chọn bật/tắt camera và mic (nhớ lựa chọn đến khi tắt app). Trang lớp học bắt đầu đúng trạng thái đó (`micEnabled`/`cameraEnabled` trong cấu hình WebView) và báo lại `local-media-state` để nút native khớp; thiết bị không có thì luôn là tắt.
- Giơ tay đi qua trang WebRTC: học viên gửi `hand-state {h:1|0}`, ô video của học viên có viền và nhãn "✋ Giơ tay" (xếp lên đầu dải), form giáo viên hiện dải vàng ghi tên người đang giơ tay kèm âm báo. Người giơ tay rời lớp thì tên được gỡ.
- Ghim (như Meet/Teams): mỗi ô có nút "📌 Ghim"; ô được ghim phóng to, các ô khác xếp cột bên phải. Học viên vào lớp thấy giáo viên được ghim sẵn, có thể bỏ ghim (về dạng lưới) hoặc ghim người khác; giáo viên vào lớp ở dạng lưới. Khi giáo viên bắt đầu trình bày, màn hình chiếm chỗ ghim; tắt trình bày thì về lại mặc định. Ghim chỉ đổi giao diện máy mình, không gửi cho người khác. Góc phải dưới mỗi ô có nhãn "Teacher"/"Student" (cả ô màn hình đang trình bày) để biết ai là giáo viên.
- Giáo viên kết thúc lớp: trang của học viên nhận mã đóng `4001` và báo `room-closed`; form học viên tự đóng (ghi rời lớp như khi bấm "Rời lớp") và báo "Giáo viên đã kết thúc lớp học."
- Kết nối native (`TcpClassroomClient`) bỏ qua tin không đọc được (tín hiệu WebRTC cùng phòng) thay vì ngắt vòng nhận, và chuẩn hóa vai trò người gửi thành chữ hoa.
- Điểm danh (`Điểm danh buổi học`): mỗi lần vào/ra tạo một dòng `attendance_logs`; hộp thoại gộp theo học viên — giờ vào đầu tiên, giờ rời cuối cùng (hoặc "Đang trong lớp"), số lần vào, tổng thời gian tính từ timestamp. Hợp lệ khi tổng ≥ 30 phút (`AttendanceLogModel.ValidMinutes`). Cột thời gian lưu giờ UTC của database; truy vấn chuyển bằng `AT TIME ZONE` và hộp thoại hiện giờ Việt Nam.

## Chạy và triển khai

Phát triển: làm theo README gốc (`scripts/Start-CourseGuard.ps1`). Signaling dùng chung cổng với API (`5080` local). Không cần chạy thêm relay.

Thêm TURN cho lớp khác mạng (trong `CourseGuard/CourseGuard.Server/.env`):

```env
WEBRTC_STUN_URLS=stun:stun.l.google.com:19302
WEBRTC_TURN_URLS=turn:turn.example.edu:3478?transport=udp,turns:turn.example.edu:5349
WEBRTC_TURN_SECRET=...
WEBRTC_TURN_TTL_SECONDS=14400
```

TURN dùng chế độ `use-auth-secret` của coturn (`static-auth-secret` trong `turnserver.conf` trùng `WEBRTC_TURN_SECRET`). `GET /api/classroom/{id}/ice-servers` chỉ trả cấu hình cho giáo viên của khóa hoặc học viên đã duyệt khi lớp đang mở; người khác nhận `403`. Credential cấp cho từng người và từng phiên lớp: `username = "<unix_expiry>:u<userId>-s<sessionId>"`, `credential = Base64(HMAC-SHA1(secret, username))`; coturn từ chối khi đã quá hạn. Không còn cặp username/password TURN cố định; thiếu `WEBRTC_TURN_SECRET` thì server chỉ trả STUN.

TTL mặc định 14400 giây (4 giờ), giới hạn 600–86400 giây. Trang lớp học chỉ lấy cấu hình ICE một lần khi vào lớp, nên TTL phải dài hơn một buổi học (kết nối signaling tối đa 2 giờ rồi tự nối lại). Nhóm chưa có TURN; nếu cần, tự host coturn trên máy có IP công khai. Không tự đăng ký dịch vụ trả phí.

Máy chủ cho client ở máy khác: cần HTTPS/WSS (client từ chối `http://` ngoài localhost), mở cổng HTTPS của server trên firewall. Với TURN: mở `3478/udp`, `3478/tcp`, `5349/tcp` và dải relay UDP của coturn. Media P2P không đi qua cổng server.

Giới hạn của triển khai hiện tại: vé signaling, danh sách kết nối và OTP nằm trong bộ nhớ một tiến trình. Restart server ngắt mọi lớp (client tự kết nối lại); chạy nhiều instance cần sticky session và kho dùng chung.

## Kiểm thử

Tự động (không cần database):

```powershell
dotnet run --project tests/CourseGuard.ServerSecurityTests
```

Bao gồm kiểm tra tệp/ảnh chat (loại, kích thước, tên tệp, tệp thực thi đổi đuôi), danh sách kết nối lớp học (thay kết nối cũ, không gửi trùng, báo rời phòng đúng lúc, giới hạn phòng, đồng bộ đóng lớp với kết nối đang vào cả đơn luồng lẫn đa luồng), quyền tín hiệu của học viên, kiểm tra quyền theo phiên lớp trước khi cấp ICE/TURN và cấu hình TURN có hạn (HMAC-SHA1, TTL).

Trang lớp học (cần Node.js):

```powershell
node tests/webrtc/classroom.test.js
```

Chạy `classroom.js` trong WebView giả, `RTCPeerConnection` giả xếp thao tác như Chrome:

- gửi dồn tín hiệu như relay (không đợi nhau): offer, offer lặp lại của giáo viên khi offer đầu chưa trả lời xong, rồi ICE candidate. Tín hiệu phải được xử lý lần lượt, không còn lỗi `addIceCandidate ... remote description was null`, không mất candidate;
- giáo viên không có mic (hoặc không có cả mic lẫn camera) vẫn đưa phần audio/video vào offer để nhận tiếng và hình của học viên;
- học viên chỉ gửi thiết bị mình có, không thêm transceiver thừa.
- trình bày màn hình (DOM giả mô phỏng việc trình duyệt dừng thẻ video khi gỡ khỏi trang): trong lúc trình bày học viên vẫn thấy và nghe giáo viên ở dải bên dưới; tắt trình bày thì camera và tiếng giáo viên chạy lại; lần trình bày thứ hai không bị đứng hình; màn hình của giáo viên không có camera/mic vẫn hiện là màn hình (nhận theo id luồng giáo viên gửi kèm `screen-share-state`).
- vào lớp với camera/mic đã tắt: không thiết bị nào bật, `local-media-state` và `participant-join` đều báo tắt; không chọn gì thì bật thiết bị có sẵn;
- giơ tay: học viên gửi `hand-state` và ô của mình được đánh dấu; giáo viên nhận sự kiện `hand-state` khi học viên giơ/hạ tay và ô học viên được đánh dấu.
- ghim: học viên vào lớp thấy giáo viên được ghim, bỏ ghim về lưới, ghim ô khác được; trình bày màn hình chiếm chỗ ghim rồi trả lại giáo viên khi tắt; giáo viên bắt đầu ở dạng lưới và ghim được học viên; mỗi ô (kể cả màn hình trình bày) có nhãn Teacher/Student.

Thủ công trên hai máy — chạy cùng một máy không chứng minh NAT/TURN. Ghi kết quả, máy/mạng và log (đã che dữ liệu nhạy cảm) vào PR:

| # | Kịch bản | Kỳ vọng |
|---|---|---|
| C1 | Giáo viên và học viên gửi tin xen kẽ nhanh | Hai bên thấy đủ, đúng thứ tự, không trùng |
| C2 | Học viên chuyển khóa học khi đang tải | Tin của khóa cũ không hiện trong khóa mới |
| C3 | Gửi PDF 4 MB; gửi tệp 6 MB; gửi `.exe` đổi tên `.pdf` | Tải xuống đúng nội dung; hai trường hợp sau báo lỗi rõ ràng |
| C4 | Gửi nhóm 3 ảnh, tạo/bình chọn/đóng poll | Ảnh hiện ở máy còn lại trong ~2 giây; phiếu bầu cập nhật trong ~4 giây (panel chat đọc lại tối đa 5 poll đang mở mỗi 2 lượt làm mới, vì server API không tạo tin "vừa bình chọn"); tạo vote xong danh sách ở cuối; thẻ vote không bị cắt ở cửa sổ chat lớp học |
| C5 | Rút mạng máy học viên 10 giây rồi cắm lại | Chat tiếp tục, không nhân đôi tin, unread đúng |
| L1 | Giáo viên mở lớp, học viên vào; bật/tắt camera, mic, chia sẻ màn hình | Hai bên thấy/nghe; trạng thái nút khớp |
| L2 | Rút mạng học viên < 30 giây | Học viên tự vào lại, video phục hồi |
| L3 | Tắt hẳn app học viên (Task Manager) | Ô video học viên biến mất ở máy giáo viên |
| L4 | Học viên mở lớp ở cửa sổ thứ hai | Cửa sổ cũ báo đã vào ở cửa sổ khác, không giật qua lại |
| L5 | Giáo viên đóng lớp | Học viên bị ngắt ngay, camera/mic tắt |
| L6 | Hai máy ở hai mạng khác nhau (ví dụ Wi-Fi + 4G) | Có media khi có TURN; ghi rõ nếu chỉ STUN không kết nối được |

Trạng thái: các bài tự động ở trên đã đạt. Các kịch bản C1–C5, L1–L6 chưa được chạy trên hai máy thật trong lượt thay đổi này.
