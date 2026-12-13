using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using CourseGuard.Backend.Data;
using CourseGuard.Backend.Models;
using CourseGuard.Backend.Services.Monitoring;
using CourseGuard.Backend.Services.Storage;
using CourseGuard.Frontend.Helpers;
using CourseGuard.Frontend.Theme;
using CourseGuard.Backend.Services.Realtime;

namespace CourseGuard.Frontend.Forms.Teacher
{
    public partial class MonitorPopupForm : Form
    {
        private readonly int _examId;
        private readonly int _studentId;
        private readonly int _attemptId;
        private readonly CancellationTokenSource _cts = new();
        private readonly PictureBox _picture = new();
        private readonly Label _status = new();
        
        // Cột bên phải cho Vi phạm
        private readonly DataGridView _dgvViolations = new();
        private readonly Button _btnRecordViolation = new();
        
        private readonly ViolationRepository _violationRepo = new();
        private readonly SupabaseStorageService _storageService = new();
        private ClientWebSocket? _ws;
        private bool _cleanedUp;

        public MonitorPopupForm(int teacherId, int examId, int studentId, int attemptId)
        {
            _examId = examId;
            _studentId = studentId;
            _attemptId = attemptId;
            InitializeComponent();
            Text = $"Giám sát thi - HS {studentId}";
            Width = 1200;
            Height = 760;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = MetaTheme.Colors.FormBg;

            SetupLayout();

            SupabaseRealtimeChatService.Instance.OnViolationChanged += OnViolationRealtimeChanged;
            SupabaseRealtimeChatService.Instance.Start();

            FormClosing += (_, _) => CleanupMonitorResources();
        }

        private readonly object _wsSync = new();

        private void CleanupMonitorResources()
        {
            if (_cleanedUp)
                return;

            _cleanedUp = true;
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            ClientWebSocket? ws;
            lock (_wsSync)
            {
                ws = _ws;
                _ws = null;
            }

            if (ws != null && ws.State == WebSocketState.Open)
            {
                string revertRateCommand = $"{_studentId}:3000";
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var revertCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                        byte[] cmdBytes = System.Text.Encoding.UTF8.GetBytes(revertRateCommand);
                        await ws.SendAsync(new ArraySegment<byte>(cmdBytes), WebSocketMessageType.Text, true, revertCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                    finally
                    {
                        try { ws.Dispose(); } catch { }
                    }
                });
            }
            else
            {
                try { ws?.Dispose(); } catch { }
            }

            _picture.Image?.Dispose();
            _picture.Image = null;

            SupabaseRealtimeChatService.Instance.OnViolationChanged -= OnViolationRealtimeChanged;
        }

