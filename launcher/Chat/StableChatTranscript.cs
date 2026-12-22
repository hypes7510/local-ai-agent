using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed class StableChatTranscript : RichTextBox
    {
        private const int WmSetFocus = 0x0007;
        private const int WmSetRedraw = 0x000B;
        private const int WmShowWindow = 0x0018;
        private const int WmKeyDown = 0x0100;
        private const int WmVerticalScroll = 0x0115;
        private const int WmMouseWheel = 0x020A;
        private const int EmLineScroll = 0x00B6;
        private const int EmFirstVisibleLine = 0x00CE;
        private const int EmGetScrollPosition = 0x04DD;
        private const int EmSetScrollPosition = 0x04DE;
        private const int ScrollVertical = 1;
        private const int ScrollBottom = 7;
        private const uint ScrollRangePagePosition = 0x0007;
        private const uint RedrawClientAndFrame = 0x0401;

        private bool editingView;
        private bool lastReportedAtEnd = true;
        private Viewport? hiddenViewport;

        public event EventHandler ViewChanged;

        public bool IsAtEnd
        {
            get
            {
                ScrollInfo scrollbar;
                if (!IsHandleCreated || !TryGetScrollInfo(Handle, out scrollbar)) return true;
                long final = Math.Max(scrollbar.Minimum, scrollbar.Maximum - Math.Max(0L, (long)scrollbar.Page - 1));
                return final - scrollbar.Position <= 2;
            }
        }

        public void AppendFormatted(string text, Font font, Color color)
        {
            ReplaceFormatted(TextLength, 0, text, font, color);
        }

        public int ReplaceFormatted(int start, int length, string text, Font font, Color color)
        {
            if (String.IsNullOrEmpty(text) && length == 0) return 0;
            var window = IsHandleCreated ? Handle : IntPtr.Zero;
            int selectionStart = SelectionStart;
            int selectionEnd = selectionStart + SelectionLength;
            int previousLength = TextLength;
            bool follow = start == previousLength && selectionEnd == selectionStart && IsAtEnd;
            Viewport viewport = !follow && window != IntPtr.Zero ? CaptureViewport(window) : default(Viewport);

            bool suspendPaint = window != IntPtr.Zero && Visible && IsWindowVisible(window);
            editingView = true;
            if (suspendPaint) SendMessage(window, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
            try
            {
                Select(start, length);
                SelectedText = text;
                int inserted = TextLength - previousLength + length;
                Select(start, inserted);
                SelectionFont = font;
                SelectionColor = color;
                if (!follow)
                {
                    int newStart = RemapPosition(selectionStart, start, length, inserted);
                    int newEnd = RemapPosition(selectionEnd, start, length, inserted);
                    Select(newStart, newEnd - newStart);
                }
            }
            finally
            {
                bool sameWindow = window != IntPtr.Zero && IsHandleCreated && Handle == window;
                if (suspendPaint && sameWindow) SendMessage(window, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
                if (follow) ScrollToEnd();
                else if (sameWindow) RestoreViewport(window, viewport);
                if (suspendPaint && sameWindow) RedrawWindow(window, IntPtr.Zero, IntPtr.Zero, RedrawClientAndFrame);
                editingView = false;
                ReportViewChange();
            }
            return TextLength - previousLength + length;
        }

        private static int RemapPosition(int position, int start, int length, int inserted)
        {
            if (position <= start) return position;
            if (position >= start + length) return position + inserted - length;
            return start + Math.Min(position - start, inserted);
        }

        public void GoToEnd()
        {
            hiddenViewport = null;
            editingView = true;
            try { ScrollToEnd(); }
            finally
            {
                editingView = false;
                ReportViewChange();
            }
        }

        private void ScrollToEnd()
        {
            Select(TextLength, 0);
            ScrollToCaret();
            if (IsHandleCreated) SendMessage(Handle, WmVerticalScroll, new IntPtr(ScrollBottom), IntPtr.Zero);
        }

        private void ReportViewChange()
        {
            if (editingView || IsDisposed || Disposing) return;
            bool atEnd = IsAtEnd;
            if (atEnd == lastReportedAtEnd) return;
            lastReportedAtEnd = atEnd;
            var handler = ViewChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        protected override void WndProc(ref Message message)
        {
            bool gainingFocus = message.Msg == WmSetFocus || (message.Msg == WmShowWindow && message.WParam != IntPtr.Zero);
            if (gainingFocus && !editingView && IsHandleCreated && !IsAtEnd)
            {
                // Rich Edit can pull an off-screen caret into view when the tab is selected.
                IntPtr window = message.HWnd;
                Viewport viewport = CaptureViewport(window);
                editingView = true;
                try
                {
                    base.WndProc(ref message);
                    if (IsHandleCreated && Handle == window) RestoreViewport(window, viewport);
                }
                finally { editingView = false; }
                ReportViewChange();
                return;
            }
            base.WndProc(ref message);
            if (message.Msg == WmVerticalScroll || message.Msg == WmMouseWheel || message.Msg == WmKeyDown)
                ReportViewChange();
        }

        protected override void OnVScroll(EventArgs eventArgs)
        {
            base.OnVScroll(eventArgs);
            ReportViewChange();
        }

        protected override void OnResize(EventArgs eventArgs)
        {
            base.OnResize(eventArgs);
            ReportViewChange();
        }

        protected override void OnVisibleChanged(EventArgs eventArgs)
        {
            if (IsHandleCreated && !Visible)
                hiddenViewport = IsAtEnd ? (Viewport?)null : CaptureViewport(Handle);
            base.OnVisibleChanged(eventArgs);
            if (!IsHandleCreated || !Visible || !hiddenViewport.HasValue) return;

            // Tab selection can move focus and scroll to the caret after showing the child.
            BeginInvoke((MethodInvoker)delegate
            {
                if (!IsHandleCreated || !Visible || !hiddenViewport.HasValue || IsDisposed || Disposing) return;
                Viewport viewport = hiddenViewport.Value;
                hiddenViewport = null;
                editingView = true;
                try { RestoreViewport(Handle, viewport); }
                finally { editingView = false; }
                ReportViewChange();
            });
        }

        private static int FirstVisibleLine(IntPtr window)
        {
            return SendMessage(window, EmFirstVisibleLine, IntPtr.Zero, IntPtr.Zero).ToInt32();
        }

        private static Viewport CaptureViewport(IntPtr window)
        {
            var viewport = new Viewport { FirstLine = FirstVisibleLine(window) };
            ScrollInfo scrollbar;
            // Rich Edit scales the position down when its range reaches 16 bits.
            // At that point only line indices describe this viewport reliably.
            viewport.HasPixels = !TryGetScrollInfo(window, out scrollbar) || scrollbar.Maximum < UInt16.MaxValue;
            if (viewport.HasPixels) SendPointMessage(window, EmGetScrollPosition, IntPtr.Zero, ref viewport.Point);
            return viewport;
        }

        private static void RestoreViewport(IntPtr window, Viewport viewport)
        {
            if (viewport.HasPixels) SendPointMessage(window, EmSetScrollPosition, IntPtr.Zero, ref viewport.Point);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int lineOffset = viewport.FirstLine - FirstVisibleLine(window);
                if (lineOffset == 0) break;
                SendMessage(window, EmLineScroll, IntPtr.Zero, new IntPtr(lineOffset));
            }
        }

        private struct Viewport
        {
            public int FirstLine;
            public bool HasPixels;
            public ScrollPoint Point;
        }

        private static bool TryGetScrollInfo(IntPtr window, out ScrollInfo info)
        {
            info = new ScrollInfo { Size = (uint)Marshal.SizeOf(typeof(ScrollInfo)), Mask = ScrollRangePagePosition };
            return GetScrollInfo(window, ScrollVertical, ref info);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ScrollPoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ScrollInfo
        {
            public uint Size, Mask;
            public int Minimum, Maximum;
            public uint Page;
            public int Position, TrackPosition;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
        private static extern IntPtr SendPointMessage(IntPtr window, int message, IntPtr wParam, ref ScrollPoint point);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetScrollInfo(IntPtr window, int scrollBar, ref ScrollInfo info);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RedrawWindow(IntPtr window, IntPtr rectangle, IntPtr region, uint flags);
    }
}
