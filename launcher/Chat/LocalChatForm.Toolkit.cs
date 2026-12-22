using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private Form mapToolkitWindow;

        private sealed class ToolkitCommand
        {
            public readonly string Id;
            public readonly string Label;
            public readonly bool NeedsMap;

            public ToolkitCommand(string id, string label, bool needsMap = true)
            {
                Id = id;
                Label = label;
                NeedsMap = needsMap;
            }

            public override string ToString() { return Label; }
        }

        private void OpenMapToolkit()
        {
            if (mapToolkitWindow != null && !mapToolkitWindow.IsDisposed)
            {
                if (mapToolkitWindow.WindowState == FormWindowState.Minimized) mapToolkitWindow.WindowState = FormWindowState.Normal;
                mapToolkitWindow.Activate();
                return;
            }

            string directory = MapToolkitBridge.Resolve(root);
            var dialog = new Form
            {
                Text = "Custom Map Toolkit", ClientSize = new Size(735, 500), MinimumSize = new Size(575, 375),
                ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, Font = Font,
                BackColor = Background, ForeColor = TextColor, Icon = Icon, AutoScaleMode = AutoScaleMode.Dpi
            };
            mapToolkitWindow = dialog;
            dialog.FormClosed += delegate { mapToolkitWindow = null; };
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22, 13, 22, 14), ColumnCount = 1, RowCount = 7 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 40, 27, 27, 37, 46, 28 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            dialog.Controls.Add(layout);

            var heading = MakeLabel("Custom Map Toolkit", TextColor);
            var headingFont = LocalBrand.HeadingFont(20f);
            heading.Font = headingFont;
            heading.Disposed += delegate { headingFont.Dispose(); };
            layout.Controls.Add(heading, 0, 0);
            var location = MakeLabel(directory, MutedColor);
            location.AutoEllipsis = true;
            location.AccessibleName = "Toolkit folder";
            hints.SetToolTip(location, directory);
            layout.Controls.Add(location, 0, 1);

            var labels = ToolkitFields();
            labels.Controls.Add(MakeLabel("Command", TextColor), 0, 0);
            labels.Controls.Add(MakeLabel("Map", TextColor), 1, 0);
            layout.Controls.Add(labels, 0, 2);
            var fields = ToolkitFields();
            var commands = ToolkitPicker("Toolkit command");
            commands.Items.AddRange(new object[]
            {
                new ToolkitCommand("check", "Check layout"), new ToolkitCommand("info", "Map info"),
                new ToolkitCommand("status", "Build status"), new ToolkitCommand("prefabs", "Prefabs", false)
            });
            commands.SelectedIndex = 0;
            var maps = ToolkitPicker("Toolkit map");
            fields.Controls.Add(commands, 0, 0);
            fields.Controls.Add(maps, 1, 0);
            layout.Controls.Add(fields, 0, 3);

            var actions = MakeActions();
            var run = MakeButton("Run check", 118, true);
            var refresh = MakeButton("Refresh maps", 120, false);
            var open = MakeButton("Open folder", 108, false);
            var readme = MakeButton("Read README", 115, false);
            actions.Controls.AddRange(new Control[] { run, refresh, open, readme });
            layout.Controls.Add(actions, 0, 4);

            var status = MakeLabel("", MutedColor);
            status.AccessibleName = "Toolkit status";
            status.AutoEllipsis = true;
            layout.Controls.Add(status, 0, 5);
            var output = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                BackColor = InputColor, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, Margin = Padding.Empty,
                AccessibleName = "Toolkit command output"
            };
            var outputFont = new Font(FontFamily.GenericMonospace, 10);
            output.Font = outputFont;
            output.Disposed += delegate { outputFont.Dispose(); };
            layout.Controls.Add(output, 0, 6);

            bool running = false;
            Action<string, Color> showStatus = (message, color) =>
            {
                if (dialog.IsDisposed) return;
                status.Text = message;
                status.ForeColor = color;
                hints.SetToolTip(status, message);
            };
            Action updateButtons = delegate
            {
                var command = (ToolkitCommand)commands.SelectedItem;
                commands.Enabled = refresh.Enabled = !running;
                maps.Enabled = !running && command.NeedsMap && maps.Items.Count > 0;
                run.Text = running ? "Running…" : command.Id == "check" ? "Run check" : "Run";
                run.Enabled = !running && (!command.NeedsMap || maps.SelectedIndex >= 0);
            };
            Action<Action> tryOpen = action =>
            {
                try { action(); }
                catch (Exception error) { showStatus(error.Message, ReviewText); }
            };
            Action refreshMaps = delegate
            {
                string selected = maps.SelectedItem as string;
                string[] names;
                try { names = MapToolkitBridge.ListMaps(root); }
                catch (Exception error)
                {
                    maps.Items.Clear();
                    updateButtons();
                    showStatus(error.Message, ReviewText);
                    return;
                }
                maps.BeginUpdate();
                try
                {
                    maps.Items.Clear();
                    maps.Items.AddRange(names);
                    if (maps.Items.Count > 0) maps.SelectedIndex = Math.Max(0, maps.Items.IndexOf(selected ?? ""));
                }
                finally { maps.EndUpdate(); }
                updateButtons();
                showStatus(names.Length == 0 ? "No maps found. Prefabs is available." : "Choose a command and select Run.", MutedColor);
            };

            commands.SelectedIndexChanged += delegate { updateButtons(); };
            maps.SelectedIndexChanged += delegate { updateButtons(); };
            refresh.Click += delegate { refreshMaps(); };
            open.Click += delegate
            {
                tryOpen(() => StartToolProcess(new ProcessStartInfo(MapToolkitBridge.Resolve(root)) { UseShellExecute = true }));
            };
            readme.Click += delegate
            {
                tryOpen(() =>
                {
                    string path = Path.Combine(MapToolkitBridge.Resolve(root), "README.md");
                    if (!File.Exists(path)) throw new FileNotFoundException("The toolkit README could not be found.");
                    CheckHandoffPath(path);
                    StartToolProcess(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + path + "\"")
                    { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Normal });
                });
            };
            run.Click += async delegate
            {
                if (running) return;
                var command = (ToolkitCommand)commands.SelectedItem;
                string map = command.NeedsMap ? maps.SelectedItem as string : null;
                if (command.NeedsMap && String.IsNullOrEmpty(map)) return;
                running = true;
                updateButtons();
                output.Clear();
                showStatus("Running " + command.Label.ToLowerInvariant() + "…", AccentColor);
                try
                {
                    var result = await MapToolkitBridge.RunAsync(root, command.Id, map, CancellationToken.None);
                    if (dialog.IsDisposed) return;
                    output.Text = (result.Output ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
                    if (output.TextLength == 0) output.Text = "The command returned no output.";
                    output.Select(0, 0);
                    output.ScrollToCaret();
                    showStatus(result.ExitCode == 0 ? "Finished." : "Command ended with code " + result.ExitCode + ". Review the output.",
                        result.ExitCode == 0 ? AccentColor : ReviewText);
                }
                catch (Exception error) { showStatus(error.Message, ReviewText); }
                finally
                {
                    running = false;
                    if (!dialog.IsDisposed) updateButtons();
                }
            };
            dialog.FormClosing += (sender, eventArgs) =>
            {
                if (!running || eventArgs.CloseReason != CloseReason.UserClosing) return;
                eventArgs.Cancel = true;
                showStatus("Wait for this command to finish before closing.", MutedColor);
            };
            dialog.AcceptButton = run;
            refreshMaps();
            dialog.Show(this);
        }

        private static TableLayoutPanel ToolkitFields()
        {
            var fields = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
            fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            return fields;
        }

        private static ComboBox ToolkitPicker(string accessibleName)
        {
            return new ComboBox
            {
                Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
                BackColor = InputColor, ForeColor = TextColor, Margin = new Padding(0, 4, 8, 0), AccessibleName = accessibleName
            };
        }
    }
}