        private void OnViolationRealtimeChanged(object? sender, ViolationChangedEventArgs e)
        {
            if (e.AttemptId == _attemptId)
            {
                if (InvokeRequired)
                {
                    try
                    {
                        BeginInvoke(new Action(() => OnViolationRealtimeChanged(sender, e)));
                    }
                    catch
                    {
                    }
                    return;
                }

                if (IsDisposed) return;
                LoadViolationsAsync().FireAndForgetSafe(this);
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            StartWebSocketReceiver().FireAndForgetSafe(this);
            LoadViolationsAsync().FireAndForgetSafe(this);
        }

        private async Task StartWebSocketReceiver()
        {
            bool useApi = CourseGuard.Backend.Services.ServerApiClient.Enabled;
            string? relayUrl = null;
            if (!useApi)
            {
                CourseGuard.Backend.Config.AppEnvironment.LoadDotEnvIfExists();
                relayUrl = CourseGuard.Backend.Config.AppEnvironment.GetOptional("RELAY_WS_URL") ?? "ws://localhost:8080/relay";
            }

            CancellationToken token;
            try
            {
                token = _cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            while (!token.IsCancellationRequested && !_cleanedUp)
            {
                ClientWebSocket? activeSocket = null;
                try
                {
                    var nextSocket = new ClientWebSocket();
                    lock (_wsSync)
                    {
                        if (_cleanedUp || token.IsCancellationRequested)
                        {
                            nextSocket.Dispose();
                            break;
                        }
                        _ws?.Dispose();
                        _ws = nextSocket;
                        activeSocket = nextSocket;
                    }

                    SetStatus(useApi ? "Đang kết nối tới Server..." : "Đang kết nối tới Cloud Relay...");
                    if (useApi)
                    {
                        await CourseGuard.Backend.Services.ServerApiClient.ConnectMonitorAsync(activeSocket, _examId, 0, token);
                    }
                    else
                    {
                        string connectionUrl = $"{relayUrl}?role=teacher&examId={_examId}";
                        await activeSocket.ConnectAsync(new Uri(connectionUrl), token);
                    }
                    SetStatus(useApi ? "Đã kết nối tới Server. Đang chờ camera học sinh..." : "Đã kết nối tới Cloud Relay. Đang chờ camera học sinh...");

                    try
                    {
                        string requestRateCommand = $"{_studentId}:1000";
                        byte[] cmdBytes = System.Text.Encoding.UTF8.GetBytes(requestRateCommand);
                        await activeSocket.SendAsync(new ArraySegment<byte>(cmdBytes), WebSocketMessageType.Text, true, token);
                    }
                    catch
                    {
                        // Bỏ qua lỗi gửi tín hiệu ban đầu
                    }

                    var buffer = new byte[64 * 1024];
                    int maxPacketBytes = ScreenStreamProtocol.MaxFrameBytes + ScreenStreamProtocol.HeaderLength;
                    while (activeSocket.State == WebSocketState.Open && !token.IsCancellationRequested && !_cleanedUp)
                    {
                        byte[]? message = await ScreenStreamProtocol.ReceiveBinaryMessageAsync(
                            activeSocket,
                            buffer,
                            token,
                            maxPacketBytes);
                        if (message == null)
                            break;

                        if (message.Length > 0)
                        {
                            ProcessReceivedPacket(message, message.Length);
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested || _cleanedUp) break;
                    SetStatus($"Lỗi kết nối: {ex.Message}. Đang kết nối lại...");
                    try
                    {
                        await Task.Delay(2000, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private void ProcessReceivedPacket(byte[] packet, int count)
        {
            if (count < ScreenStreamProtocol.HeaderLength) return;

            var header = new byte[ScreenStreamProtocol.HeaderLength];
            Buffer.BlockCopy(packet, 0, header, 0, ScreenStreamProtocol.HeaderLength);

            if (!ScreenStreamProtocol.TryReadHeader(header, out byte frameType, out int frameExamId, out int frameStudentId, out int frameAttemptId, out _, out int jpegLength))
                return;

            if (count - ScreenStreamProtocol.HeaderLength < jpegLength) return;

            var jpegBytes = new byte[jpegLength];
            Buffer.BlockCopy(packet, ScreenStreamProtocol.HeaderLength, jpegBytes, 0, jpegLength);

            var args = new ScreenFrameReceivedEventArgs(frameType, frameExamId, frameStudentId, frameAttemptId, jpegBytes);
            
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Service_FrameReceived(this, args)));
            }
            else
            {
                Service_FrameReceived(this, args);
            }
        }

        private void SetupLayout()
        {
            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterDistance = 800,
                FixedPanel = FixedPanel.Panel2,
                BackColor = MetaTheme.Colors.Border
            };

            // PANEL 1: Camera giám sát
            var pnlLeft = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
            _status.Dock = DockStyle.Top;
            _status.Height = 38;
            _status.Text = "Đang kết nối...";
            _status.ForeColor = Color.White;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.Padding = new Padding(12, 0, 0, 0);
            
            _picture.Dock = DockStyle.Fill;
            _picture.BackColor = Color.Black;
            _picture.SizeMode = PictureBoxSizeMode.Zoom;
            
            pnlLeft.Controls.Add(_picture);
            pnlLeft.Controls.Add(_status);

            // PANEL 2: Danh sách vi phạm
            var pnlRight = new Panel { Dock = DockStyle.Fill, BackColor = MetaTheme.Colors.FormBg, Padding = new Padding(16) };
            
            var lblTitle = new Label
            {
                Text = "Danh sách vi phạm",
                Font = MetaTheme.Fonts.HeadingMd(),
                ForeColor = MetaTheme.Colors.TextPrimary,
                Dock = DockStyle.Top,
                Height = 40,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _dgvViolations.Dock = DockStyle.Fill;
            MetaTheme.StyleGrid(_dgvViolations);
            _dgvViolations.Columns.Add("CreatedAt", "Thời gian");
            _dgvViolations.Columns.Add("Type", "Loại vi phạm");

            _dgvViolations.Columns.Add("Severity", "Mức độ");

            var btnCol = new DataGridViewButtonColumn
            {
                Name = "ViewImage",
                HeaderText = "Ảnh chụp",
                Text = "Xem",
                UseColumnTextForButtonValue = true
            };
            _dgvViolations.Columns.Add(btnCol);
            _dgvViolations.CellClick += DgvViolations_CellClick;

            var pnlBottom = new Panel { Dock = DockStyle.Bottom, Height = 60, Padding = new Padding(0, 16, 0, 0) };
            _btnRecordViolation.Text = "Ghi nhận vi phạm";
            _btnRecordViolation.Dock = DockStyle.Fill;
            MetaTheme.StyleLogoutButton(_btnRecordViolation);
            _btnRecordViolation.Click += BtnRecordViolation_Click;
            pnlBottom.Controls.Add(_btnRecordViolation);

            pnlRight.Controls.Add(_dgvViolations);
            pnlRight.Controls.Add(lblTitle);
            pnlRight.Controls.Add(pnlBottom);

            split.Panel1.Controls.Add(pnlLeft);
            split.Panel2.Controls.Add(pnlRight);
            Controls.Add(split);
        }

        private async void BtnRecordViolation_Click(object? sender, EventArgs e)
        {
            if (_picture.Image == null)
            {
                MetaTheme.ShowModernDialog("Chưa có hình ảnh camera từ máy học sinh để ghi nhận.", "Thông báo");
                return;
            }

            _btnRecordViolation.Enabled = false;
            _btnRecordViolation.Text = "Đang xử lý...";

            try
            {
                // Chụp lại khung hình hiện tại
                using var ms = new MemoryStream();
                using var bmp = new Bitmap(_picture.Image);
                bmp.Save(ms, ImageFormat.Jpeg);
                byte[] imageBytes = ms.ToArray();

                // 1. Upload ảnh (fallback lưu vi phạm ngay cả khi upload ảnh lỗi)
                string? imageUrl = null;
                string? uploadWarning = null;
                try
                {
                    string fileName = $"violation_exam{_examId}_student{_studentId}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.jpg";
                    imageUrl = await _storageService.UploadViolationImageAsync(imageBytes, fileName);
                }
                catch (Exception uploadEx)
                {
                    uploadWarning = uploadEx.Message;
                }

                // 2. Lưu database
                var violation = new ViolationModel
                {
                    UserId = _studentId,
                    ExamAttemptId = _attemptId > 0 ? _attemptId : null,
                    Type = "Mất Focus / Chuyển Tab (Ghi nhận thủ công)",
                    Severity = ViolationSeverityMap.Get("SCREEN_SWITCH"),
                    ActionTaken = "RECORDED_MANUALLY",
                    ImageUrl = imageUrl
                };
                await _violationRepo.InsertViolationAsync(violation);

                // 3. Reload list
                if (IsDisposed)
                    return;

                await LoadViolationsAsync();
                if (IsDisposed)
                    return;

                if (uploadWarning != null)
                {
                    MetaTheme.ShowModernDialog(
                        $"Đã ghi nhận vi phạm vào hệ thống, nhưng chưa tải được ảnh bằng chứng lên Storage ({uploadWarning}).",
                        "Cảnh báo lưu ảnh",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                else
                {
                    MetaTheme.ShowModernDialog("Đã ghi nhận vi phạm thành công!", "Thành công");
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    MetaTheme.ShowModernDialog($"Lỗi khi ghi nhận vi phạm: {ex.Message}", "Lỗi");
                }
            }
            finally
            {
                if (!IsDisposed && !_btnRecordViolation.IsDisposed)
                {
                    _btnRecordViolation.Enabled = true;
                    _btnRecordViolation.Text = "Ghi nhận vi phạm";
                }
            }
        }

        private async Task LoadViolationsAsync()
        {
            if (_attemptId <= 0 || IsDisposed) return;

            try
            {
                var violations = await _violationRepo.GetViolationsByAttemptIdAsync(_attemptId);
                if (IsDisposed) return;

                if (InvokeRequired)
                {
                    BeginInvoke(new MethodInvoker(() => BindViolations(violations)));
                }
                else
                {
                    BindViolations(violations);
                }
            }
            catch (Exception ex)
            {
                // Bỏ qua lỗi load ban đầu để không làm phiền giám thị
                Console.WriteLine(ex.Message);
            }
        }

        private void BindViolations(System.Collections.Generic.List<ViolationModel> violations)
        {
            if (IsDisposed || _dgvViolations.IsDisposed)
                return;

            _dgvViolations.Rows.Clear();
            foreach (var v in violations)
            {
                int rowIndex = _dgvViolations.Rows.Add(v.CreatedAt.ToLocalTime().ToString("HH:mm:ss"), v.Type, v.Severity);
                _dgvViolations.Rows[rowIndex].Tag = v.ImageUrl;
            }
        }

        private async void DgvViolations_CellClick(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0 && e.RowIndex < _dgvViolations.Rows.Count
                && _dgvViolations.Columns["ViewImage"] is DataGridViewColumn imageColumn
                && e.ColumnIndex == imageColumn.Index)
            {
                string? url = _dgvViolations.Rows[e.RowIndex].Tag as string;
                if (!string.IsNullOrEmpty(url))
                {
                    try
                    {
                        if (url.StartsWith("api/monitor/evidence/", StringComparison.Ordinal))
                        {
                            var bytes = await CourseGuard.Backend.Services.ServerApiClient.GetAsync<byte[]>(url);
                            if (IsDisposed) return;
                            using var imageStream = new MemoryStream(bytes);
                            using var decoded = Image.FromStream(imageStream);
                            using var viewer = new Form { Text = "Ảnh vi phạm", Width = 900, Height = 650 };
                            using var preview = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = new Bitmap(decoded) };
                            viewer.Controls.Add(preview);
                            viewer.ShowDialog(this);
                            preview.Image?.Dispose();
                            return;
                        }
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = url,
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        if (!IsDisposed)
                            MetaTheme.ShowModernDialog($"Không thể mở link ảnh: {ex.Message}", "Lỗi");
                    }
                }
                else
                {
                    MetaTheme.ShowModernDialog("Vi phạm này không có ảnh đính kèm.", "Thông báo");
                }
            }
        }

        private void Service_FrameReceived(object? sender, ScreenFrameReceivedEventArgs e)
        {
            if (e.StudentId != _studentId) return;

            Bitmap? frame = null;
            try
            {
                using var ms = new MemoryStream(e.JpegBytes);
                using var source = Image.FromStream(ms);
                frame = new Bitmap(source);
                if (IsDisposed)
                {
                    frame.Dispose();
                    return;
                }

                if (InvokeRequired)
                {
                    Bitmap capturedFrame = frame;
                    frame = null;
                    try
                    {
                        BeginInvoke(new MethodInvoker(() =>
                        {
                            if (IsDisposed)
                            {
                                capturedFrame.Dispose();
                                return;
                            }

                            SetFrame(capturedFrame, e.FrameType);
                        }));
                    }
                    catch
                    {
                        capturedFrame.Dispose();
                    }
                }
                else
                {
                    Bitmap readyFrame = frame;
                    frame = null;
                    SetFrame(readyFrame, e.FrameType);
                }
            }
            catch
            {
                frame?.Dispose();
                // Bỏ qua lỗi parse hình ảnh bị hỏng nếu có
            }
        }

        private void SetFrame(Image frame, byte frameType)
        {
            Image? old = _picture.Image;
            _picture.Image = frame;
            old?.Dispose();
            
            _picture.Refresh(); // Ép vẽ lại ngay lập tức để tránh dính ảnh cũ
            
            if (frameType == 1) // Cảnh báo gian lận
            {
                _status.Text = "PHÁT HIỆN GIAN LẬN: SINH VIÊN CỐ TÌNH CHUYỂN TAB";
                _status.ForeColor = Color.Red;
                _status.BackColor = Color.Yellow;
            }
            else
            {
                _status.Text = "Đang nhận camera học sinh liên tục qua relay";
                _status.ForeColor = MetaTheme.Colors.Success;
                _status.BackColor = Color.Transparent;
            }
        }

        private void SetStatus(string status)
        {
            if (IsDisposed || _status.IsDisposed)
                return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new MethodInvoker(() =>
                    {
                        if (!IsDisposed && !_status.IsDisposed)
                            _status.Text = status;
                    }));
                }
                catch
                {
                }
            }
            else
            {
                _status.Text = status;
                _status.ForeColor = Color.White;
            }
        }
    }
}
