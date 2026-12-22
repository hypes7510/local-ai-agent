using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed class ImportedModelEventArgs : EventArgs
    {
        public string ProfilePath { get; private set; }
        public string ModelPath { get; private set; }
        public string DisplayName { get; private set; }
        public bool AlreadyImported { get; private set; }

        public ImportedModelEventArgs(string profilePath, string modelPath, string displayName, bool alreadyImported)
        {
            ProfilePath = profilePath;
            ModelPath = modelPath;
            DisplayName = displayName;
            AlreadyImported = alreadyImported;
        }
    }

    internal sealed class ModelImporterPanel : UserControl
    {
        private static Color Background { get { return SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(18, 15, 31); } }
        private static Color Surface { get { return SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(39, 32, 62); } }
        private static Color TextColor { get { return SystemInformation.HighContrast ? SystemColors.WindowText : LocalBrand.Text; } }
        private static Color MutedColor { get { return SystemInformation.HighContrast ? SystemColors.WindowText : LocalBrand.Muted; } }
        private static Color AccentColor { get { return SystemInformation.HighContrast ? SystemColors.Highlight : LocalBrand.Accent; } }
        private static Color ErrorColor { get { return SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(255, 224, 174); } }

        private readonly string root;
        private readonly TextBox sourceBox;
        private readonly Button browseButton;
        private readonly Button importButton;
        private readonly Button cancelButton;
        private readonly Label statusLabel;
        private readonly ProgressBar progress;
        private readonly Panel dropTarget;
        private readonly ToolTip hints = new ToolTip();
        private readonly Font headingFont = LocalBrand.HeadingFont(21f);
        private readonly Font dropFont = new Font("Segoe UI Semibold", 11.5f);
        private string cancellationPath;
        private bool cancellable;
        private bool dropReady;

        public event EventHandler<ImportedModelEventArgs> ModelImported;
        public event EventHandler ImportStateChanged;
        public bool IsImporting { get; private set; }

        public ModelImporterPanel(string root)
        {
            this.root = root;
            Dock = DockStyle.Fill;
            AutoScroll = true;
            BackColor = Background;
            ForeColor = TextColor;
            Padding = new Padding(26, 19, 26, 18);

            var layout = new TableLayoutPanel { Dock = DockStyle.Top, Height = 385, ColumnCount = 1, RowCount = 7, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 44, 41, 116, 49, 48, 22, 65 })
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            Controls.Add(layout);

            var heading = Label("Import a GGUF model", TextColor);
            heading.Font = headingFont;
            layout.Controls.Add(heading, 0, 0);

            var detail = Label("Import copies the model into your library and keeps the download.", MutedColor);
            detail.TextAlign = ContentAlignment.TopLeft;
            layout.Controls.Add(detail, 0, 1);

            dropTarget = new Panel
            {
                Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 13), BackColor = Background,
                AccessibleName = "Drop a GGUF model file", AccessibleRole = AccessibleRole.StaticText
            };
            dropTarget.Paint += PaintDropZone;
            dropTarget.DragLeave += delegate { RefreshDropHighlight(false); };
            layout.Controls.Add(dropTarget, 0, 2);

            var picker = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            picker.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            picker.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 112));
            sourceBox = new TextBox
            {
                Dock = DockStyle.Fill, BackColor = Surface, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle,
                AccessibleName = "Downloaded GGUF file path", Margin = new Padding(0, 7, 8, 0)
            };
            sourceBox.KeyDown += (sender, key) =>
            {
                if (key.KeyCode != Keys.Enter || !importButton.Enabled) return;
                key.SuppressKeyPress = true;
                StartImport();
            };
            picker.Controls.Add(sourceBox, 0, 0);
            browseButton = Button("Browse…", 112, false);
            browseButton.Margin = Padding.Empty;
            browseButton.Click += delegate { Browse(); };
            picker.Controls.Add(browseButton, 1, 0);
            layout.Controls.Add(picker, 0, 3);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
            importButton = Button("Import model", 114, true);
            importButton.Enabled = false;
            importButton.Click += delegate { StartImport(); };
            sourceBox.TextChanged += delegate { importButton.Enabled = !IsImporting && !String.IsNullOrWhiteSpace(sourceBox.Text); };
            cancelButton = Button("Cancel import", 114, false);
            cancelButton.Visible = false;
            cancelButton.Click += delegate { CancelImport(); };
            actions.Controls.Add(importButton);
            actions.Controls.Add(cancelButton);
            layout.Controls.Add(actions, 0, 4);

            progress = new ProgressBar { Dock = DockStyle.Fill, Margin = new Padding(0, 7, 0, 5), AccessibleName = "Model import progress" };
            progress.Visible = false;
            layout.Controls.Add(progress, 0, 5);
            statusLabel = Label("", MutedColor);
            statusLabel.AutoEllipsis = true;
            statusLabel.TextAlign = ContentAlignment.TopLeft;
            statusLabel.AccessibleName = "Model import status";
            layout.Controls.Add(statusLabel, 0, 6);

            foreach (Control target in new Control[] { this, layout, dropTarget, sourceBox })
            {
                target.AllowDrop = true;
                target.DragEnter += FileDragEnter;
                target.DragDrop += FileDragDrop;
            }
        }

        private static Label Label(string text, Color color)
        {
            return new Label { Text = text, ForeColor = color, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        }

        private static Button Button(string text, int width, bool primary)
        {
            var button = new LocalActionButton
            {
                Text = text, Height = 36, Width = width, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 9, 0),
                BackColor = primary ? AccentColor : Surface,
                ForeColor = primary ? SystemInformation.HighContrast ? SystemColors.HighlightText : Background : TextColor,
                UseVisualStyleBackColor = false, Cursor = Cursors.Hand, AutoEllipsis = true
            };
            button.FlatAppearance.BorderColor = primary ? AccentColor : SystemInformation.HighContrast ? SystemColors.WindowText : LocalBrand.Divider;
            return button;
        }

        private void PaintDropZone(object sender, PaintEventArgs eventArgs)
        {
            var cell = dropTarget.ClientRectangle;
            if (cell.Width < 4 || cell.Height < 4) return;
            bool highContrast = SystemInformation.HighContrast;
            Color lineColor = highContrast ? SystemColors.WindowText : dropReady ? AccentColor : LocalBrand.Divider;
            Graphics canvas = eventArgs.Graphics;
            float scale = canvas.DpiX / 96;
            GraphicsState state = canvas.Save();
            canvas.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = LocalBrand.RoundedRectangle(new RectangleF(0.5f, 0.5f, cell.Width - 1.5f, cell.Height - 1.5f), 14 * scale))
            using (var fill = new SolidBrush(dropReady && !highContrast ? LocalBrand.RaisedSurface : Surface))
            using (var border = new Pen(lineColor) { DashStyle = dropReady ? DashStyle.Solid : DashStyle.Dash })
            {
                canvas.FillPath(fill, shape);
                canvas.DrawPath(border, shape);
            }
            canvas.Restore(state);
            int edge = Math.Min(cell.Height / 3, 26);
            LocalBrand.DrawSectionIcon(eventArgs.Graphics, new Rectangle((cell.Width - edge) / 2, (cell.Height - edge - 23) / 2, edge, edge), 2,
                highContrast ? SystemColors.WindowText : AccentColor);
            TextRenderer.DrawText(eventArgs.Graphics, "Drop a .gguf file here", dropFont,
                new Rectangle(4, (cell.Height + edge - 23) / 2, cell.Width - 8, 26), TextColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        private void RefreshDropHighlight(bool ready)
        {
            if (dropReady == ready) return;
            dropReady = ready;
            dropTarget.Invalidate();
        }

        private void Browse()
        {
            using (var dialog = new OpenFileDialog
            {
                Title = "Choose a downloaded GGUF model", Filter = "GGUF models (*.gguf)|*.gguf", CheckFileExists = true,
                Multiselect = false, RestoreDirectory = true
            })
            {
                if (dialog.ShowDialog(this) == DialogResult.OK) SelectFile(dialog.FileName);
            }
        }

        private void FileDragEnter(object sender, DragEventArgs drag)
        {
            drag.Effect = (drag.AllowedEffect & DragDropEffects.Copy) != 0 && GetDroppedModel(drag.Data) != null
                ? DragDropEffects.Copy : DragDropEffects.None;
            RefreshDropHighlight(sender == dropTarget && drag.Effect == DragDropEffects.Copy);
        }

        private void FileDragDrop(object sender, DragEventArgs drag)
        {
            RefreshDropHighlight(false);
            string path = GetDroppedModel(drag.Data);
            if (path != null) SelectFile(path);
        }

        private string GetDroppedModel(IDataObject data)
        {
            if (IsImporting || data == null || !data.GetDataPresent(DataFormats.FileDrop, false)) return null;
            var paths = data.GetData(DataFormats.FileDrop, false) as string[];
            return paths != null && paths.Length == 1 && paths[0].EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? paths[0] : null;
        }

        private void SelectFile(string path)
        {
            sourceBox.Text = path;
            progress.Visible = false;
            SetStatus("Ready to import.", MutedColor);
            importButton.Focus();
        }

        private void SetStatus(string message, Color color)
        {
            if (IsDisposed || Disposing) return;
            statusLabel.Text = message;
            statusLabel.ForeColor = color;
            hints.SetToolTip(statusLabel, message);
        }

        public void CancelImport()
        {
            if (!IsImporting || !cancellable) return;
            try
            {
                using (File.Create(cancellationPath)) { }
                cancellable = false;
                cancelButton.Enabled = false;
                SetStatus("Cancelling import…", MutedColor);
            }
            catch (Exception error)
            {
                SetStatus("Could not cancel the import. " + error.Message, ErrorColor);
            }
        }

        private async void StartImport()
        {
            if (IsImporting) return;
            string source = sourceBox.Text.Trim().Trim('"');
            if (!source.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus("Choose a .gguf model file.", ErrorColor);
                return;
            }
            try { source = Path.GetFullPath(source); }
            catch (Exception error) { SetStatus("Could not open that path. " + error.Message, ErrorColor); return; }

            ImportedModelEventArgs imported = null;
            try
            {
                cancellationPath = Path.Combine(Path.GetTempPath(), "LocalAI-Import-" + Guid.NewGuid().ToString("N") + ".cancel");
                SetImporting(true);
                ImportMessage result = await RunImportAsync(source);
                if (IsDisposed || Disposing) return;
                progress.Style = ProgressBarStyle.Continuous;
                if (result.Type == "complete")
                {
                    progress.Value = 100;
                    imported = new ImportedModelEventArgs(result.ProfilePath, result.ModelPath, result.DisplayName, result.AlreadyImported);
                    string message = result.AlreadyImported ? "Already in your model library" : "Added to your model library";
                    SetStatus(message + " · " + result.DisplayName, AccentColor);
                }
                else
                {
                    progress.Value = 0;
                    SetStatus(result.Message, result.Type == "cancelled" ? MutedColor : ErrorColor);
                }
            }
            catch (Exception error)
            {
                if (IsDisposed || Disposing) return;
                progress.Style = ProgressBarStyle.Continuous;
                progress.Value = 0;
                SetStatus("Could not import the model. " + error.Message, ErrorColor);
            }
            finally
            {
                if (cancellationPath != null)
                {
                    try { File.Delete(cancellationPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    cancellationPath = null;
                }
                if (!IsDisposed && !Disposing) SetImporting(false);
            }
            var handler = ModelImported;
            if (imported != null && handler != null) handler(this, imported);
        }

        private void SetImporting(bool importing)
        {
            IsImporting = importing;
            cancellable = importing;
            sourceBox.ReadOnly = importing;
            browseButton.Enabled = !importing;
            importButton.Enabled = !importing && !String.IsNullOrWhiteSpace(sourceBox.Text);
            cancelButton.Visible = importing;
            cancelButton.Enabled = importing;
            if (importing)
            {
                progress.Value = 0;
                progress.Style = ProgressBarStyle.Marquee;
                progress.Visible = true;
                SetStatus("Checking the model file…", MutedColor);
            }
            var handler = ImportStateChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private async Task<ImportMessage> RunImportAsync(string source)
        {
            string script = Path.Combine(root, "Import-ModelFromChat.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("The model importer script is missing.", script);
            string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            var options = new ProcessStartInfo(powershell, "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\"")
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = new UTF8Encoding(false)
            };
            options.EnvironmentVariables["LOCALAI_CHAT_IMPORT_SOURCE"] = source;
            options.EnvironmentVariables["LOCALAI_CHAT_IMPORT_CANCEL"] = cancellationPath;
            using (var worker = Process.Start(options))
            {
                if (worker == null) throw new InvalidOperationException("Could not start the model importer.");
                var errors = worker.StandardError.ReadToEndAsync();
                var serializer = new JavaScriptSerializer();
                ImportMessage result = null;
                string line;
                while ((line = await worker.StandardOutput.ReadLineAsync()) != null)
                {
                    if (line.Length == 0 || line[0] != '{') continue;
                    ImportMessage message;
                    try { message = serializer.Deserialize<ImportMessage>(line); }
                    catch (ArgumentException) { continue; }
                    catch (InvalidOperationException) { continue; }
                    if (message == null) continue;
                    if (message.Type == "progress") ShowProgress(message);
                    else if (message.Type == "complete" || message.Type == "cancelled" || message.Type == "error") result = message;
                }
                await Task.Run(() => worker.WaitForExit());
                string details = (await errors).Trim();
                if (result != null && (result.Type != "complete" || worker.ExitCode == 0)) return result;
                throw new InvalidOperationException(details.Length == 0 ? "The importer closed without reporting a result." : details);
            }
        }

        private void ShowProgress(ImportMessage message)
        {
            if (IsDisposed || Disposing || !cancellable) return;
            progress.Style = ProgressBarStyle.Continuous;
            progress.Value = Math.Max(0, Math.Min(message.Percent, 100));
            if (message.Percent >= 99)
            {
                cancellable = false;
                cancelButton.Enabled = false;
            }
            SetStatus(message.Message, MutedColor);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hints.Dispose();
                headingFont.Dispose();
                dropFont.Dispose();
            }
            base.Dispose(disposing);
        }

        private sealed class ImportMessage
        {
            public ImportMessage() { }
            public string Type { get; set; }
            public int Percent { get; set; }
            public string Message { get; set; }
            public string ProfilePath { get; set; }
            public string ModelPath { get; set; }
            public string DisplayName { get; set; }
            public bool AlreadyImported { get; set; }
        }
    }
}
