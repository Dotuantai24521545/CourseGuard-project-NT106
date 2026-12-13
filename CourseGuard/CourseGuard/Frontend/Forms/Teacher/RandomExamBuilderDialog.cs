using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using CourseGuard.Backend.Controllers;
using CourseGuard.Backend.Data;
using CourseGuard.Backend.Models;
using CourseGuard.Backend.Services;
using CourseGuard.Frontend.Theme;
using CourseGuard.Frontend.UserControls.Teacher;

namespace CourseGuard.Frontend.Forms.Teacher
{
    public class RandomExamBuilderDialog : ThemedDialogBase
    {
        private const string AllValue = "Tất cả";

        private readonly int _teacherId;
        private readonly int _examId;
        private readonly int _courseId;
        private readonly TeacherController _controller = new(new CourseGuardDbContext(""));
        private readonly ComboBox _chapter = new();
        private readonly DarkNumericInput _easy = new();
        private readonly DarkNumericInput _medium = new();
        private readonly DarkNumericInput _hard = new();
        private readonly DataGridView _previewGrid = new();
        private readonly Button _preview = TeacherTabChrome.SecondaryButton("Xem trước");
        private readonly Button _add = TeacherTabChrome.PrimaryButton("Thêm vào đề");
        private readonly Button _close = TeacherTabChrome.SecondaryButton("Đóng");
        private List<TeacherExamQuestionModel> _previewQuestions = new();
        private string _previewCriteriaSignature = string.Empty;
        private bool _previewLoaded;

        public bool QuestionsAdded { get; private set; }

        public RandomExamBuilderDialog(int teacherId, int examId, int courseId)
        {
            _teacherId = teacherId;
            _examId = examId;
            _courseId = courseId;
            Text = "Tạo đề ngẫu nhiên";
            Width = 960;
            Height = 620;
            BuildLayout();
            WireEvents();
            LoadChapters();
        }

