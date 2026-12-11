using CourseGuard.Frontend.Forms.Teacher;
using CourseGuard.Frontend.Theme;
using CourseGuard.Frontend.UserControls.Teacher;

namespace CourseGuard.Frontend.Forms.Classroom
{
    /// <summary>
    /// Asked before opening or joining an online class: the user picks whether the microphone and
    /// camera start on, like the lobby of a video meeting. The classroom page starts with exactly
    /// this state, so nothing goes live that the user did not choose.
    /// </summary>
    public sealed class ClassroomPreJoinDialog : ThemedDialogBase
    {
        // Remembered for the rest of the app session, so the next class starts the same way.
        private static bool _lastMicEnabled = true;
        private static bool _lastCameraEnabled = true;

        private readonly Button _cameraButton;
        private readonly Button _micButton;

        public bool MicEnabled { get; private set; }
        public bool CameraEnabled { get; private set; }

        public ClassroomPreJoinDialog(string classTitle, string joinText)
        {
            MicEnabled = _lastMicEnabled;
            CameraEnabled = _lastCameraEnabled;

            Text = "Chuẩn bị vào lớp";
            Width = 520;
            Height = 360;
            StartPosition = FormStartPosition.CenterParent;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 3,
                BackColor = AppColors.BgCard,
                Padding = new Padding(4, 8, 4, 4)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            ContentPanel.Controls.Add(layout);

            var title = new Label
            {
                AutoSize = true,
                Dock = DockStyle.Fill,
                Text = string.IsNullOrWhiteSpace(classTitle) ? "Lớp học trực tuyến" : classTitle,
                Font = new Font(AppFonts.Body.FontFamily, 12f, FontStyle.Bold),
                ForeColor = AppColors.TextPrimary,
                Padding = new Padding(0, 0, 0, 12)
            };
            layout.Controls.Add(title, 0, 0);
            layout.SetColumnSpan(title, 2);

            _cameraButton = CreateToggleButton();
            _micButton = CreateToggleButton();
            _cameraButton.Click += (_, _) => { CameraEnabled = !CameraEnabled; RenderButtons(); };
            _micButton.Click += (_, _) => { MicEnabled = !MicEnabled; RenderButtons(); };
            layout.Controls.Add(_cameraButton, 0, 1);
            layout.Controls.Add(_micButton, 1, 1);

            var hint = new Label
            {
                Dock = DockStyle.Fill,
                Text = "Bấm để bật hoặc tắt trước khi vào. Trong lớp vẫn đổi được bằng các nút bên dưới.",
                Font = AppFonts.Body,
                ForeColor = AppColors.TextSecondary,
                Padding = new Padding(0, 12, 0, 0)
            };
            layout.Controls.Add(hint, 0, 2);
            layout.SetColumnSpan(hint, 2);

            var joinButton = TeacherTabChrome.PrimaryButton(string.IsNullOrWhiteSpace(joinText) ? "Vào lớp" : joinText);
            joinButton.Click += (_, _) =>
            {
                _lastMicEnabled = MicEnabled;
                _lastCameraEnabled = CameraEnabled;
                DialogResult = DialogResult.OK;
                Close();
            };
            var cancelButton = TeacherTabChrome.SecondaryButton("Hủy");
            cancelButton.Click += (_, _) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            AddFooterButtons(cancelButton, joinButton);
            AcceptButton = joinButton;
            CancelButton = cancelButton;

            RenderButtons();
        }

        /// <summary>
        /// Shows the lobby and returns false when the user cancels. Only this small dialog is modal;
        /// the classroom itself still opens as its own window.
        /// </summary>
        public static bool TryAsk(IWin32Window? owner, string classTitle, string joinText, out bool cameraOn, out bool micOn)
        {
            using var dialog = new ClassroomPreJoinDialog(classTitle, joinText);
            bool accepted = (owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == DialogResult.OK;
            cameraOn = accepted && dialog.CameraEnabled;
            micOn = accepted && dialog.MicEnabled;
            return accepted;
        }

        private static Button CreateToggleButton()
        {
            var button = new Button
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(6),
                FlatStyle = FlatStyle.Flat,
                Font = new Font(AppFonts.Body.FontFamily, 11f, FontStyle.Bold),
                ForeColor = Color.White,
                Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderSize = 0;
            return button;
        }

        private void RenderButtons()
        {
            _cameraButton.Text = CameraEnabled ? "📷  Camera: Bật" : "📷  Camera: Tắt";
            _cameraButton.BackColor = CameraEnabled ? AppColors.AccentBlue : AppColors.Danger;
            _micButton.Text = MicEnabled ? "🎤  Micro: Bật" : "🎤  Micro: Tắt";
            _micButton.BackColor = MicEnabled ? AppColors.AccentBlue : AppColors.Danger;
        }
    }
}
