using System;
using System.Collections.Generic;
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
using CourseGuard.Backend.Services.Realtime;
using CourseGuard.Backend.Services.Storage;
using CourseGuard.Frontend.Helpers;
using CourseGuard.Frontend.Theme;

namespace CourseGuard.Frontend.Forms.Teacher
{
    public partial class MonitorPopupForm : Form
    {
        private readonly int _examId;
        private readonly int _studentId;
        private readonly int _attemptId;
        private readonly string _studentName;
        private readonly CancellationTokenSource _cts = new();
        private readonly PictureBox _picture = new();
        private readonly Label _status = new();
        private readonly Label _lblCheatSummary = new();
        private readonly Button _btnRefreshLogs = new();
        private readonly DataGridView _dgvViolations = new();
        private readonly Button _btnRecordViolation = new();
        private readonly ViolationRepository _violationRepo = new();
        private readonly SupabaseStorageService _storageService = new();
        private readonly object _wsSync = new();
        private ClientWebSocket? _ws;
        private Bitmap? _pendingFrame;
        private byte _pendingFrameType;
        private int _paintScheduled;
        private bool _cleanedUp;

        public MonitorPopupForm(int teacherId, int examId, int studentId, int attemptId, string? studentName = null)
        {
            _examId = examId;
            _studentId = studentId;
            _attemptId = attemptId;
            _studentName = string.IsNullOrWhiteSpace(studentName) ? $"Sinh viên #{studentId}" : studentName.Trim();

            InitializeComponent();
            DoubleBuffered = true;
            Text = $"Giám sát màn hình - {_studentName}";
            Width = 1220;
            Height = 760;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = MetaTheme.Colors.FormBg;

            SetupLayout();

            SupabaseRealtimeChatService.Instance.OnViolationChanged += OnViolationRealtimeChanged;
            SupabaseRealtimeChatService.Instance.Start();

            FormClosing += (_, _) => CleanupMonitorResources();
        }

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
                string revertRateCommand = $"{_studentId}:2500";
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

            Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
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

                    SetStatus($"Đang kết nối màn hình máy {_studentName}...");
                    if (useApi)
                    {
                        await CourseGuard.Backend.Services.ServerApiClient.ConnectMonitorAsync(activeSocket, _examId, 0, token);
                    }
                    else
                    {
                        string connectionUrl = $"{relayUrl}?role=teacher&examId={_examId}";
                        await activeSocket.ConnectAsync(new Uri(connectionUrl), token);
                    }
                    SetStatus($"Đã kết nối. Đang chờ ảnh màn hình của {_studentName}...");

                    try
                    {
                        string requestRateCommand = $"{_studentId}:1200";
                        byte[] cmdBytes = System.Text.Encoding.UTF8.GetBytes(requestRateCommand);
                        await activeSocket.SendAsync(new ArraySegment<byte>(cmdBytes), WebSocketMessageType.Text, true, token);
                    }
                    catch
                    {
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
                    SetStatus($"Lỗi kết nối: {ex.Message}. Đang thử lại...");
                    try
                    {
                        await Task.Delay(2000, token);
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
            if (count < ScreenStreamProtocol.HeaderLength || IsDisposed || _cleanedUp)
                return;

            var header = new byte[ScreenStreamProtocol.HeaderLength];
            Buffer.BlockCopy(packet, 0, header, 0, ScreenStreamProtocol.HeaderLength);

            if (!ScreenStreamProtocol.TryReadHeader(
                    header,
                    out byte frameType,
                    out _,
                    out int frameStudentId,
                    out _,
                    out _,
                    out int jpegLength))
            {
                return;
            }

            if (frameStudentId != _studentId || count - ScreenStreamProtocol.HeaderLength < jpegLength)
                return;

            Bitmap? decodedFrame = null;
            try
            {
                using var ms = new MemoryStream(packet, ScreenStreamProtocol.HeaderLength, jpegLength, writable: false);
                using var source = Image.FromStream(ms);
                decodedFrame = new Bitmap(source);
            }
            catch
            {
                decodedFrame?.Dispose();
                return;
            }

            if (IsDisposed || _cleanedUp)
            {
                decodedFrame.Dispose();
                return;
            }

            _pendingFrameType = frameType;
            Bitmap? stale = Interlocked.Exchange(ref _pendingFrame, decodedFrame);
            stale?.Dispose();

            if (Interlocked.CompareExchange(ref _paintScheduled, 1, 0) == 0)
            {
                ScheduleUiFrameFlush();
            }
        }

        private void ScheduleUiFrameFlush()
        {
            if (IsDisposed || _cleanedUp || !IsHandleCreated)
            {
                Interlocked.Exchange(ref _paintScheduled, 0);
                Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
                return;
            }

            try
            {
                if (InvokeRequired)
                    BeginInvoke(new MethodInvoker(FlushPendingFrame));
                else
                    FlushPendingFrame();
            }
            catch
            {
                Interlocked.Exchange(ref _paintScheduled, 0);
                Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
            }
        }

        private void FlushPendingFrame()
        {
            Interlocked.Exchange(ref _paintScheduled, 0);
            if (IsDisposed || _cleanedUp)
            {
                Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
                return;
            }

            Bitmap? next = Interlocked.Exchange(ref _pendingFrame, null);
            if (next != null)
            {
                SetFrame(next, _pendingFrameType);
            }

            if (Volatile.Read(ref _pendingFrame) != null && Interlocked.CompareExchange(ref _paintScheduled, 1, 0) == 0)
            {
                ScheduleUiFrameFlush();
            }
        }

        private void SetupLayout()
        {
            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterDistance = 780,
                FixedPanel = FixedPanel.Panel2,
                BackColor = MetaTheme.Colors.Border
            };

            var pnlLeft = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(18, 20, 24) };
            _status.Dock = DockStyle.Top;
            _status.Height = 38;
            _status.Text = $"Đang kết nối màn hình máy {_studentName}...";
            _status.ForeColor = Color.White;
            _status.BackColor = Color.FromArgb(24, 27, 34);
            _status.Font = MetaTheme.Fonts.BodySmBold();
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.Padding = new Padding(12, 0, 12, 0);

