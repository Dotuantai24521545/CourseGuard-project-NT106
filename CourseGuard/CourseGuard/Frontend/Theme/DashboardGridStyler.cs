using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace CourseGuard.Frontend.Theme
{
    internal static class DashboardGridStyler
    {
        private static readonly PropertyInfo? DoubleBufferedProperty =
            typeof(DataGridView).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);

        public static void Apply(DataGridView grid)
        {
            grid.SuspendLayout();
            try
            {
                DoubleBufferedProperty?.SetValue(grid, true);
                bool hasCheckBoxColumn = grid.Columns.Cast<DataGridViewColumn>().Any(c => c is DataGridViewCheckBoxColumn);
                bool preserveEditable = hasCheckBoxColumn || Equals(grid.Tag, "editable");

                Color headerBg = ColorTranslator.FromHtml("#EEF2F7");
                Color altRow = ColorTranslator.FromHtml("#F8FAFC");

                grid.BackgroundColor = AppColors.BgCard;
                grid.BorderStyle = BorderStyle.None;
                grid.GridColor = Color.FromArgb(226, 232, 240);
                grid.EnableHeadersVisualStyles = false;
                grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
                grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
                grid.RowHeadersVisible = false;
                grid.AllowUserToAddRows = false;
                grid.AllowUserToDeleteRows = false;
                grid.AllowUserToResizeRows = false;
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

                if (!preserveEditable)
                {
                    grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                    grid.MultiSelect = false;
                    grid.ReadOnly = true;
                }
                else
                {
                    var nonCheckboxReadOnlyCols = grid.Columns.Cast<DataGridViewColumn>()
                        .Where(c => c is not DataGridViewCheckBoxColumn && c.ReadOnly)
                        .ToList();
                    grid.ReadOnly = false;
                    foreach (DataGridViewColumn readOnlyCol in nonCheckboxReadOnlyCols)
                        readOnlyCol.ReadOnly = true;
                    foreach (DataGridViewCheckBoxColumn checkCol in grid.Columns.OfType<DataGridViewCheckBoxColumn>())
                        checkCol.ReadOnly = false;
                }

            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            grid.ColumnHeadersHeight = 44;
            grid.RowTemplate.Height = 40;

            grid.DefaultCellStyle.BackColor = AppColors.BgCard;
            grid.DefaultCellStyle.ForeColor = AppColors.TextPrimary;
            grid.DefaultCellStyle.SelectionBackColor = AppColors.AccentBlue;
            grid.DefaultCellStyle.SelectionForeColor = Color.White;
            grid.DefaultCellStyle.Font = AppFonts.Body;
            grid.DefaultCellStyle.Padding = new Padding(10, 2, 10, 2);

            grid.AlternatingRowsDefaultCellStyle.BackColor = altRow;
            grid.AlternatingRowsDefaultCellStyle.ForeColor = AppColors.TextPrimary;
            grid.AlternatingRowsDefaultCellStyle.SelectionBackColor = AppColors.AccentBlue;
            grid.AlternatingRowsDefaultCellStyle.SelectionForeColor = Color.White;

            grid.RowsDefaultCellStyle.BackColor = AppColors.BgCard;
            grid.RowsDefaultCellStyle.ForeColor = AppColors.TextPrimary;
            grid.RowsDefaultCellStyle.SelectionBackColor = AppColors.AccentBlue;
            grid.RowsDefaultCellStyle.SelectionForeColor = Color.White;

            grid.ColumnHeadersDefaultCellStyle.BackColor = headerBg;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = AppColors.TextPrimary;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = headerBg;
            grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = AppColors.TextPrimary;
            grid.ColumnHeadersDefaultCellStyle.Font = AppFonts.Semibold(9f);
            grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
            grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(10, 0, 10, 0);

            grid.RowHeadersDefaultCellStyle.BackColor = headerBg;
            grid.RowHeadersDefaultCellStyle.ForeColor = AppColors.TextSecondary;
            grid.RowHeadersDefaultCellStyle.SelectionBackColor = headerBg;
            grid.RowHeadersDefaultCellStyle.SelectionForeColor = AppColors.TextPrimary;
            grid.Invalidate();
            }
            finally
            {
                grid.ResumeLayout(false);
            }
        }

        public static void WireCheckBoxCell(DataGridView grid, string columnName = "Select")
        {
            grid.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (grid.IsCurrentCellDirty && grid.CurrentCell is DataGridViewCheckBoxCell)
                    grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            grid.CellContentClick += (_, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex >= 0 && grid.Columns[e.ColumnIndex].Name == columnName)
                    grid.EndEdit();
            };
            grid.CellClick += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0 || grid.Columns[e.ColumnIndex].Name != columnName)
                    return;
                if (grid.Rows[e.RowIndex].Cells[e.ColumnIndex] is not DataGridViewCheckBoxCell checkCell || checkCell.ReadOnly)
                    return;

                Rectangle cellBounds = grid.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
                Rectangle glyphBounds = checkCell.GetContentBounds(e.RowIndex);
                glyphBounds.Offset(cellBounds.Location);
                Point cursor = grid.PointToClient(Cursor.Position);
                if (glyphBounds.Contains(cursor))
                    return;

                grid.EndEdit();
                bool current = checkCell.Value is bool b && b;
                checkCell.Value = !current;
                grid.RefreshEdit();
            };
        }
    }
}
