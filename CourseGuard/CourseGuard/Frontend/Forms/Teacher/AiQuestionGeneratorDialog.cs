using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using CourseGuard.Backend.Controllers;
using CourseGuard.Backend.Data;
using CourseGuard.Backend.Models;
using CourseGuard.Backend.Services;
using CourseGuard.Frontend.Theme;
using CourseGuard.Frontend.UserControls.Teacher;

namespace CourseGuard.Frontend.Forms.Teacher
{
    public class AiQuestionGeneratorDialog : ThemedDialogBase
    {
        private readonly int _teacherId;
        private readonly int _examId;
        private readonly int _courseId;
        private readonly TeacherController _controller = new(new CourseGuardDbContext(""));
        private readonly AiQuestionGeneratorService _aiService = new();

        private readonly TextBox _txtTopic = new() { Multiline = true, ScrollBars = ScrollBars.Vertical };
        private readonly NumericUpDown _numEasy = new() { Minimum = 0, Maximum = 20, Value = 3 };
        private readonly NumericUpDown _numMedium = new() { Minimum = 0, Maximum = 20, Value = 2 };
        private readonly NumericUpDown _numHard = new() { Minimum = 0, Maximum = 20, Value = 1 };
        private readonly Button _btnOpenFile = TeacherTabChrome.SecondaryButton("Chọn file (.txt)");
        private readonly Button _btnGenerate = TeacherTabChrome.PrimaryButton("Sinh câu hỏi AI");
        private readonly Button _btnSaveSelected = TeacherTabChrome.PrimaryButton("Thêm câu đã chọn");
        private readonly Button _btnClose = TeacherTabChrome.SecondaryButton("Đóng");
        private readonly Label _lblStatus = new() { AutoSize = true, ForeColor = AppColors.TextSecondary };
        private readonly Label _lblQuestionCount = new() { AutoSize = true, Margin = new Padding(10, 9, 0, 0) };
        private readonly DataGridView _grid = new();
        private readonly List<AiGeneratedQuestion> _generatedQuestions = new();
        private CancellationTokenSource? _generation;

        public bool QuestionsAdded { get; private set; }

        public AiQuestionGeneratorDialog(int teacherId, int examId, int courseId)
        {
            _teacherId = teacherId;
            _examId = examId;
            _courseId = courseId;
            Text = "Tạo câu hỏi bằng AI";
            Width = 1000;
            Height = 680;
            BuildLayout();
            WireEvents();
        }

        protected override void OnShown(EventArgs e)
        {
            var workArea = Rectangle.Inflate(Screen.FromControl(Owner ?? this).WorkingArea, -8, -8);
            int width = Math.Min(Width, workArea.Width);
            int height = Math.Min(Height, workArea.Height);
            SetBounds(
                Math.Clamp(Left, workArea.Left, workArea.Right - width),
                Math.Clamp(Top, workArea.Top, workArea.Bottom - height),
                width,
                height);
            base.OnShown(e);
            EnsureCheckBoxGridEditable();
        }

        private void BuildLayout()
        {
            var mainLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(0)
            };
            var inputRow = new RowStyle(SizeType.Absolute, 278);
            mainLayout.RowStyles.Add(inputRow);
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            mainLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            mainLayout.SizeChanged += (_, _) =>
                inputRow.Height = Math.Clamp(mainLayout.ClientSize.Height - 142, 150, 278);