            _picture.Dock = DockStyle.Fill;
            _picture.BackColor = Color.FromArgb(18, 20, 24);
            _picture.SizeMode = PictureBoxSizeMode.Zoom;

            pnlLeft.Controls.Add(_picture);
            pnlLeft.Controls.Add(_status);

            var pnlRight = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = MetaTheme.Colors.FormBg,
                Padding = new Padding(14)
            };

            var headerPanel = new Panel { Dock = DockStyle.Top, Height = 64 };
            var lblTitle = new Label
            {
                Text = $"Log chống gian lận - {_studentName}",
                Font = MetaTheme.Fonts.HeadingMd(),
                ForeColor = MetaTheme.Colors.TextPrimary,
                Dock = DockStyle.Top,
                Height = 32,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft
            };

            var summaryRow = new Panel { Dock = DockStyle.Bottom, Height = 28 };
            _lblCheatSummary.Dock = DockStyle.Fill;
            _lblCheatSummary.Text = "Đang tải log...";
            _lblCheatSummary.Font = MetaTheme.Fonts.BodySmBold();
            _lblCheatSummary.ForeColor = MetaTheme.Colors.TextSecondary;
            _lblCheatSummary.TextAlign = ContentAlignment.MiddleLeft;

            _btnRefreshLogs.Text = "Làm mới";
            _btnRefreshLogs.Dock = DockStyle.Right;
            _btnRefreshLogs.Width = 92;
            _btnRefreshLogs.FlatStyle = FlatStyle.Flat;
            _btnRefreshLogs.FlatAppearance.BorderSize = 1;
            _btnRefreshLogs.FlatAppearance.BorderColor = MetaTheme.Colors.Border;
            _btnRefreshLogs.BackColor = AppColors.BgCard;
            _btnRefreshLogs.ForeColor = AppColors.TextPrimary;
            _btnRefreshLogs.Font = MetaTheme.Fonts.BodySmBold();
            _btnRefreshLogs.Cursor = Cursors.Hand;
            _btnRefreshLogs.Click += (_, _) => LoadViolationsAsync().FireAndForgetSafe(this);

            summaryRow.Controls.Add(_lblCheatSummary);
            summaryRow.Controls.Add(_btnRefreshLogs);
            headerPanel.Controls.Add(summaryRow);
            headerPanel.Controls.Add(lblTitle);

            _dgvViolations.Dock = DockStyle.Fill;
            MetaTheme.StyleGrid(_dgvViolations);
            _dgvViolations.Columns.Add("CreatedAt", "Giờ");
            _dgvViolations.Columns.Add("Type", "Hành vi ghi nhận");
            _dgvViolations.Columns.Add("Severity", "Mức");

            var btnCol = new DataGridViewButtonColumn
            {
                Name = "ViewImage",
                HeaderText = "Ảnh",
                Text = "Xem",
                UseColumnTextForButtonValue = true
            };
            _dgvViolations.Columns.Add(btnCol);
            _dgvViolations.Columns["CreatedAt"]!.FillWeight = 20;
            _dgvViolations.Columns["Type"]!.FillWeight = 48;
            _dgvViolations.Columns["Severity"]!.FillWeight = 16;
            _dgvViolations.Columns["ViewImage"]!.FillWeight = 16;
            _dgvViolations.CellClick += DgvViolations_CellClick;

