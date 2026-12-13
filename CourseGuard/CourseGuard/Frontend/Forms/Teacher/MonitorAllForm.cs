using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using CourseGuard.Backend.Data;
using CourseGuard.Backend.Models;
using CourseGuard.Backend.Services;
using CourseGuard.Backend.Services.Monitoring;
using CourseGuard.Frontend.Helpers;
using CourseGuard.Frontend.Theme;

namespace CourseGuard.Frontend.Forms.Teacher
{
    public partial class MonitorAllForm : Form
    {
        private readonly DoubleBufferedFlowLayout _flowLayoutPanel = new();
        private readonly ConcurrentDictionary<int, StudentMonitorCard> _studentCards = new();
        private readonly ConcurrentDictionary<int, string> _studentNames = new();
        private readonly ConcurrentDictionary<int, byte> _nameLookupInFlight = new();
        private readonly ConcurrentDictionary<int, MonitorPopupForm> _openPopups = new();
        private readonly ConcurrentDictionary<int, ClientWebSocket> _relaySockets = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly List<int> _relayExamIds;
        private readonly object _fragmentLock = new();
        private readonly MemoryStream _fragmentBuffer = new();
        private ApiMonitorReceiver? _apiReceiver;
        private bool _cleanedUp;

        public MonitorAllForm() : this(0, null, null)
        {
        }