            // Top Panel (Inputs & Controls)
            var topGroup = new GroupBox
            {
                Text = "Cấu hình đầu vào AI",
                Dock = DockStyle.Fill,
                ForeColor = AppColors.TextPrimary,
                Font = AppFonts.Semibold(10)
            };
            var topGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                Padding = new Padding(8)
            };
            topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
            topGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
            topGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            topGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, TeacherCourseDialog.DefaultInputRowHeight));

            _txtTopic.Dock = DockStyle.Fill;
            _txtTopic.MaxLength = AiQuestionGeneratorService.MaxQuestionTopicLength;
            _txtTopic.PlaceholderText = "Dán nội dung bài giảng, tóm tắt giáo trình hoặc chủ đề kiến thức tại đây...";
            topGrid.Controls.Add(_txtTopic, 0, 0);

            var optionsPanel = new FlowLayoutPanel
            {
                Name = "DifficultyOptions",
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                AutoScroll = true,
                WrapContents = false,
                Padding = new Padding(6, 0, 6, 0),
                AccessibleName = "Số câu theo độ khó"
            };
            optionsPanel.Controls.Add(new Label { Text = "Nhận biết (Easy)", AutoSize = true, Font = AppFonts.Body });
            optionsPanel.Controls.Add(_numEasy);
            optionsPanel.Controls.Add(new Label { Text = "Thông hiểu (Medium)", AutoSize = true, Font = AppFonts.Body });
            optionsPanel.Controls.Add(_numMedium);
            optionsPanel.Controls.Add(new Label { Text = "Vận dụng (Hard)", AutoSize = true, Font = AppFonts.Body });
            optionsPanel.Controls.Add(_numHard);
            topGrid.Controls.Add(optionsPanel, 1, 0);

            var actionFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoScroll = true
            };
            actionFlow.Controls.Add(_btnOpenFile);
            actionFlow.Controls.Add(_btnGenerate);
            actionFlow.Controls.Add(_lblQuestionCount);
            topGrid.Controls.Add(actionFlow, 0, 1);
            topGrid.SetColumnSpan(actionFlow, 2);

            topGroup.Controls.Add(topGrid);
            mainLayout.Controls.Add(topGroup, 0, 0);

            // Middle Grid (Results)
            _grid.Tag = "editable";
            TeacherTabChrome.StyleGrid(_grid);
            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = false;
            SetupGridColumns();
            EnsureCheckBoxGridEditable();
            mainLayout.Controls.Add(_grid, 0, 1);

            // Bottom Status
            mainLayout.Controls.Add(_lblStatus, 0, 2);

            ContentPanel.Controls.Add(mainLayout);
            AddFooterButtons(_btnClose, _btnSaveSelected);
            CancelButton = _btnClose;
        }

        private void SetupGridColumns()
        {
            _grid.Columns.Clear();
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Select", HeaderText = "Chọn", Width = 60, ReadOnly = false, SortMode = DataGridViewColumnSortMode.NotSortable });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Content", HeaderText = "Câu hỏi AI sinh ra", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, ReadOnly = false, SortMode = DataGridViewColumnSortMode.NotSortable });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Options", HeaderText = "Các lựa chọn A/B/C/D", Width = 260, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Correct", HeaderText = "Độ khó / Đáp án", Width = 130, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable });
            EnsureCheckBoxGridEditable();
        }

        private void EnsureCheckBoxGridEditable()
        {
            _grid.ReadOnly = false;
            _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
            _grid.EditMode = DataGridViewEditMode.EditOnEnter;
            if (_grid.Columns["Select"] is { } selectCol)
                selectCol.ReadOnly = false;
            if (_grid.Columns["Content"] is { } contentCol)
                contentCol.ReadOnly = false;
        }

        private void WireEvents()
        {
            DashboardGridStyler.WireCheckBoxCell(_grid);
            FormClosed += (_, _) => _generation?.Cancel();
            _numEasy.ValueChanged += (_, _) => UpdateQuestionCount();
            _numMedium.ValueChanged += (_, _) => UpdateQuestionCount();
            _numHard.ValueChanged += (_, _) => UpdateQuestionCount();
            UpdateQuestionCount();
            _btnClose.Click += (_, _) => Close();
            _btnOpenFile.Click += OpenFile_Click;
            _btnGenerate.Click += async (_, _) => await GenerateAiQuestionsAsync();
            _btnSaveSelected.Click += async (_, _) => await SaveSelectedQuestionsAsync();
        }

        private void UpdateQuestionCount()
        {
            int total = (int)(_numEasy.Value + _numMedium.Value + _numHard.Value);
            _lblQuestionCount.Text = $"Tổng {total}/{AiQuestionGeneratorService.MaxQuestionCount} câu";
        }

        private void OpenFile_Click(object? sender, EventArgs e)
        {
            using var ofd = new OpenFileDialog { Filter = "Text Files (*.txt)|*.txt|All Files (*.*)|*.*" };
            if (ofd.ShowDialog() == DialogResult.OK)
            {
                try
                {
                    _txtTopic.Text = File.ReadAllText(ofd.FileName);
                    _lblStatus.Text = $"Đã tải file thành công: {Path.GetFileName(ofd.FileName)}";
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Lỗi đọc file: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private async Task GenerateAiQuestionsAsync()
        {
            string topic = _txtTopic.Text.Trim();
            if (string.IsNullOrWhiteSpace(topic))
            {
                MessageBox.Show("Vui lòng nhập hoặc chọn file nội dung kiến thức trước khi sinh câu hỏi.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            int easy = (int)_numEasy.Value;
            int medium = (int)_numMedium.Value;
            int hard = (int)_numHard.Value;
            if (easy + medium + hard <= 0)
            {
                MessageBox.Show(this, "Vui lòng chọn ít nhất 1 câu hỏi.", "Số lượng câu hỏi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (easy + medium + hard > AiQuestionGeneratorService.MaxQuestionCount)
            {
                MessageBox.Show(this, $"Chọn tối đa {AiQuestionGeneratorService.MaxQuestionCount} câu hỏi mỗi lần.",
                    "Số lượng câu hỏi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            using var generation = new CancellationTokenSource();
            _generation = generation;
            _btnGenerate.Enabled = false;
            _lblStatus.Text = $"Đang tạo {easy + medium + hard} câu hỏi...";
            _generatedQuestions.Clear();
            _grid.Rows.Clear();

            try
            {
                var result = await _aiService.GenerateQuestionsAsync(topic, easy, medium, hard, generation.Token);
                if (IsDisposed)
                    return;

                if (result.Count == 0)
                {
                    _lblStatus.Text = "AI không trả về câu hỏi hợp lệ. Vui lòng thử lại hoặc rút gọn nội dung.";
                    MessageBox.Show("Khởi tạo thất bại. Vui lòng kiểm tra kết nối mạng hoặc thử lại.", "Lỗi AI", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                _generatedQuestions.AddRange(result);
                _grid.SuspendLayout();
                try
                {
                    foreach (var q in _generatedQuestions)
                    {
                        string optionsStr = $"A. {q.OptionA} | B. {q.OptionB} | C. {q.OptionC} | D. {q.OptionD}";
                        string infoStr = $"[{q.Level}] - Đáp án {q.CorrectOption}";
                        int rowIndex = _grid.Rows.Add(true, q.Content, optionsStr, infoStr);
                        _grid.Rows[rowIndex].Tag = q;
                        _grid.Rows[rowIndex].Cells["Correct"].ToolTipText = q.Explanation;
                    }
                }
                finally
                {
                    _grid.ResumeLayout(false);
                }

                _lblStatus.Text = $"Đã tạo {result.Count} câu hỏi. Bạn có thể kiểm tra trước khi thêm vào đề.";
            }
            catch (OperationCanceledException) when (generation.IsCancellationRequested)
            {
                // The dialog closed while the server was still generating questions.
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    _lblStatus.Text = "Lỗi thực thi sinh câu hỏi AI.";
                    MessageBox.Show(this, ex.Message, "Tạo câu hỏi AI", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            finally
            {
                _generation = null;
                if (!IsDisposed && !_btnGenerate.IsDisposed)
                {
                    _btnGenerate.Enabled = true;
                }
            }
        }

        private async Task SaveSelectedQuestionsAsync()
        {
            if (IsDisposed)
                return;

            _grid.EndEdit();
            var selectedList = new List<TeacherExamQuestionModel>();
            for (int i = 0; i < _grid.Rows.Count; i++)
            {
                var row = _grid.Rows[i];
                bool isChecked = Convert.ToBoolean(row.Cells["Select"].Value ?? false);
                var q = row.Tag as AiGeneratedQuestion ?? (i < _generatedQuestions.Count ? _generatedQuestions[i] : null);
                if (isChecked && q != null)
                {
                    string editedContent = row.Cells["Content"].Value?.ToString()?.Trim() ?? string.Empty;
                    string questionText = string.IsNullOrWhiteSpace(editedContent) ? q.Content : editedContent;
                    selectedList.Add(new TeacherExamQuestionModel
                    {
                        ExamId = _examId,
                        QuestionText = questionText,
                        OptionA = q.OptionA,
                        OptionB = q.OptionB,
                        OptionC = q.OptionC,
                        OptionD = q.OptionD,
                        CorrectOption = q.CorrectOption,
                        Difficulty = q.Level,
                        Points = 1.0m,
                        QuestionType = "MULTIPLE_CHOICE",
                        Chapter = "AI Generated"
                    });
                }
            }

            if (selectedList.Count == 0)
            {
                MessageBox.Show("Vui lòng tích chọn ít nhất một câu hỏi để lưu.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _btnSaveSelected.Enabled = false;
            try
            {
                int added = await _controller.ImportQuestionsToExamAsync(_teacherId, _examId, _courseId, selectedList);
                if (IsDisposed)
                    return;

                if (added <= 0)
                {
                    QuestionsAdded = false;
                    MessageBox.Show("Không thể lưu câu hỏi AI. Bài kiểm tra có thể không còn ở trạng thái nháp hoặc không thuộc khóa học đã chọn.", "Không thể lưu câu hỏi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                QuestionsAdded = true;
                MessageBox.Show($"Đã lưu thành công {added} câu hỏi AI vào bài thi!", "Thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    MessageBox.Show($"Lỗi lưu câu hỏi: {ex.Message}", "Lỗi CSDL", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            finally
            {
                if (!IsDisposed && !_btnSaveSelected.IsDisposed)
                {
                    _btnSaveSelected.Enabled = true;
                }
            }
        }
    }
}