            var pnlBottom = new Panel { Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(0, 12, 0, 0) };
            _btnRecordViolation.Text = "Chụp & ghi nhận vi phạm";
            _btnRecordViolation.Dock = DockStyle.Fill;
            MetaTheme.StyleLogoutButton(_btnRecordViolation);
            _btnRecordViolation.Click += BtnRecordViolation_Click;
            pnlBottom.Controls.Add(_btnRecordViolation);

            pnlRight.Controls.Add(_dgvViolations);
            pnlRight.Controls.Add(headerPanel);
            pnlRight.Controls.Add(pnlBottom);

            split.Panel1.Controls.Add(pnlLeft);
            split.Panel2.Controls.Add(pnlRight);
            Controls.Add(split);
        }

        private async void BtnRecordViolation_Click(object? sender, EventArgs e)
        {
            if (_picture.Image == null)
            {
                MetaTheme.ShowModernDialog("Chưa có hình ảnh màn hình từ máy học sinh để ghi nhận.", "Thông báo");
                return;
            }

            _btnRecordViolation.Enabled = false;
            _btnRecordViolation.Text = "Đang xử lý...";

            try
            {
                using var ms = new MemoryStream();
                using var bmp = new Bitmap(_picture.Image);
                bmp.Save(ms, ImageFormat.Jpeg);
                byte[] imageBytes = ms.ToArray();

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

                var violation = new ViolationModel
                {
                    UserId = _studentId,
                    ExamAttemptId = _attemptId > 0 ? _attemptId : null,
                    Type = "Ghi nhận vi phạm từ màn hình giám sát",
                    Severity = ViolationSeverityMap.Get("SCREEN_SWITCH"),
                    ActionTaken = "RECORDED_MANUALLY",
                    ImageUrl = imageUrl
                };
                await _violationRepo.InsertViolationAsync(violation);

                if (IsDisposed)
                    return;

                await LoadViolationsAsync();
                if (IsDisposed)
                    return;

                if (uploadWarning != null)
                {
                    MetaTheme.ShowModernDialog(
                        $"Đã ghi nhận vi phạm vào hệ thống, nhưng chưa tải được ảnh bằng chứng ({uploadWarning}).",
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
                    _btnRecordViolation.Text = "Chụp & ghi nhận vi phạm";
                }
            }
        }

        private async Task LoadViolationsAsync()
        {
            if (_attemptId <= 0 || IsDisposed)
            {
                if (!IsDisposed && !_lblCheatSummary.IsDisposed)
                {
                    _lblCheatSummary.Text = "Không có mã lượt thi để tra log.";
                    _lblCheatSummary.ForeColor = MetaTheme.Colors.TextSecondary;
                }
                return;
            }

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
                Console.WriteLine(ex.Message);
            }
        }

        private void BindViolations(List<ViolationModel> violations)
        {
            if (IsDisposed || _dgvViolations.IsDisposed)
                return;

            _dgvViolations.SuspendLayout();
            try
            {
                _dgvViolations.Rows.Clear();
                foreach (var v in violations)
                {
                    int rowIndex = _dgvViolations.Rows.Add(
                        v.CreatedAt.ToLocalTime().ToString("HH:mm:ss"),
                        v.Type,
                        v.Severity);
                    _dgvViolations.Rows[rowIndex].Tag = v.ImageUrl;
                }
            }
            finally
            {
                _dgvViolations.ResumeLayout();
            }

            if (violations.Count == 0)
            {
                _lblCheatSummary.Text = "Bình thường - Chưa phát hiện hành vi gian lận";
                _lblCheatSummary.ForeColor = AppColors.Success;
            }
            else
            {
                _lblCheatSummary.Text = $"Cảnh báo: phát hiện {violations.Count} log bất thường";
                _lblCheatSummary.ForeColor = AppColors.Danger;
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
                            using var viewer = new Form { Text = $"Ảnh bằng chứng - {_studentName}", Width = 900, Height = 650 };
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
                    MetaTheme.ShowModernDialog("Log này chỉ ghi nhận sự kiện chống gian lận, không có ảnh chụp đính kèm.", "Thông báo");
                }
            }
        }

        private void SetFrame(Image frame, byte frameType)
        {
            Image? old = _picture.Image;
            _picture.Image = frame;
            old?.Dispose();

            if (frameType == 1)
            {
                _status.Text = $"CẢNH BÁO CHEAT ({_studentName}): PHÁT HIỆN CHUYỂN TAB / RỜI CỬA SỔ THI";
                _status.ForeColor = Color.White;
                _status.BackColor = Color.FromArgb(220, 38, 38);
            }
            else
            {
                _status.Text = $"Đang giám sát màn hình máy {_studentName}";
                _status.ForeColor = Color.FromArgb(134, 239, 172);
                _status.BackColor = Color.FromArgb(24, 27, 34);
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
