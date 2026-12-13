using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace CourseGuard.Frontend.Theme
{
    public static class MouseWheelScrollHelper
    {
        private static readonly ConditionalWeakTable<Control, ScrollableControl> HookedControls = new();

        public static void Enable(ScrollableControl? container)
        {
            if (container == null || container.IsDisposed)
                return;

            container.AutoScroll = true;
            AttachRecursive(container, container);
        }

        public static bool ScrollByDelta(ScrollableControl? container, int delta)
        {
            if (container == null || container.IsDisposed || !container.AutoScroll || delta == 0)
                return false;

            int contentHeight = Math.Max(
                container.AutoScrollMinSize.Height,
                container.DisplayRectangle.Height);
            int maxFromContent = Math.Max(0, contentHeight - container.ClientSize.Height);
            int maxFromBar = container.VerticalScroll.Visible
                ? Math.Max(0, container.VerticalScroll.Maximum - Math.Max(1, container.VerticalScroll.LargeChange) + 1)
                : 0;
            int maxScroll = Math.Max(maxFromBar, maxFromContent);
            if (maxScroll <= 0)
                return false;

            int currentY = Math.Max(0, -container.AutoScrollPosition.Y);
            if (currentY == 0 && container.VerticalScroll.Value > 0)
                currentY = container.VerticalScroll.Value;

            int step = Math.Max(36, Math.Abs(delta) / 2);
            int targetY = Math.Clamp(currentY + (delta > 0 ? -step : step), 0, maxScroll);
            if (targetY == currentY)
                return false;

            container.AutoScrollPosition = new Point(Math.Max(0, -container.AutoScrollPosition.X), targetY);
            return true;
        }

        private static void AttachRecursive(Control control, ScrollableControl container)
        {
            if (ShouldSkipControl(control))
                return;

            if (!HookedControls.TryGetValue(control, out _))
            {
                HookedControls.Add(control, container);
                control.MouseWheel += (_, e) =>
                {
                    if (ShouldSkipControl(control))
                        return;
                    if (ScrollByDelta(container, e.Delta) && e is HandledMouseEventArgs handled)
                        handled.Handled = true;
                };
                control.ControlAdded += (_, e) =>
                {
                    if (e.Control != null && !container.IsDisposed)
                        AttachRecursive(e.Control, container);
                };
            }

            foreach (Control child in control.Controls)
                AttachRecursive(child, container);
        }

        private static bool ShouldSkipControl(Control control)
        {
            if (control is DataGridView or ComboBox or ListBox or RichTextBox or NumericUpDown)
                return true;

            if (control is TextBox tb && tb.Multiline && tb.ScrollBars != ScrollBars.None)
                return true;

            return false;
        }
    }
}
