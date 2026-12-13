using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace CourseGuard.Backend.Services.Monitoring
{
    public sealed class StudentScreenStreamClient : IDisposable
    {
        private static readonly ImageCodecInfo? s_jpegEncoder =
            Array.Find(ImageCodecInfo.GetImageEncoders(), e => e.MimeType == "image/jpeg");

        private readonly int _examId;
        private readonly int _studentId;
        private readonly int _attemptId;
        private readonly string _relayUri;
        private readonly ScreenMonitorConnectionLossTracker _connectionLossTracker;
        private ClientWebSocket? _ws;
        private volatile int _streamIntervalMs = 2500;
        private volatile bool _pendingWarning;

        public event EventHandler<ScreenMonitorConnectionLostEventArgs>? ConnectionLostThresholdReached;

        public StudentScreenStreamClient(
            int examId,
            int studentId,
            int attemptId = 0,
            string host = "ws://localhost:8080/relay",
            TimeSpan? connectionLossThreshold = null)
        {
            _examId = examId;
            _studentId = studentId;
            _attemptId = attemptId;

            if (!host.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                !host.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                _relayUri = $"ws://{host}:{ScreenStreamProtocol.DefaultPort}/relay";
            }
            else
            {
                _relayUri = host;
            }

            _connectionLossTracker = new ScreenMonitorConnectionLossTracker(
                connectionLossThreshold ?? ScreenMonitorConnectionLossTracker.DefaultThreshold,
                () => DateTimeOffset.UtcNow);
        }

        public static bool IsCameraAvailable() => true;

        public void SendWarning()
        {
            _pendingWarning = true;
        }

        private async Task ReceiveCommandsAsync(CancellationToken cancellationToken)
        {
            var buffer = new byte[1024];
            while (_ws != null && _ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
                    {
                        string message = System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count);
                        if (message.StartsWith("RATE:", StringComparison.OrdinalIgnoreCase))
                        {
                            string rateStr = message.Substring(5);
                            if (int.TryParse(rateStr, out int rate) && rate >= 300)
                            {
                                _streamIntervalMs = rate;
                            }
                        }
                    }
                }
                catch
                {
                    break;
                }
            }
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    _ws?.Dispose();
                    _ws = new ClientWebSocket();

                    string connectionUrl = $"{_relayUri}?role=student&examId={_examId}&studentId={_studentId}&attemptId={_attemptId}";
                    if (CourseGuard.Backend.Services.ServerApiClient.Enabled)
                        await CourseGuard.Backend.Services.ServerApiClient.ConnectMonitorAsync(_ws, _examId, _attemptId, cancellationToken);
                    else
                        await _ws.ConnectAsync(new Uri(connectionUrl), cancellationToken);
                    _connectionLossTracker.ObserveConnected();

                    var receiveTask = ReceiveCommandsAsync(cancellationToken);

                    while (_ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                    {
                        byte frameType = 0;
                        if (_pendingWarning)
                        {
                            frameType = 1;
                            _pendingWarning = false;
                        }

                        byte[] jpeg = CaptureScreenJpeg();
                        byte[] header = ScreenStreamProtocol.BuildHeader(
                            frameType,
                            _examId,
                            _studentId,
                            _attemptId,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            jpeg.Length);

                        byte[] packet = new byte[header.Length + jpeg.Length];
                        Buffer.BlockCopy(header, 0, packet, 0, header.Length);
                        Buffer.BlockCopy(jpeg, 0, packet, header.Length, jpeg.Length);

                        await _ws.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true, cancellationToken);
                        await Task.Delay(_streamIntervalMs, cancellationToken);
                    }
                }
                catch
                {
                    // Monitoring must never interrupt the student's exam flow.
                    if (cancellationToken.IsCancellationRequested) break;
                    if (_connectionLossTracker.ObserveDisconnected())
                    {
                        ConnectionLostThresholdReached?.Invoke(
                            this,
                            new ScreenMonitorConnectionLostEventArgs(
                                _examId,
                                _studentId,
                                _attemptId,
                                _connectionLossTracker.CurrentDisconnectedFor));
                    }
                    try { await Task.Delay(2000, cancellationToken); } catch { }
                }
            }
        }

        private byte[] CaptureScreenJpeg()
        {
            Rectangle bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1280, 720);
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                bounds = new Rectangle(0, 0, 1280, 720);
            }

            bool detailMode = _streamIntervalMs <= 1500;
            int maxWidth = detailMode ? 1024 : 800;
            int maxHeight = detailMode ? 576 : 450;

            using var raw = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            bool captured = false;
            try
            {
                using Graphics g = Graphics.FromImage(raw);
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                captured = true;
            }
            catch
            {
                captured = false;
            }

            using Bitmap outputBitmap = captured
                ? ResizeFrame(raw, maxWidth, maxHeight)
                : CreateFallbackFrame(maxWidth, maxHeight);

            using var output = new MemoryStream();
            if (s_jpegEncoder == null)
            {
                outputBitmap.Save(output, ImageFormat.Jpeg);
            }
            else
            {
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, detailMode ? 55L : 48L);
                outputBitmap.Save(output, s_jpegEncoder, parameters);
            }
            return output.ToArray();
        }

        private static Bitmap CreateFallbackFrame(int width, int height)
        {
            var bmp = new Bitmap(Math.Max(320, width / 2), Math.Max(180, height / 2), PixelFormat.Format24bppRgb);
            using Graphics g = Graphics.FromImage(bmp);
            g.Clear(Color.FromArgb(24, 24, 27));
            using var font = new Font("Segoe UI", 12F, FontStyle.Regular);
            using var brush = new SolidBrush(Color.White);
            g.DrawString("Không thể đọc khung hình màn hình", font, brush, new PointF(16F, 16F));
            return bmp;
        }

        private static Bitmap ResizeFrame(Bitmap source, int maxWidth, int maxHeight)
        {
            double scale = Math.Min((double)maxWidth / source.Width, (double)maxHeight / source.Height);
            if (scale >= 1)
            {
                return (Bitmap)source.Clone();
            }

            int width = Math.Max(1, (int)Math.Round(source.Width * scale));
            int height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var resized = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            using Graphics graphics = Graphics.FromImage(resized);
            graphics.InterpolationMode = InterpolationMode.Bilinear;
            graphics.DrawImage(source, 0, 0, width, height);
            return resized;
        }

        public void Dispose()
        {
            _ws?.Dispose();
        }
    }
}
