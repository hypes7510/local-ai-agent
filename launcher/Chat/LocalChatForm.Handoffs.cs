using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private const int HandoffBriefLimit = 1500;
        private const string HandoffReplyKey = "Reply with Result and Check, or Need followed by one question.";
        private const int HandoffFilesLimit = 8;
        private const string HandoffDirectory = ".ai-handoff";
        private static readonly Regex HandoffResultName = new Regex(@"^[a-f0-9]{32}\.(localai|codex|claude|gemini)\.result\.md$", RegexOptions.CultureInvariant);

        private delegate Task HandoffRunner(string recipient, string projectFolder, string cardPath, string prompt);

        private sealed class HandoffCard
        {
            public string Folder;
            public string Path;
            public string Prompt;
        }

        private TabPage BuildHandoffsPage(HandoffRunner runExternal = null, Action<string> signIn = null)
        {
            var page = new TabPage("Handoffs") { BackColor = Background, AutoScroll = true, Padding = new Padding(24, 12, 24, 16) };
            var content = new TableLayoutPanel { Dock = DockStyle.Top, Height = 480, ColumnCount = 1, RowCount = 11, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 40, 27, 41, 25, 92, 32, 56, 44, 45, 31, 44 })
                content.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            page.Controls.Add(content);

            var heading = MakeLabel("Assistant handoffs", TextColor);
            var headingFont = LocalBrand.HeadingFont(20f);
            heading.Font = headingFont;
            heading.Disposed += delegate { headingFont.Dispose(); };
            content.Controls.Add(heading, 0, 0);
            var project = MakeLabel("", MutedColor);
            project.AutoEllipsis = true;
            project.AccessibleName = "Handoff project folder";
            content.Controls.Add(project, 0, 1);

            var recipientRow = MakeActions();
            var recipientLabel = new Label { Text = "Recipient", AutoSize = true, ForeColor = TextColor, Margin = new Padding(0, 11, 10, 0) };
            recipientRow.Controls.Add(recipientLabel);
            var recipientPicker = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Width = 155, Margin = new Padding(0, 7, 10, 0),
                AccessibleName = "Handoff recipient", FlatStyle = FlatStyle.Flat, BackColor = InputColor, ForeColor = TextColor
            };
            recipientPicker.Items.AddRange(new[] { "Local AI", "Codex", "Claude", "Gemini" });
            recipientPicker.SelectedIndex = 0;
            recipientRow.Controls.Add(recipientPicker);
            var signInButton = MakeButton("Sign in", 96, false);
            signInButton.Visible = false;
            recipientRow.Controls.Add(signInButton);
            content.Controls.Add(recipientRow, 0, 2);

            var briefInput = HandoffTextBox("Task brief", HandoffBriefLimit);
            var briefLabel = MakeLabel("Task brief · 0 / " + HandoffBriefLimit, TextColor);
            content.Controls.Add(briefLabel, 0, 3);
            content.Controls.Add(briefInput, 0, 4);

            var referencesRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            referencesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            referencesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 109));
            referencesRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            referencesRow.Controls.Add(MakeLabel("Project files · optional, one path per line", MutedColor), 0, 0);
            var addFiles = MakeButton("Choose files…", 109, false);
            addFiles.Height = 28;
            addFiles.Margin = new Padding(0, 0, 0, 3);
            referencesRow.Controls.Add(addFiles, 1, 0);
            content.Controls.Add(referencesRow, 0, 5);
            var references = HandoffTextBox("Project-relative file paths", 1400);
            references.WordWrap = false;
            content.Controls.Add(references, 0, 6);

            var actions = MakeActions();
            var save = MakeButton("Save card", 95, false);
            var copy = MakeButton("Save and copy", 126, false);
            var run = MakeButton("Send to Local AI", 144, true);
            var results = MakeButton("Read result…", 113, false);
            var key = MakeButton("Brief key", 85, false);
            key.Click += delegate
            {
                MessageBox.Show(this, "Goal\tThe task in one line\r\nFiles\tOnly the paths needed\r\nReturn\tThe requested deliverable\r\n\r\nResult\tWhat happened\r\nCheck\tHow it was verified\r\nNeed\tOne question if blocked",
                    "Assistant handoff key", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            actions.Controls.AddRange(new Control[] { run, copy, save, results, key });
            content.Controls.Add(actions, 0, 7);

            var feedback = MakeLabel("Give the goal and what to return. Add only the files needed.", MutedColor);
            feedback.TextAlign = ContentAlignment.TopLeft;
            feedback.AutoEllipsis = true;
            feedback.AccessibleName = "Handoff status";
            content.Controls.Add(feedback, 0, 8);
            var geminiHelp = new CheckBox { Text = "Prepare Gemini help automatically when the local model is stuck",
                AutoSize = true, ForeColor = TextColor, Margin = new Padding(3, 3, 3, 3) };
            content.Controls.Add(geminiHelp, 0, 9);
            string geminiFlag = Path.Combine(root, "handoff-gemini.txt");
            try { geminiHelp.Checked = File.Exists(geminiFlag) && new FileInfo(geminiFlag).Length == 1 && File.ReadAllText(geminiFlag) == "1"; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var geminiActions = MakeActions();
            var reviewGemini = MakeButton("Review Gemini request…", 174, false);
            var returnGemini = MakeButton("Use copied Gemini reply…", 176, false);
            var logsButton = MakeButton("Open logs", 96, false);
            geminiActions.Controls.AddRange(new Control[] { reviewGemini, returnGemini, logsButton });
            content.Controls.Add(geminiActions, 0, 10);

            string lastShownProject = null;
            bool launching = false;
            Action<string, Color> showFeedback = (message, color) =>
            {
                if (page.IsDisposed) return;
                feedback.Text = message;
                feedback.ForeColor = color;
                hints.SetToolTip(feedback, message);
            };
            Action updateButtons = delegate
            {
                string who = (string)recipientPicker.SelectedItem;
                bool local = who == "Local AI";
                bool hasBrief = !String.IsNullOrWhiteSpace(briefInput.Text);
                run.Visible = local || runExternal != null;
                run.Enabled = !launching && hasBrief;
                run.Text = local ? "Send to Local AI" : who == "Gemini" ? "Open in Gemini" : "Run in " + who;
                signInButton.Visible = !local && signIn != null;
                signInButton.Enabled = !launching;
                signInButton.Text = who == "Gemini" ? "Open Gemini" : "Sign in to " + who;
                signInButton.Width = 128;
                copy.Enabled = save.Enabled = !launching && hasBrief;
            };
            geminiHelp.CheckedChanged += delegate
            {
                try
                {
                    SaveGeminiHelpSetting(geminiFlag, geminiHelp.Checked);
                    showFeedback(geminiHelp.Checked ? "Gemini help requests will appear here for review." : "Automatic Gemini help is off.", AccentColor);
                }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            reviewGemini.Click += delegate
            {
                try
                {
                    string cardPath = ChooseGeminiCard();
                    if (cardPath == null) return;
                    ReviewGeminiCard(folder, cardPath);
                    showFeedback("Gemini opened. Paste the approved brief into Gemini and send it.", AccentColor);
                }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            returnGemini.Click += delegate
            {
                try
                {
                    string cardPath = ChooseGeminiCard();
                    if (cardPath == null) return;
                    ReturnGeminiReply(folder, cardPath);
                    showFeedback("Gemini reply saved to the project handoff folder.", AccentColor);
                }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            logsButton.Click += delegate
            {
                try { using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(root, "logs")) { UseShellExecute = true })) { } }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            page.Enter += delegate
            {
                project.Text = "Project · " + folder;
                hints.SetToolTip(project, folder);
                if (lastShownProject != null && !String.Equals(lastShownProject, folder, StringComparison.OrdinalIgnoreCase))
                    showFeedback("Project folder changed. Review the file list before saving.", ReviewText);
                lastShownProject = folder;
                updateButtons();
            };
            page.VisibleChanged += delegate
            {
                if (!page.Visible) return;
                project.Text = "Project · " + folder;
                hints.SetToolTip(project, folder);
            };
            briefInput.TextChanged += delegate
            {
                briefLabel.Text = "Task brief · " + briefInput.TextLength + " / " + HandoffBriefLimit;
                updateButtons();
            };
            recipientPicker.SelectedIndexChanged += delegate { updateButtons(); };

            addFiles.Click += delegate
            {
                try
                {
                    using (var picker = new OpenFileDialog
                    {
                        Title = "Choose project files for the handoff", InitialDirectory = folder, Multiselect = true,
                        CheckFileExists = true, RestoreDirectory = true, Filter = "All files (*.*)|*.*"
                    })
                    {
                        if (picker.ShowDialog(this) != DialogResult.OK) return;
                        string[] picked = HandoffProjectFiles(folder, references.Lines.Concat(picker.FileNames));
                        string paths = String.Join(Environment.NewLine, picked);
                        if (paths.Length > references.MaxLength) throw new IOException("The file list is too long for one handoff.");
                        references.Text = paths;
                    }
                }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            signInButton.Click += delegate
            {
                string who = (string)recipientPicker.SelectedItem;
                try { if (signIn != null && who != "Local AI") signIn(who); }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            results.Click += delegate
            {
                try { OpenHandoffResult(); }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            save.Click += delegate
            {
                try
                {
                    var card = SaveHandoffCard(folder, (string)recipientPicker.SelectedItem, briefInput.Text, references.Lines);
                    showFeedback("Saved · " + card.Path, AccentColor);
                }
                catch (Exception error) { showFeedback(error.Message, ReviewText); }
            };
            copy.Click += delegate
            {
                HandoffCard card = null;
                try
                {
                    string recipient = (string)recipientPicker.SelectedItem;
                    card = SaveHandoffCard(folder, recipient, briefInput.Text, references.Lines);
                    Clipboard.SetText(recipient == "Gemini" ? HandoffReplyKey + "\n\n" + CompactHandoff(File.ReadAllText(card.Path)) : card.Prompt);
                    showFeedback("Prompt copied · " + card.Path, AccentColor);
                }
                catch (Exception error)
                {
                    showFeedback(card == null ? error.Message : "Card saved at " + card.Path + ". Clipboard unavailable. " + error.Message, ReviewText);
                }
            };
            run.Click += async delegate
            {
                if (launching) return;
                string who = (string)recipientPicker.SelectedItem;
                bool local = who == "Local AI";
                HandoffCard card = null;
                try
                {
                    if (local && (closing || updating || pendingUpdate != null || switchingModel || transferringModel || dictation != null))
                        throw new InvalidOperationException("Wait for the current chat operation before sending this handoff.");
                    card = SaveHandoffCard(folder, who, briefInput.Text, references.Lines);
                    if (local)
                    {
                        showFeedback("Sent to Local AI · " + card.Path, AccentColor);
                        SendHandoffToLocal(card);
                    }
                    else if (runExternal != null)
                    {
                        launching = true;
                        updateButtons();
                        showFeedback("Opening " + who + " for this task card…", MutedColor);
                        await runExternal(who, card.Folder, card.Path, card.Prompt);
                        showFeedback(who == "Gemini" ? "Gemini opened. Paste the approved brief and send it." : "Result saved · " + card.Path, AccentColor);
                    }
                }
                catch (Exception error)
                {
                    showFeedback(card == null ? error.Message : "Saved at " + card.Path + ". " + error.Message, ReviewText);
                }
                finally
                {
                    launching = false;
                    if (!page.IsDisposed) updateButtons();
                }
            };
            updateButtons();
            return page;
        }

        private static TextBox HandoffTextBox(string name, int length)
        {
            return new TextBox
            {
                Dock = DockStyle.Fill, BackColor = InputColor, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle,
                Multiline = true, ScrollBars = ScrollBars.Vertical, AccessibleName = name, MaxLength = length,
                Margin = new Padding(0, 0, 0, 5)
            };
        }

        private async void SendHandoffToLocal(HandoffCard card)
        {
            var item = new QueuedPrompt { Folder = card.Folder, Prompt = card.Prompt, Draft = card.Prompt, Paths = new[] { card.Path } };
            tabs.SelectedIndex = 0;
            if (busy || HasPausedTask || CurrentQueueCount() > 0)
            {
                queuedPrompts.Add(item);
                UpdateActions();
                hints.Show("Handoff queued", queuedButton, queuedButton.Width / 2, 0, 1500);
                StartNextQueued();
                return;
            }
            await SubmitPromptAsync(item, false);
        }

        private static HandoffCard SaveHandoffCard(string project, string recipient, string input, IEnumerable<string> paths)
        {
            string brief = (input ?? "").Trim();
            if (brief.Length == 0 || brief.Length > HandoffBriefLimit)
                throw new ArgumentException("Enter a task brief of up to " + HandoffBriefLimit + " characters.");
            string identifier;
            switch (recipient)
            {
                case "Local AI": identifier = "localai"; break;
                case "Codex": identifier = "codex"; break;
                case "Claude": identifier = "claude"; break;
                case "Gemini": identifier = "gemini"; break;
                default: throw new ArgumentException("Choose a handoff recipient.");
            }
            project = Path.GetFullPath(project);
            string[] references = HandoffProjectFiles(project, paths);
            string directory = ProjectHandoffDirectory(project, true);
            string taskId = Guid.NewGuid().ToString("N");
            string cardPath = Path.Combine(directory, taskId + ".task.md");
            string resultName = taskId + "." + identifier + ".result.md";
            var text = new StringBuilder();
            text.AppendLine("# Task for " + recipient).AppendLine();
            text.AppendLine("Task ID: " + taskId);
            text.AppendLine("Recipient: " + identifier);
            text.AppendLine("Created: " + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)).AppendLine();
            text.AppendLine("## Brief").AppendLine(FormatHandoffGoal(brief)).AppendLine();
            text.AppendLine("## Project files");
            foreach (string reference in references) text.AppendLine("- " + reference.Replace('\\', '/'));

            string temporary = Path.Combine(directory, taskId + ".tmp");
            byte[] bytes = new UTF8Encoding(false).GetBytes(text.ToString());
            if (bytes.Length > 8192) throw new IOException("Shorten the brief or file list to fit on the task card.");
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (!String.Equals(ProjectHandoffDirectory(project, false), directory, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The handoff folder changed while saving.");
                File.Move(temporary, cardPath);
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary) && ProjectHandoffDirectory(project, false) == directory) File.Delete(temporary);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            string prompt = "Follow the Goal, Files and optional Return in \"" + cardPath + "\". " +
                HandoffReplyKey + " Save it beside the card as \"" + resultName + "\".";
            return new HandoffCard { Folder = project, Path = cardPath, Prompt = prompt };
        }

        private static string FormatHandoffGoal(string brief)
        {
            return brief.StartsWith("Goal ", StringComparison.OrdinalIgnoreCase) ? brief : "Goal " + brief;
        }

        private static string CompactHandoff(string markdown)
        {
            const string briefHeading = "## Brief";
            const string filesHeading = "\n## Project files";
            int start = markdown.IndexOf(briefHeading, StringComparison.Ordinal);
            if (start < 0) throw new InvalidDataException("The card is missing its brief.");
            start += briefHeading.Length;
            int fileStart = markdown.LastIndexOf(filesHeading, StringComparison.Ordinal);
            string brief = (fileStart > start ? markdown.Substring(start, fileStart - start) : markdown.Substring(start)).Trim();
            if (brief.Length == 0) throw new InvalidDataException("Add a short task brief first.");
            string files = fileStart > start ? markdown.Substring(fileStart + filesHeading.Length).Trim() : "";
            return FormatHandoffGoal(brief) + (files.Length > 0 ? "\nFiles\n" + files : "");
        }

        private static string[] HandoffProjectFiles(string project, IEnumerable<string> paths)
        {
            string basePath = Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var references = new List<string>();
            foreach (string entry in paths)
            {
                string path = (entry ?? "").Trim().Trim('"');
                if (path.Length == 0) continue;
                string full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(basePath, path));
                if (!full.StartsWith(basePath, StringComparison.OrdinalIgnoreCase) || full.Length == basePath.Length ||
                    full.IndexOf(':', Path.GetPathRoot(full).Length) >= 0)
                    throw new IOException("Choose a file inside the working folder. " + path);
                if (!File.Exists(full)) throw new FileNotFoundException("The project file was not found. " + path);
                CheckHandoffPath(full);
                string relative = full.Substring(basePath.Length);
                if (!references.Contains(relative, StringComparer.OrdinalIgnoreCase)) references.Add(relative);
                if (references.Count > HandoffFilesLimit) throw new IOException("Choose up to " + HandoffFilesLimit + " project files per handoff.");
            }
            return references.ToArray();
        }

        private static string ProjectHandoffDirectory(string project, bool create)
        {
            CheckHandoffPath(project);
            string directory = Path.Combine(project, HandoffDirectory);
            if (!Directory.Exists(directory))
            {
                if (!create) throw new DirectoryNotFoundException("This project has no handoff cards yet.");
                Directory.CreateDirectory(directory);
            }
            CheckHandoffPath(directory);
            return directory;
        }

        private static void CheckHandoffPath(string path)
        {
            for (string current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Choose a local path without a symbolic link or junction. " + current);
            }
        }

        private void OpenHandoffResult()
        {
            string directory = ProjectHandoffDirectory(folder, false);
            using (var picker = new OpenFileDialog
            {
                Title = "Read a handoff result", Filter = "Handoff results (*.result.md)|*.result.md",
                CheckFileExists = true, InitialDirectory = directory, RestoreDirectory = true
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                string path = Path.GetFullPath(picker.FileName);
                if (!String.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase) || !HandoffResultName.IsMatch(Path.GetFileName(path)))
                    throw new IOException("Choose a result from this project's handoff folder.");
                CheckHandoffPath(path);
                string contents;
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new StreamReader(input, Encoding.UTF8))
                {
                    if (input.Length > 32768) throw new IOException("Open this result from the project folder to read the full file.");
                    contents = reader.ReadToEnd();
                }
                using (var view = new Form
                {
                    Text = "Handoff result", ClientSize = new Size(620, 380), MinimumSize = new Size(420, 260),
                    StartPosition = FormStartPosition.CenterParent, Padding = new Padding(15), Font = Font, BackColor = Background,
                    MaximizeBox = true, MinimizeBox = false
                })
                using (var result = new TextBox
                {
                    Dock = DockStyle.Fill, Text = contents, ReadOnly = true, Multiline = true,
                    ScrollBars = ScrollBars.Vertical, BackColor = InputColor, ForeColor = TextColor, AccessibleName = "Handoff result text"
                })
                {
                    view.Controls.Add(result);
                    result.Select(0, 0);
                    view.ShowDialog(this);
                }
            }
        }
    }
}