        private void BuildLayout()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var criteria = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 8, RowCount = 2 };
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 68f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 124f));
            criteria.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 148f));

            _chapter.DropDownStyle = ComboBoxStyle.DropDownList;
            _easy.Value = 0;
            _medium.Value = 0;
            _hard.Value = 0;

            criteria.Controls.Add(new Label { Text = "Chương", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, 0);
            criteria.Controls.Add(_chapter, 1, 0);
            criteria.SetColumnSpan(_chapter, 3);
            criteria.Controls.Add(new Label { Text = "Dễ (Easy)", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 0, 1);
            criteria.Controls.Add(_easy, 1, 1);
            criteria.Controls.Add(new Label { Text = "TB (Medium)", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 2, 1);
            criteria.Controls.Add(_medium, 3, 1);
            criteria.Controls.Add(new Label { Text = "Khó (Hard)", Dock = DockStyle.Fill, TextAlign = System.Drawing.ContentAlignment.MiddleLeft }, 4, 1);
            criteria.Controls.Add(_hard, 5, 1);
            _preview.Dock = DockStyle.Fill;
            _add.Dock = DockStyle.Fill;
            criteria.Controls.Add(_preview, 6, 1);
            criteria.Controls.Add(_add, 7, 1);
            root.Controls.Add(criteria, 0, 0);

            TeacherTabChrome.StyleGrid(_previewGrid);
            _previewGrid.Dock = DockStyle.Fill;
            _previewGrid.ReadOnly = true;
            _previewGrid.AllowUserToAddRows = false;
            _previewGrid.Columns.Add("Id", "Id");
            _previewGrid.Columns["Id"]!.Visible = false;
            _previewGrid.Columns.Add("Difficulty", "Độ khó");
            _previewGrid.Columns.Add("Chapter", "Chương");
            _previewGrid.Columns.Add("Question", "Câu hỏi");
            _previewGrid.Columns["Question"]!.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            root.Controls.Add(_previewGrid, 0, 1);

            ContentPanel.Controls.Add(root);
            AddFooterButtons(_close);
            CancelButton = _close;
        }

        private void WireEvents()
        {
            _close.Click += (_, _) => Close();
            _preview.Click += async (_, _) => await PreviewQuestionsAsync();
            _add.Click += async (_, _) => await AddQuestionsAsync();
        }

        private void LoadChapters()
        {
            _chapter.Items.Clear();
            _chapter.Items.Add(AllValue);
            foreach (string chapter in _controller.GetQuestionBankChapters(_teacherId, _courseId))
                _chapter.Items.Add(chapter);
            _chapter.SelectedIndex = 0;
        }

        private IReadOnlyList<RandomQuestionCriteria> BuildCriteria()
        {
            string? chapter = _chapter.SelectedItem?.ToString();
            if (string.Equals(chapter, AllValue, StringComparison.OrdinalIgnoreCase))
                chapter = null;

            return new[]
            {
                new RandomQuestionCriteria { Difficulty = "EASY", Chapter = chapter, Count = Math.Max(0, _easy.Value) },
                new RandomQuestionCriteria { Difficulty = "MEDIUM", Chapter = chapter, Count = Math.Max(0, _medium.Value) },
                new RandomQuestionCriteria { Difficulty = "HARD", Chapter = chapter, Count = Math.Max(0, _hard.Value) }
            }.Where(c => c.Count > 0).ToList();
        }

        private async Task PreviewQuestionsAsync()
        {
            IReadOnlyList<RandomQuestionCriteria> criteria = BuildCriteria();
            if (criteria.Count == 0)
            {
                MetaTheme.ShowModernDialog("Vui lòng nhập số câu cần lấy.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _preview.Enabled = _add.Enabled = false;
            try
            {
                await LoadPreviewAsync(criteria);
            }
            catch (Exception)
            {
                if (!IsDisposed) MetaTheme.ShowModernDialog("Không tải được câu hỏi ngẫu nhiên. Vui lòng thử lại.");
            }
            finally
            {
                if (!IsDisposed) _preview.Enabled = _add.Enabled = true;
            }
        }

        private void BindPreview()
        {
            _previewGrid.Rows.Clear();
            foreach (TeacherExamQuestionModel question in _previewQuestions)
                _previewGrid.Rows.Add(question.Id, question.Difficulty, question.Chapter ?? string.Empty, question.QuestionText);
        }

        private async Task LoadPreviewAsync(IReadOnlyList<RandomQuestionCriteria> criteria)
        {
            var questions = await Task.Run(() => _controller.GetRandomQuestionsByCriteria(_teacherId, _courseId, criteria));
            if (IsDisposed) return;
            _previewQuestions = questions;
            _previewCriteriaSignature = CriteriaSignature(criteria);
            _previewLoaded = true;
            BindPreview();
        }

        private async System.Threading.Tasks.Task AddQuestionsAsync()
        {
            IReadOnlyList<RandomQuestionCriteria> criteria = BuildCriteria();
            if (criteria.Count == 0)
            {
                MetaTheme.ShowModernDialog("Vui lòng nhập số câu cần thêm.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _preview.Enabled = _add.Enabled = false;
            try
            {
                if (!_previewLoaded || !string.Equals(_previewCriteriaSignature, CriteriaSignature(criteria), StringComparison.Ordinal))
                    await LoadPreviewAsync(criteria);
                if (IsDisposed) return;
                if (_previewQuestions.Count == 0)
                {
                    MetaTheme.ShowModernDialog("Không tìm thấy câu hỏi phù hợp.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                List<int> previewQuestionIds = _previewQuestions.Select(q => q.Id).Where(id => id > 0).Distinct().ToList();
                int addedCount = await _controller.AddQuestionsFromBankAsync(_teacherId, _examId, _courseId, previewQuestionIds);
                if (addedCount <= 0)
                {
                    QuestionsAdded = false;
                    ShowGuardedQuestionAddFailure();
                    _add.Enabled = true;
                    return;
                }

                if (addedCount > 0)
                {
                    QuestionsAdded = true;
                    MetaTheme.ShowModernDialog($"Đã thêm {addedCount} câu hỏi ngẫu nhiên vào đề.", "Thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    Close();
                }
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                    MetaTheme.ShowModernDialog("Không thể thêm câu hỏi ngẫu nhiên. " + ex.Message, "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (!IsDisposed) _preview.Enabled = _add.Enabled = true;
            }
        }

        private static void ShowGuardedQuestionAddFailure()
        {
            MetaTheme.ShowModernDialog("Không thể thêm câu hỏi. Bài kiểm tra có thể không còn ở trạng thái nháp hoặc các câu hỏi đã có trong đề.", "Không thể thêm câu hỏi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private static string CriteriaSignature(IReadOnlyList<RandomQuestionCriteria> criteria) =>
            string.Join("|", criteria.Select(c =>
                $"{QuestionMetadataNormalizer.NormalizeDifficulty(c.Difficulty)}:{QuestionMetadataNormalizer.NormalizeChapter(c.Chapter) ?? string.Empty}:{Math.Max(0, c.Count)}"));
    }
}
