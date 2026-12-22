using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private TabPage BuildToolsPage()
        {
            var page = new TabPage("Tools") { BackColor = Background, AutoScroll = true, Padding = new Padding(24, 13, 24, 16) };
            var content = new TableLayoutPanel { Dock = DockStyle.Top, Height = 333, ColumnCount = 1, RowCount = 8, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 44, 26, 50, 55, 32, 44, 33, 49 })
                content.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            page.Controls.Add(content);

            var title = MakeLabel("Project tools", TextColor);
            var heading = LocalBrand.HeadingFont(20f);
            title.Font = heading;
            title.Disposed += delegate { heading.Dispose(); };
            content.Controls.Add(title, 0, 0);

            var project = MakeLabel("", MutedColor);
            project.AccessibleName = "Project tools working folder";
            project.AutoEllipsis = true;
            content.Controls.Add(project, 0, 1);
            page.VisibleChanged += delegate
            {
                if (!page.Visible) return;
                project.Text = folder;
                hints.SetToolTip(project, folder);
            };

            var actions = MakeActions();
            var explorer = MakeButton("File Explorer", 115, false);
            var powershell = MakeButton("PowerShell", 105, false);
            var commandPrompt = MakeButton("Command Prompt", 133, false);
            var editor = MakeButton("Edit file…", 95, false);
            actions.Controls.AddRange(new Control[] { explorer, powershell, commandPrompt, editor });
            content.Controls.Add(actions, 0, 2);

            var toolHelp = MakeLabel("In Chat, ask Local AI to list, search, read, or edit files, help with code, or run PowerShell. Tool access follows your Permissions settings.", MutedColor);
            toolHelp.TextAlign = ContentAlignment.TopLeft;
            content.Controls.Add(toolHelp, 0, 3);

            content.Controls.Add(MakeLabel("Search YouTube", TextColor), 0, 4);
            var searchRow = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2, Margin = Padding.Empty };
            searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 95));
            searchRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var query = new TextBox
            {
                Dock = DockStyle.Fill, BackColor = InputColor, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle,
                Margin = new Padding(0, 7, 7, 0), MaxLength = 200, AccessibleName = "YouTube search query"
            };
            var search = MakeButton("Search", 95, true);
            search.Margin = Padding.Empty;
            search.Enabled = false;
            searchRow.Controls.Add(query, 0, 0);
            searchRow.Controls.Add(search, 1, 0);
            content.Controls.Add(searchRow, 0, 5);

            var status = MakeLabel("", MutedColor);
            status.AccessibleName = "Tool shortcut status";
            status.AutoEllipsis = true;
            status.TextAlign = ContentAlignment.TopLeft;
            content.Controls.Add(status, 0, 6);
            var codex = MakeButton("Open Codex handoff", 165, false);
            var toolkit = MakeButton("Map Toolkit…", 133, false);
            var moreTools = MakeActions();
            moreTools.Controls.AddRange(new Control[] { codex, toolkit });
            content.Controls.Add(moreTools, 0, 7);

            Action<Action> run = operation =>
            {
                status.Text = "";
                try { operation(); }
                catch (Exception error)
                {
                    status.ForeColor = ReviewText;
                    status.Text = error.Message;
                    hints.SetToolTip(status, error.Message);
                }
            };
            explorer.Click += delegate { OpenFolder(); };
            powershell.Click += delegate { run(() => StartToolProcess(ToolTerminal(folder, true))); };
            commandPrompt.Click += delegate { run(() => StartToolProcess(ToolTerminal(folder, false))); };
            editor.Click += delegate { run(OpenToolCodeFile); };
            codex.Click += delegate { run(OpenCodexToolHandoff); };
            toolkit.Click += delegate { run(OpenMapToolkit); };
            query.TextChanged += delegate { search.Enabled = !String.IsNullOrWhiteSpace(query.Text); };
            search.Click += delegate
            {
                run(() => StartToolProcess(new ProcessStartInfo(ToolYouTubeUrl(query.Text)) { UseShellExecute = true }));
            };
            query.KeyDown += (sender, key) =>
            {
                if (key.KeyCode != Keys.Enter || !search.Enabled) return;
                key.SuppressKeyPress = true;
                search.PerformClick();
            };
            return page;
        }

        private static string ToolYouTubeUrl(string text)
        {
            string query = (text ?? "").Trim();
            if (query.Length == 0 || query.Length > 200) throw new ArgumentException("Enter a YouTube search of up to 200 characters.");
            return "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query);
        }

        private static ProcessStartInfo ToolTerminal(string project, bool powershell)
        {
            string folderPath = Path.GetFullPath(project);
            if (!Directory.Exists(folderPath)) throw new DirectoryNotFoundException("The working folder cannot be found.");
            if (!powershell && folderPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new IOException("Command Prompt needs a drive-letter path. Use PowerShell for this network folder.");
            string path = Path.Combine(Environment.SystemDirectory, powershell ? @"WindowsPowerShell\v1.0\powershell.exe" : "cmd.exe");
            return new ProcessStartInfo(path, powershell ? "-NoLogo -NoProfile" : "/D")
            {
                WorkingDirectory = folderPath, UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal
            };
        }

        private static void StartToolProcess(ProcessStartInfo start)
        {
            using (Process.Start(start)) { }
        }

        private void OpenToolCodeFile()
        {
            using (var picker = new OpenFileDialog
            {
                Title = "Choose a code or text file", InitialDirectory = folder, CheckFileExists = true, RestoreDirectory = true,
                Filter = "Code and text files|*.cs;*.js;*.jsx;*.ts;*.tsx;*.py;*.ps1;*.cmd;*.bat;*.html;*.css;*.json;*.xml;*.md;*.txt;*.yml;*.yaml;*.toml;*.sql;*.sh;*.cpp;*.c;*.h;*.rs;*.go;*.java|All files (*.*)|*.*"
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                string path = picker.FileName;
                try
                {
                    StartToolProcess(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "edit" });
                }
                catch (Win32Exception error)
                {
                    if (error.NativeErrorCode != 1155 && error.NativeErrorCode != 31 && error.NativeErrorCode != 2) throw;
                    StartToolProcess(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + path + "\"")
                    {
                        UseShellExecute = false, WindowStyle = ProcessWindowStyle.Normal
                    });
                }
            }
        }

        private void OpenCodexToolHandoff()
        {
            foreach (TabPage page in tabs.TabPages)
            {
                if (page.Text != "Handoffs") continue;
                tabs.SelectedTab = page;
                var recipient = FindToolsControl(page, "Handoff recipient") as ComboBox;
                if (recipient != null && recipient.Items.Contains("Codex")) recipient.SelectedItem = "Codex";
                var brief = FindToolsControl(page, "Task brief");
                if (brief != null) brief.Focus();
                return;
            }
            throw new InvalidOperationException("The Handoffs tab could not be opened.");
        }

        private static Control FindToolsControl(Control parent, string accessibleName)
        {
            foreach (Control child in parent.Controls)
            {
                if (child.AccessibleName == accessibleName) return child;
                Control match = FindToolsControl(child, accessibleName);
                if (match != null) return match;
            }
            return null;
        }
    }
}