        public MonitorAllForm(int examId, IEnumerable<int>? examIds = null, IReadOnlyDictionary<int, string>? studentNames = null)
        {
            _relayExamIds = (examIds ?? Array.Empty<int>())
                .Concat(examId > 0 ? new[] { examId } : Array.Empty<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (studentNames != null)
            {
                foreach (var pair in studentNames)
                {
                    if (pair.Key > 0 && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        _studentNames[pair.Key] = pair.Value.Trim();
                    }
                }
            }

            DoubleBuffered = true;
            Text = "Giám sát màn hình tất cả sinh viên";
            Width = 1080;
            Height = 720;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = MetaTheme.Colors.FormBg;

            _flowLayoutPanel.Dock = DockStyle.Fill;
            _flowLayoutPanel.AutoScroll = true;
            _flowLayoutPanel.Padding = new Padding(16);
            _flowLayoutPanel.BackColor = MetaTheme.Colors.FormBg;
            Controls.Add(_flowLayoutPanel);

            if (ServerApiClient.Enabled)
            {
                _apiReceiver = new ApiMonitorReceiver();
                _apiReceiver.FrameReceived += Service_FrameReceived;
            }
            else
            {
                TcpScreenMonitorService.Instance.FrameReceived += Service_FrameReceived;
            }
            FormClosing += MonitorAllForm_FormClosing;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (_apiReceiver is not null)
            {
                _apiReceiver.RunAsync().FireAndForgetSafe(this);
                return;
            }

            TcpScreenMonitorService.Instance.StartListening();
            foreach (int examId in _relayExamIds)
            {
                StartWebSocketRelayReceiverAsync(examId, _cts.Token).FireAndForgetSafe(this);
            }
        }

        private void MonitorAllForm_FormClosing(object? sender, FormClosingEventArgs e)
        {
            CleanupMonitorResources();
        }

        private void CleanupMonitorResources()
        {
            if (_cleanedUp)
                return;

            _cleanedUp = true;
            if (_apiReceiver is not null)
            {
                _apiReceiver.FrameReceived -= Service_FrameReceived;
                _apiReceiver.Dispose();
                _apiReceiver = null;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            foreach (var pair in _relaySockets)
            {
                try
                {
                    pair.Value.Abort();
                    pair.Value.Dispose();
                }
                catch
                {
                }
            }
            _relaySockets.Clear();

            lock (_fragmentLock)
            {
                _fragmentBuffer.SetLength(0);
            }

            TcpScreenMonitorService.Instance.FrameReceived -= Service_FrameReceived;
            DisposeCardImages();
        }

        private void DisposeCardImages()
        {
            foreach (var card in _studentCards.Values)
                card.DisposeImage();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CleanupMonitorResources();
                _fragmentBuffer.Dispose();
                _cts.Dispose();
            }
            base.Dispose(disposing);
        }

        private async Task StartWebSocketRelayReceiverAsync(int examId, CancellationToken cancellationToken)
        {
            CourseGuard.Backend.Config.AppEnvironment.LoadDotEnvIfExists();
            string relayUrl = CourseGuard.Backend.Config.AppEnvironment.GetOptional("RELAY_WS_URL") ?? "ws://localhost:8080/relay";

            while (!cancellationToken.IsCancellationRequested)
            {
                using var ws = new ClientWebSocket();
                _relaySockets[examId] = ws;
                try
                {
                    string connectionUrl = $"{relayUrl}?role=teacher&examId={examId}";
                    await ws.ConnectAsync(new Uri(connectionUrl), cancellationToken);
                    await ReceiveWebSocketMessagesAsync(ws, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    try
                    {
                        await Task.Delay(2000, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                finally
                {
                    _relaySockets.TryRemove(new KeyValuePair<int, ClientWebSocket>(examId, ws));
                }
            }
        }

        internal async Task ReceiveWebSocketMessagesAsync(WebSocket ws, CancellationToken cancellationToken)
        {
            var receiveBuffer = new byte[64 * 1024];
            int maxPacketBytes = ScreenStreamProtocol.MaxFrameBytes + ScreenStreamProtocol.HeaderLength;
            while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                byte[]? message = await ScreenStreamProtocol.ReceiveBinaryMessageAsync(
                    ws,
                    receiveBuffer,
                    cancellationToken,
                    maxPacketBytes);
                if (message == null)
                {
                    break;
                }

                if (message.Length > 0)
                {
                    lock (_fragmentLock)
                    {
                        _fragmentBuffer.SetLength(0);
                    }

                    ProcessReceivedPacket(message, message.Length);

                    lock (_fragmentLock)
                    {
                        _fragmentBuffer.SetLength(0);
                    }
                }
            }
        }

        private void ProcessReceivedPacket(byte[] packet, int count)
        {
            if (packet == null || count <= 0 || count > packet.Length)
                return;

            int maxPacketBytes = ScreenStreamProtocol.MaxFrameBytes + ScreenStreamProtocol.HeaderLength;
            List<ScreenFrameReceivedEventArgs>? readyFrames = null;

            lock (_fragmentLock)
            {
                if (_fragmentBuffer.Length + count > maxPacketBytes)
                {
                    _fragmentBuffer.SetLength(0);
                    return;
                }

                _fragmentBuffer.Write(packet, 0, count);
                byte[] buffered = _fragmentBuffer.ToArray();
                int bufferedLength = buffered.Length;
                int offset = 0;

                while (bufferedLength - offset > 0)
                {
                    int magicCheckLength = Math.Min(bufferedLength - offset, ScreenStreamProtocol.Magic.Length);
                    bool validMagicPrefix = true;
                    for (int i = 0; i < magicCheckLength; i++)
                    {
                        if (buffered[offset + i] != ScreenStreamProtocol.Magic[i])
                        {
                            validMagicPrefix = false;
                            break;
                        }
                    }

                    if (!validMagicPrefix || (bufferedLength - offset >= 5 && buffered[offset + 4] != ScreenStreamProtocol.Version))
                    {
                        _fragmentBuffer.SetLength(0);
                        return;
                    }

                    if (bufferedLength - offset < ScreenStreamProtocol.HeaderLength)
                    {
                        break;
                    }

                    var header = new byte[ScreenStreamProtocol.HeaderLength];
                    Buffer.BlockCopy(buffered, offset, header, 0, ScreenStreamProtocol.HeaderLength);
                    if (!ScreenStreamProtocol.TryReadHeader(
                        header,
                        out byte frameType,
                        out int frameExamId,
                        out int frameStudentId,
                        out int frameAttemptId,
                        out _,
                        out int jpegLength))
                    {
                        _fragmentBuffer.SetLength(0);
                        return;
                    }

                    int totalPacketLength = ScreenStreamProtocol.HeaderLength + jpegLength;
                    if (totalPacketLength > maxPacketBytes)
                    {
                        _fragmentBuffer.SetLength(0);
                        return;
                    }

                    if (bufferedLength - offset < totalPacketLength)
                    {
                        break;
                    }

                    var jpegBytes = new byte[jpegLength];
                    Buffer.BlockCopy(buffered, offset + ScreenStreamProtocol.HeaderLength, jpegBytes, 0, jpegLength);
                    readyFrames ??= new List<ScreenFrameReceivedEventArgs>();
                    readyFrames.Add(new ScreenFrameReceivedEventArgs(frameType, frameExamId, frameStudentId, frameAttemptId, jpegBytes));
                    offset += totalPacketLength;
                }

                if (offset > 0)
                {
                    _fragmentBuffer.SetLength(0);
                    if (bufferedLength > offset)
                    {
                        _fragmentBuffer.Write(buffered, offset, bufferedLength - offset);
                    }
                }
            }

            if (readyFrames != null)
            {
                foreach (var frameEvent in readyFrames)
                {
                    Service_FrameReceived(this, frameEvent);
                }
            }
        }

        private void Service_FrameReceived(object? sender, ScreenFrameReceivedEventArgs e)
        {
            if (IsDisposed || _cleanedUp)
                return;

            Bitmap? frame = null;
            try
            {
                using var ms = new MemoryStream(e.JpegBytes);
                using var source = Image.FromStream(ms);
                frame = new Bitmap(source);

                if (IsDisposed || _cleanedUp)
                {
                    frame.Dispose();
                    return;
                }

                if (_studentCards.TryGetValue(e.StudentId, out var existingCard))
                {
                    existingCard.QueueFrame(frame, e.FrameType);
                    frame = null;
                    return;
                }

                if (InvokeRequired)
                {
                    Bitmap capturedFrame = frame;
                    frame = null;
                    BeginInvoke(new MethodInvoker(() =>
                    {
                        if (IsDisposed || _cleanedUp)
                        {
                            capturedFrame.Dispose();
                            return;
                        }
                        UpdateStudentCard(e.StudentId, e.ExamId, e.AttemptId, capturedFrame, e.FrameType);
                    }));
                }
                else
                {
                    Bitmap readyFrame = frame;
                    frame = null;
                    UpdateStudentCard(e.StudentId, e.ExamId, e.AttemptId, readyFrame, e.FrameType);
                }
            }
            catch
            {
                frame?.Dispose();
            }
        }

        private void UpdateStudentCard(int studentId, int examId, int attemptId, Bitmap frame, byte frameType)
        {
            if (IsDisposed || _cleanedUp)
            {
                frame.Dispose();
                return;
            }

            if (!_studentCards.TryGetValue(studentId, out var card))
            {
                string initialName = _studentNames.TryGetValue(studentId, out string? knownName)
                    ? knownName
                    : $"Sinh viên #{studentId}";
                card = new StudentMonitorCard(studentId, examId, attemptId, initialName, OpenStudentDetailPopup);
                _studentCards[studentId] = card;
                _flowLayoutPanel.Controls.Add(card);

                if (!_studentNames.ContainsKey(studentId))
                {
                    ResolveStudentNameAsync(studentId).FireAndForgetSafe(this);
                }
            }

            card.QueueFrame(frame, frameType);
        }

        private async Task ResolveStudentNameAsync(int studentId)
        {
            if (studentId <= 0 || !_nameLookupInFlight.TryAdd(studentId, 1))
                return;

            try
            {
                string? resolvedName = null;
                if (ServerApiClient.Enabled)
                {
                    var sessions = await ServerApiClient.PostAsync<List<TeacherActiveExamSessionModel>>(
                        "api/teacher/GetActiveExamSessions",
                        new { },
                        _cts.Token);
                    foreach (var s in sessions)
                    {
                        if (s.StudentId > 0 && !string.IsNullOrWhiteSpace(s.StudentName))
                        {
                            _studentNames[s.StudentId] = s.StudentName.Trim();
                            if (s.StudentId == studentId)
                                resolvedName = s.StudentName.Trim();
                        }
                    }
                }
                else
                {
                    resolvedName = await Task.Run(() => new CourseGuardDbContext("").GetUserById(studentId)?.FullName, _cts.Token);
                }

                if (!string.IsNullOrWhiteSpace(resolvedName))
                {
                    string cleanName = resolvedName.Trim();
                    _studentNames[studentId] = cleanName;
                    if (!IsDisposed && _studentCards.TryGetValue(studentId, out var card))
                    {
                        if (InvokeRequired)
                            BeginInvoke(new MethodInvoker(() => card.SetStudentName(cleanName)));
                        else
                            card.SetStudentName(cleanName);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                _nameLookupInFlight.TryRemove(studentId, out _);
            }
        }

        private void OpenStudentDetailPopup(int examId, int studentId, int attemptId, string studentName)
        {
            if (IsDisposed || _cleanedUp)
                return;

            if (_openPopups.TryGetValue(studentId, out var existing) && !existing.IsDisposed)
            {
                if (existing.WindowState == FormWindowState.Minimized)
                    existing.WindowState = FormWindowState.Normal;
                existing.Activate();
                existing.BringToFront();
                return;
            }

            string displayName = _studentNames.TryGetValue(studentId, out string? latestName) ? latestName : studentName;
            var popup = new MonitorPopupForm(0, examId, studentId, attemptId, displayName);
            popup.FormClosed += (_, _) => _openPopups.TryRemove(studentId, out _);
            _openPopups[studentId] = popup;
            popup.Show(this);
        }

        private sealed class DoubleBufferedFlowLayout : FlowLayoutPanel
        {
            public DoubleBufferedFlowLayout()
            {
                DoubleBuffered = true;
            }
        }

        private sealed class StudentMonitorCard : Panel
        {
            private readonly PictureBox _pictureBox;
            private readonly Label _lblInfo;
            private readonly int _studentId;
            private readonly int _examId;
            private readonly int _attemptId;
            private readonly Action<int, int, int, string> _onOpenDetail;
            private string _studentName;
            private Bitmap? _pendingFrame;
            private byte _pendingFrameType;
            private byte _lastFrameType;
            private int _paintScheduled;

            public StudentMonitorCard(
                int studentId,
                int examId,
                int attemptId,
                string studentName,
                Action<int, int, int, string> onOpenDetail)
            {
                _studentId = studentId;
                _examId = examId;
                _attemptId = attemptId;
                _studentName = string.IsNullOrWhiteSpace(studentName) ? $"Sinh viên #{studentId}" : studentName;
                _onOpenDetail = onOpenDetail;

                DoubleBuffered = true;
                Width = 320;
                Height = 220;
                Margin = new Padding(10);
                BackColor = MetaTheme.Colors.CardBg;
                BorderStyle = BorderStyle.FixedSingle;
                Cursor = Cursors.Hand;

                _pictureBox = new PictureBox
                {
                    Dock = DockStyle.Fill,
                    SizeMode = PictureBoxSizeMode.Zoom,
                    BackColor = Color.FromArgb(20, 22, 26),
                    Cursor = Cursors.Hand
                };
                _pictureBox.Click += (_, _) => _onOpenDetail(_examId, _studentId, _attemptId, _studentName);

                _lblInfo = new Label
                {
                    Dock = DockStyle.Bottom,
                    Height = 32,
                    Text = _studentName,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Font = MetaTheme.Fonts.BodySmBold(),
                    ForeColor = MetaTheme.Colors.TextPrimary,
                    BackColor = MetaTheme.Colors.CardBg,
                    AutoEllipsis = true,
                    Cursor = Cursors.Hand
                };
                _lblInfo.Click += (_, _) => _onOpenDetail(_examId, _studentId, _attemptId, _studentName);

                Controls.Add(_pictureBox);
                Controls.Add(_lblInfo);
            }

            public void SetStudentName(string name)
            {
                if (IsDisposed || string.IsNullOrWhiteSpace(name))
                    return;

                _studentName = name.Trim();
                ApplyStatusHeader(_lastFrameType);
            }

            public void QueueFrame(Bitmap frame, byte frameType)
            {
                if (IsDisposed)
                {
                    frame.Dispose();
                    return;
                }

                _pendingFrameType = frameType;
                Bitmap? stale = Interlocked.Exchange(ref _pendingFrame, frame);
                stale?.Dispose();

                if (Interlocked.CompareExchange(ref _paintScheduled, 1, 0) == 0)
                {
                    ScheduleUiFlush();
                }
            }

            private void ScheduleUiFlush()
            {
                if (IsDisposed || !IsHandleCreated)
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
                if (IsDisposed)
                {
                    Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
                    return;
                }

                Bitmap? next = Interlocked.Exchange(ref _pendingFrame, null);
                if (next != null)
                {
                    ApplyFrameOnUiThread(next, _pendingFrameType);
                }

                if (Volatile.Read(ref _pendingFrame) != null && Interlocked.CompareExchange(ref _paintScheduled, 1, 0) == 0)
                {
                    ScheduleUiFlush();
                }
            }

            private void ApplyFrameOnUiThread(Bitmap frame, byte frameType)
            {
                if (IsDisposed)
                {
                    frame.Dispose();
                    return;
                }

                Image? old = _pictureBox.Image;
                _pictureBox.Image = frame;
                old?.Dispose();

                _lastFrameType = frameType;
                ApplyStatusHeader(frameType);
            }

            private void ApplyStatusHeader(byte frameType)
            {
                if (frameType == 1)
                {
                    _lblInfo.BackColor = Color.FromArgb(220, 38, 38);
                    _lblInfo.ForeColor = Color.White;
                    _lblInfo.Text = $"CẢNH BÁO CHEAT - {_studentName}";
                    BackColor = Color.FromArgb(220, 38, 38);
                }
                else
                {
                    _lblInfo.BackColor = MetaTheme.Colors.CardBg;
                    _lblInfo.ForeColor = MetaTheme.Colors.TextPrimary;
                    _lblInfo.Text = _studentName;
                    BackColor = MetaTheme.Colors.CardBg;
                }
            }

            public void DisposeImage()
            {
                Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();
                _pictureBox.Image?.Dispose();
                _pictureBox.Image = null;
            }
        }
    }
}
