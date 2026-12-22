using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private enum VisualCue { Approval, Complete, Error }

        private Icon appIcon;
        private bool soundsEnabled;
        private SoundPlayer activeCue;
        private readonly Dictionary<VisualCue, SoundPlayer> cuePlayers = new Dictionary<VisualCue, SoundPlayer>();

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private string SoundPreferencePath { get { return Path.Combine(root, "chat-sounds.txt"); } }

        private void InitializeVisuals()
        {
            using (var iconBytes = new MemoryStream(LocalBrand.CreateIconBytes()))
            using (var icon = new Icon(iconBytes, 32, 32))
            {
                appIcon = (Icon)icon.Clone();
                Icon = appIcon;
            }
            HandleCreated += delegate
            {
                if (SystemInformation.HighContrast) return;
                int enabled = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref enabled, sizeof(int)) != 0)
                    DwmSetWindowAttribute(Handle, 19, ref enabled, sizeof(int));
            };
            try
            {
                if (File.Exists(SoundPreferencePath))
                {
                    using (var input = new FileStream(SoundPreferencePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                        soundsEnabled = input.Length == 1 && input.ReadByte() == (byte)'1';
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static Control BuildBrandTitle(string text, Font titleFont)
        {
            var group = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Height = 36 };
            var mark = new PictureBox { Dock = DockStyle.Left, Width = 43, TabStop = false };
            mark.Paint += (sender, eventArgs) =>
            {
                int edge = Math.Min(mark.ClientSize.Width - 6, mark.ClientSize.Height) - 2;
                if (edge > 0) LocalBrand.Draw(eventArgs.Graphics, new Rectangle(0, (mark.ClientSize.Height - edge) / 2, edge, edge));
            };
            var caption = MakeLabel(text, TextColor);
            caption.Font = titleFont;
            caption.AutoEllipsis = true;
            group.Controls.Add(caption);
            group.Controls.Add(mark);
            return group;
        }

        private static void ConfigureTabAppearance(TabControl sections)
        {
            sections.SizeMode = TabSizeMode.Fixed;
            sections.ItemSize = new Size(115, 44);
            if (SystemInformation.HighContrast) return;
            sections.DrawMode = TabDrawMode.OwnerDrawFixed;
        }

        internal static void DrawSection(LocalSectionTabs sections, Graphics canvas, Rectangle cell, int index, bool showFocus)
        {
            bool selected = index == sections.SelectedIndex;
            Rectangle pill = Rectangle.Inflate(cell, -4, -5);
            if (selected && pill.Width > 0 && pill.Height > 0)
            {
                GraphicsState state = canvas.Save();
                canvas.SmoothingMode = SmoothingMode.AntiAlias;
                using (var shape = LocalBrand.RoundedRectangle(pill, 9))
                using (var surface = new SolidBrush(LocalBrand.RaisedSurface))
                using (var border = new Pen(LocalBrand.Divider))
                {
                    canvas.FillPath(surface, shape);
                    canvas.DrawPath(border, shape);
                }
                canvas.Restore(state);
            }

            Color color = selected ? LocalBrand.Text : LocalBrand.Muted;
            int iconEdge = Math.Max(14, (int)Math.Round(cell.Height * 0.42));
            Size textSize = TextRenderer.MeasureText(sections.TabPages[index].Text, sections.Font, Size.Empty, TextFormatFlags.NoPadding);
            int groupWidth = iconEdge + 8 + textSize.Width;
            int left = cell.X + Math.Max(5, (cell.Width - groupWidth) / 2);
            var iconArea = new Rectangle(left, cell.Y + (cell.Height - iconEdge) / 2, iconEdge, iconEdge);
            if (index <= 2) LocalBrand.DrawSectionIcon(canvas, iconArea, index, selected ? LocalBrand.Accent : color);
            TextRenderer.DrawText(canvas, sections.TabPages[index].Text, sections.Font,
                new Rectangle(left + iconEdge + 8, cell.Y, Math.Max(0, cell.Right - left - iconEdge - 10), cell.Height), color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            if (selected && showFocus)
                ControlPaint.DrawFocusRectangle(canvas, Rectangle.Inflate(pill, -4, -3), color, LocalBrand.RaisedSurface);
        }

        private void AddSoundPreference(Control parent)
        {
            var sound = new CheckBox
            {
                Text = "Play sounds for replies and approvals", AutoSize = true, ForeColor = TextColor,
                Checked = soundsEnabled, Margin = new Padding(3, 8, 3, 4)
            };
            bool reverting = false;
            sound.CheckedChanged += delegate
            {
                if (reverting) return;
                try
                {
                    SaveSoundPreference(sound.Checked);
                    soundsEnabled = sound.Checked;
                    if (soundsEnabled) PlayVisualCue(VisualCue.Complete);
                    else if (activeCue != null) activeCue.Stop();
                }
                catch (Exception error)
                {
                    reverting = true;
                    sound.Checked = soundsEnabled;
                    reverting = false;
                    MessageBox.Show(this, error.Message, "Could not save sound preference", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            parent.Controls.Add(sound);
        }

        private void SaveSoundPreference(bool enabled)
        {
            string destination = SoundPreferencePath;
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, enabled ? "1" : "0", Encoding.ASCII);
                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private void PlayVisualCue(VisualCue cue)
        {
            if (!soundsEnabled || closing || readingAloud || dictation != null) return;
            try
            {
                SoundPlayer player;
                if (!cuePlayers.TryGetValue(cue, out player))
                {
                    var notes = cue == VisualCue.Approval ? new[] { 523.25, 698.46 } :
                        cue == VisualCue.Error ? new[] { 392.00, 329.63 } : new[] { 523.25, 659.25 };
                    player = new SoundPlayer(LocalBrand.CreateCue(notes));
                    player.Load();
                    cuePlayers.Add(cue, player);
                }
                if (activeCue != null) activeCue.Stop();
                activeCue = player;
                player.Play();
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void DisposeVisuals()
        {
            if (activeCue != null) activeCue.Stop();
            foreach (SoundPlayer player in cuePlayers.Values)
            {
                Stream stream = player.Stream;
                player.Dispose();
                stream.Dispose();
            }
            cuePlayers.Clear();
            if (appIcon != null) appIcon.Dispose();
        }
    }

    internal sealed class LocalRoundedComposer : TableLayoutPanel
    {
        public Color FillColor { get; set; }
        public Color OutlineColor { get; set; }

        public LocalRoundedComposer()
        {
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            DoubleBuffered = true;
            FillColor = Color.FromArgb(39, 32, 62);
            OutlineColor = LocalBrand.Divider;
        }

        protected override void OnPaintBackground(PaintEventArgs eventArgs)
        {
            base.OnPaintBackground(eventArgs);
            if (Width < 3 || Height < 3) return;
            Graphics canvas = eventArgs.Graphics;
            GraphicsState state = canvas.Save();
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = SystemInformation.HighContrast ? SystemColors.Window : FillColor;
            Color outline = SystemInformation.HighContrast ? SystemColors.WindowText : ContainsFocus ? LocalBrand.Accent : OutlineColor;
            float radius = 12 * canvas.DpiX / 96;
            using (var shape = LocalBrand.RoundedRectangle(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), radius))
            using (var background = new SolidBrush(fill))
            using (var border = new Pen(outline))
            {
                canvas.FillPath(background, shape);
                canvas.DrawPath(border, shape);
            }
            canvas.Restore(state);
        }

        protected override void OnEnter(EventArgs eventArgs)
        {
            base.OnEnter(eventArgs);
            Invalidate();
        }

        protected override void OnLeave(EventArgs eventArgs)
        {
            base.OnLeave(eventArgs);
            Invalidate();
        }
    }

    internal sealed class LocalActionButton : Button
    {
        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            if (Enabled || SystemInformation.HighContrast)
            {
                base.OnPaint(eventArgs);
                return;
            }
            if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
            using (var background = new SolidBrush(Color.FromArgb(44, 36, 66)))
            using (var border = new Pen(LocalBrand.Divider))
            {
                eventArgs.Graphics.FillRectangle(background, ClientRectangle);
                eventArgs.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
            }
            TextRenderer.DrawText(eventArgs.Graphics, Text, Font, Rectangle.Inflate(ClientRectangle, -4, 0), Color.FromArgb(194, 177, 218),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.HidePrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    internal sealed class LocalSectionTabs : TabControl
    {
        private const int WindowPaint = 0x000F;
        private const int WindowPrint = 0x0317;
        private const int WindowPrintClient = 0x0318;

        protected override void WndProc(ref Message message)
        {
            base.WndProc(ref message);
            if ((message.Msg != WindowPaint && message.Msg != WindowPrintClient && message.Msg != WindowPrint) || !IsHandleCreated || TabCount == 0 ||
                DrawMode != TabDrawMode.OwnerDrawFixed || SystemInformation.HighContrast) return;

            Rectangle page = DisplayRectangle;
            using (var canvas = message.Msg == WindowPaint || message.WParam == IntPtr.Zero
                ? Graphics.FromHwnd(Handle) : Graphics.FromHdc(message.WParam))
            using (var surface = new SolidBrush(LocalBrand.NavigationSurface))
            using (var border = new Pen(LocalBrand.Divider))
            {
                canvas.FillRectangle(surface, 0, 0, ClientSize.Width, page.Top);
                canvas.FillRectangle(surface, 0, page.Top, page.Left, page.Height);
                canvas.FillRectangle(surface, page.Right, page.Top, Math.Max(0, ClientSize.Width - page.Right), page.Height);
                canvas.FillRectangle(surface, 0, page.Bottom, ClientSize.Width, Math.Max(0, ClientSize.Height - page.Bottom));
                canvas.DrawLine(border, 0, page.Top - 1, ClientSize.Width, page.Top - 1);
                for (int index = 0; index < TabCount; index++)
                {
                    Rectangle tab = GetTabRect(index);
                    if (tab.Left < 0 || tab.Right > ClientSize.Width) continue;
                    LocalChatForm.DrawSection(this, canvas, tab, index, Focused && ShowFocusCues);
                }
            }
        }
    }

    internal static class LocalBrand
    {
        internal static readonly Color NavigationSurface = Color.FromArgb(23, 19, 39);
        internal static readonly Color RaisedSurface = Color.FromArgb(50, 38, 77);
        internal static readonly Color Divider = Color.FromArgb(91, 71, 123);
        internal static readonly Color Text = Color.FromArgb(249, 245, 255);
        internal static readonly Color Muted = Color.FromArgb(210, 198, 232);
        internal static readonly Color Accent = Color.FromArgb(205, 177, 255);
        internal static readonly Color Signal = Color.FromArgb(155, 231, 214);

        internal static Font HeadingFont(float size)
        {
            var preferred = new Font("Bahnschrift", size);
            if (String.Equals(preferred.Name, "Bahnschrift", StringComparison.OrdinalIgnoreCase)) return preferred;
            preferred.Dispose();
            return new Font("Segoe UI Semibold", size);
        }

        internal static GraphicsPath RoundedRectangle(RectangleF bounds, float radius)
        {
            var shape = new GraphicsPath();
            float edge = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
            if (edge <= 1)
            {
                shape.AddRectangle(bounds);
                return shape;
            }
            shape.AddArc(bounds.Left, bounds.Top, edge, edge, 180, 90);
            shape.AddArc(bounds.Right - edge, bounds.Top, edge, edge, 270, 90);
            shape.AddArc(bounds.Right - edge, bounds.Bottom - edge, edge, edge, 0, 90);
            shape.AddArc(bounds.Left, bounds.Bottom - edge, edge, edge, 90, 90);
            shape.CloseFigure();
            return shape;
        }

        internal static void Draw(Graphics canvas, Rectangle area)
        {
            GraphicsState old = canvas.Save();
            canvas.TranslateTransform(area.Left, area.Top);
            canvas.ScaleTransform(area.Width / 48f, area.Height / 48f);
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            var face = new RectangleF(2, 2, 44, 44);
            using (var outline = RoundedRectangle(face, 12))
            using (var back = new LinearGradientBrush(face, Color.FromArgb(73, 49, 112), Color.FromArgb(30, 23, 49), 70))
            using (var rim = new Pen(Color.FromArgb(128, 96, 174), 1.6f))
            {
                canvas.FillPath(back, outline);
                canvas.DrawPath(rim, outline);
            }
            using (var stroke = new Pen(Accent, 3.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                canvas.DrawLines(stroke, new[] { new PointF(11.5f, 30), new PointF(20, 14), new PointF(28, 30) });
                canvas.DrawLine(stroke, 16, 23, 24, 23);
                canvas.DrawLines(stroke, new[] { new PointF(22, 35.5f), new PointF(33, 35.5f), new PointF(35.5f, 29) });
            }
            using (var dot = new SolidBrush(Signal)) canvas.FillEllipse(dot, 30.5f, 12, 6, 6);
            canvas.Restore(old);
        }

        internal static void DrawSectionIcon(Graphics canvas, Rectangle area, int index, Color color)
        {
            GraphicsState old = canvas.Save();
            canvas.TranslateTransform(area.Left, area.Top);
            canvas.ScaleTransform(area.Width / 20f, area.Height / 20f);
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            using (var line = new Pen(color, 1.55f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (index == 0)
                {
                    canvas.DrawPolygon(line, new[] { new PointF(2.5f, 4), new PointF(17, 4), new PointF(17, 14), new PointF(8, 14), new PointF(4, 17), new PointF(4, 14), new PointF(2.5f, 14) });
                    canvas.DrawLine(line, 6, 8, 13.5f, 8);
                    canvas.DrawLine(line, 6, 11, 10.5f, 11);
                }
                else if (index == 1)
                {
                    canvas.DrawPolygon(line, new[] { new PointF(2, 7), new PointF(10, 3), new PointF(18, 7), new PointF(10, 11) });
                    canvas.DrawLines(line, new[] { new PointF(2.5f, 10.5f), new PointF(10, 14.5f), new PointF(17.5f, 10.5f) });
                    canvas.DrawLines(line, new[] { new PointF(2.5f, 14), new PointF(10, 18), new PointF(17.5f, 14) });
                }
                else if (index == 2)
                {
                    canvas.DrawLine(line, 10, 2.5f, 10, 12);
                    canvas.DrawLines(line, new[] { new PointF(6, 8.5f), new PointF(10, 12.5f), new PointF(14, 8.5f) });
                    canvas.DrawLines(line, new[] { new PointF(3, 12), new PointF(3, 16.5f), new PointF(17, 16.5f), new PointF(17, 12) });
                }
                else
                {
                    canvas.DrawPolygon(line, new[] { new PointF(10, 2), new PointF(17, 5), new PointF(16, 12), new PointF(10, 18), new PointF(4, 12), new PointF(3, 5) });
                    canvas.DrawLines(line, new[] { new PointF(7, 10), new PointF(9, 12), new PointF(13, 8) });
                }
            }
            canvas.Restore(old);
        }

        internal static byte[] CreateIconBytes()
        {
            int[] edges = { 16, 24, 32, 48, 64, 128 };
            var images = new List<byte[]>();
            foreach (int edge in edges)
            {
                using (var bitmap = new Bitmap(edge, edge, PixelFormat.Format32bppArgb))
                using (var canvas = Graphics.FromImage(bitmap))
                using (var image = new MemoryStream())
                {
                    Draw(canvas, new Rectangle(0, 0, edge, edge));
                    bitmap.Save(image, ImageFormat.Png);
                    images.Add(image.ToArray());
                }
            }
            using (var stream = new MemoryStream())
            using (var output = new BinaryWriter(stream))
            {
                output.Write((ushort)0);
                output.Write((ushort)1);
                output.Write((ushort)edges.Length);
                int offset = 6 + 16 * edges.Length;
                for (int index = 0; index < edges.Length; index++)
                {
                    output.Write((byte)edges[index]);
                    output.Write((byte)edges[index]);
                    output.Write((ushort)0);
                    output.Write((ushort)1);
                    output.Write((ushort)32);
                    output.Write(images[index].Length);
                    output.Write(offset);
                    offset += images[index].Length;
                }
                foreach (byte[] image in images) output.Write(image);
                return stream.ToArray();
            }
        }

        internal static MemoryStream CreateCue(double[] notes)
        {
            const int rate = 22050;
            const int toneSamples = 1764;
            const int gapSamples = 110;
            int bytes = notes.Length * (toneSamples + gapSamples) * sizeof(short);
            var stream = new MemoryStream();
            using (var output = new BinaryWriter(stream, Encoding.ASCII, true))
            {
                output.Write(Encoding.ASCII.GetBytes("RIFF"));
                output.Write(bytes + 36);
                output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                output.Write(16);
                output.Write((ushort)1);
                output.Write((ushort)1);
                output.Write(rate);
                output.Write(rate * sizeof(short));
                output.Write((ushort)sizeof(short));
                output.Write((ushort)16);
                output.Write(Encoding.ASCII.GetBytes("data"));
                output.Write(bytes);
                foreach (double note in notes)
                {
                    for (int step = 0; step < toneSamples; step++)
                    {
                        double time = (double)step / rate;
                        double envelope = Math.Min(1, step / 100.0) * Math.Pow(1 - (double)step / toneSamples, 1.8);
                        double wave = Math.Sin(2 * Math.PI * note * time) + 0.16 * Math.Sin(4 * Math.PI * note * time);
                        output.Write((short)(1850 * envelope * wave));
                    }
                    for (int step = 0; step < gapSamples; step++) output.Write((short)0);
                }
            }
            stream.Position = 0;
            return stream;
        }
    }
}
