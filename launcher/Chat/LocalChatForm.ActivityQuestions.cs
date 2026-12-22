using System;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private TableLayoutPanel activityQuestionArea;
        private Panel activityQuestionPanel;
        private Button activityQuestionToggle, activityQuestionSend;
        private TextBox activityQuestionDraft, activityQuestionTranscript;
        private Label activityQuestionStatus;
        private Label activityQuestionModelLabel;
        private CancellationTokenSource activityQuestionRun;
        private bool activityQuestionsOpen, activityQuestionPending, activityQuestionsOwnHost;
        private DateTime activityQuestionsUntil;
        private const string ActivityQuestionExamples =
            "Ask for a recap, what was verified, what is blocked, or a message you can send to steer the main AI.";
        private string activityTaskBrief, activityDirection, activityFiles, activityError;
        private string previousActivityQuestion, previousActivityAnswer;

        private Control BuildActivityQuestionArea(Control conversation)
        {
            activityQuestionArea = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 2, RowCount = 1 };
            activityQuestionArea.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            activityQuestionArea.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
            activityQuestionArea.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            activityQuestionArea.Controls.Add(conversation, 0, 0);

            activityQuestionPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10), Margin = new Padding(0, 7, 14, 7),
                BackColor = PanelColor, BorderStyle = BorderStyle.FixedSingle, Visible = false, AccessibleName = "Ask Activity sidebar" };
            activityQuestionArea.Controls.Add(activityQuestionPanel, 1, 0);
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
            activityQuestionPanel.Controls.Add(content);

            var heading = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 2, RowCount = 1 };
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 63));
            var title = MakeLabel("Ask Activity", TextColor);
            title.Font = roleFont;
            heading.Controls.Add(title, 0, 0);
            var close = MakeButton("Close", 63, false);
            close.AccessibleName = "Close Ask Activity sidebar";
            close.Dock = DockStyle.Fill;
            close.Margin = Padding.Empty;
            close.Click += delegate { ShowActivityQuestions(false); };
            heading.Controls.Add(close, 1, 0);
            content.Controls.Add(heading, 0, 0);
            activityQuestionModelLabel = MakeLabel(ActivityQuestionModelName() + " · Local activity", MutedColor);
            content.Controls.Add(activityQuestionModelLabel, 0, 1);

            activityQuestionTranscript = new TextBox
            {
                Dock = DockStyle.Fill, Margin = Padding.Empty, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                BackColor = Background, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle,
                AccessibleName = "Activity questions and answers",
                Text = ActivityQuestionExamples
            };
            content.Controls.Add(activityQuestionTranscript, 0, 2);
            activityQuestionStatus = MakeLabel("", MutedColor);
            activityQuestionStatus.AutoEllipsis = true;
            activityQuestionStatus.AccessibleName = "Activity answer status";
            content.Controls.Add(activityQuestionStatus, 0, 3);

            var composer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            composer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            composer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 65));
            activityQuestionDraft = new TextBox
            {
                Dock = DockStyle.Fill, Margin = new Padding(0, 4, 6, 0), MaxLength = ActivityModelHost.QuestionCharacters, BackColor = InputColor,
                ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Question about the main AI"
            };
            activityQuestionDraft.TextChanged += delegate { UpdateActivityQuestionControls(); };
            activityQuestionDraft.KeyDown += async (sender, key) =>
            {
                if (key.KeyCode != Keys.Enter) return;
                key.SuppressKeyPress = true;
                await AskActivityQuestionAsync();
            };
            composer.Controls.Add(activityQuestionDraft, 0, 0);
            activityQuestionSend = MakeButton("Ask", 65, true);
            activityQuestionSend.Dock = DockStyle.Fill;
            activityQuestionSend.Margin = new Padding(0, 2, 0, 2);
            activityQuestionSend.Click += async delegate { await AskActivityQuestionAsync(); };
            composer.Controls.Add(activityQuestionSend, 1, 0);
            content.Controls.Add(composer, 0, 4);
            UpdateActivityQuestionControls();
            return activityQuestionArea;
        }

        private void AddActivityQuestionButton(Control actions)
        {
            activityQuestionToggle = MakeButton("Ask Activity", 128, false);
            activityQuestionToggle.Dock = DockStyle.Left;
            activityQuestionToggle.Height = 30;
            activityQuestionToggle.Click += delegate { ShowActivityQuestions(!activityQuestionsOpen); };
            hints.SetToolTip(activityQuestionToggle, "Ask about progress, blockers, verification, or how to steer the main AI");
            actions.Controls.Add(activityQuestionToggle);
        }

        private void ShowActivityQuestions(bool show)
        {
            activityQuestionsOpen = show;
            activityQuestionArea.ColumnStyles[1].Width = show ? 300 : 0;
            activityQuestionPanel.Visible = show;
            activityQuestionToggle.Text = show ? "Hide Activity" : "Ask Activity";
            if (show) activityQuestionDraft.Focus();
            else
            {
                StopActivityQuestion();
                ReleaseActivityQuestions();
                activityQuestionToggle.Focus();
            }
        }

        private async System.Threading.Tasks.Task AskActivityQuestionAsync()
        {
            string question = activityQuestionDraft.Text.Trim();
            if (String.IsNullOrWhiteSpace(question) || activityQuestionPending || closing || updating || activityHost == null) return;
            var run = CancellationTokenSource.CreateLinkedTokenSource(activityLifetime.Token);
            activityQuestionRun = run;
            activityQuestionPending = true;
            UpdateActivityQuestionControls();
            string modelName = ActivityQuestionModelName();
            activityQuestionStatus.Text = modelName + " is reading the activity…";
            int snapshotVersion = activityVersion;
            string snapshot = ActivityQuestionSnapshot(true);
            try
            {
                activityQuestionsOwnHost = true;
                ApplyActivityModel();
                ShowActivityHelper(modelName + " · answering activity questions");
                AddActivityExchange("You", question);
                activityQuestionDraft.Clear();
                string answer = await activityHost.AnswerActivityAsync(question, snapshot, previousActivityQuestion,
                    previousActivityAnswer, run.Token);
                if (closing || activityQuestionRun != run) return;
                if (String.IsNullOrWhiteSpace(answer))
                {
                    AddActivityExchange("Live activity", ActivityFallback());
                    activityQuestionStatus.Text = modelName + " unavailable. Showing confirmed activity.";
                    ReleaseActivityQuestions();
                    return;
                }
                previousActivityQuestion = ActivitySnippet(question, 400, false);
                previousActivityAnswer = ActivitySnippet(answer, 500, false);
                AddActivityExchange(modelName, answer);
                activityQuestionStatus.Text = snapshotVersion == activityVersion ? "" : "Activity changed since you asked.";
                activityQuestionsUntil = DateTime.UtcNow.AddSeconds(60);
            }
            catch (Exception error)
            {
                if (!closing && activityQuestionRun == run)
                {
                    activityQuestionStatus.Text = modelName + " unavailable. Showing confirmed activity.";
                    AddActivityExchange("Live activity", ActivityFallback());
                    hints.SetToolTip(activityQuestionStatus, error.Message);
                    ReleaseActivityQuestions();
                }
            }
            finally
            {
                if (activityQuestionRun == run)
                {
                    activityQuestionRun = null;
                    activityQuestionPending = false;
                    UpdateActivityQuestionControls();
                }
                run.Dispose();
            }
        }

        private string ActivityQuestionSnapshot(bool detailed)
        {
            var snapshot = new StringBuilder("Confirmed state: ").Append(ConfirmedActivity());
            AppendActivityEvidence(snapshot, "App status", statusText, 130);
            if (approvals.Count > 0)
                AppendActivityEvidence(snapshot, "Action awaiting review", approvals.Peek().Name, 85);
            if (detailed)
            {
                AppendActivityEvidence(snapshot, "Main model", connectedModel, 95);
                if (turnClock.Elapsed > TimeSpan.Zero)
                    AppendActivityEvidence(snapshot, "Current or last work interval", turnClock.Elapsed.ToString(@"hh\:mm\:ss"), 12);
                int held = queuedPrompts.FindAll(item => item.Blocked && String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase)).Count;
                if (held > 0) snapshot.AppendLine().Append("Queued messages on hold: ").Append(held).Append('.');
            }
            AppendActivityEvidence(snapshot, "Latest reported error", activityError, detailed ? 350 : 180);
            AppendActivityEvidence(snapshot, "Recent tool results, oldest first", activity.RecentResults(), detailed ? 300 : 140, true);
            AppendActivityEvidence(snapshot, "User's task excerpt", activityTaskBrief, detailed ? 530 : 330);
            AppendActivityEvidence(snapshot, "User's latest steering", activityDirection, detailed ? 330 : 150);
            if (detailed) AppendActivityEvidence(snapshot, "Attached names, contents not inspected", activityFiles, 230);
            int replyBudget = detailed ? 900 : 310;
            if (reply.Length > 0)
                AppendActivityEvidence(snapshot, "Main AI's visible reply excerpt", reply.ToString(Math.Max(0, reply.Length - replyBudget),
                    Math.Min(replyBudget, reply.Length)), replyBudget, true);
            else if (detailed && !busy)
                AppendActivityEvidence(snapshot, "Most recent visible main AI reply", latestReply, replyBudget, true);
            int budget = detailed ? ActivityModelHost.AnswerContextCharacters : ActivityModelHost.UpdateContextCharacters;
            if (snapshot.Length > budget)
            {
                if (Char.IsHighSurrogate(snapshot[budget - 1])) budget--;
                snapshot.Length = budget;
            }
            return snapshot.ToString();
        }

        private static void AppendActivityEvidence(StringBuilder snapshot, string label, string value, int maximum, bool tail = false)
        {
            string excerpt = ActivitySnippet(value, maximum, tail);
            if (excerpt.Length > 0) snapshot.AppendLine().Append(label).Append(": ").Append(excerpt);
        }

        private static string ActivityFileNames(string[] paths)
        {
            if (paths == null || paths.Length == 0) return null;
            var names = new string[Math.Min(paths.Length, 4)];
            for (int i = 0; i < names.Length; i++)
            {
                string path = (paths[i] ?? "").TrimEnd('\\', '/');
                names[i] = ActivitySnippet(path.Substring(Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/')) + 1), 48, false);
            }
            return String.Join(", ", names) + (paths.Length > names.Length ? " (+" + (paths.Length - names.Length) + " more)" : "");
        }

        private string ConfirmedActivity()
        {
            string[] lines = activity.Lines(CurrentQueueCount());
            return lines[lines.Length - 1];
        }

        private string ActivityFallback()
        {
            var snapshot = new StringBuilder(ConfirmedActivity());
            if (approvals.Count > 0) AppendActivityEvidence(snapshot, "Action awaiting review", approvals.Peek().Name, 85);
            AppendActivityEvidence(snapshot, "Latest reported error", activityError, 225);
            AppendActivityEvidence(snapshot, "Recent tool results", activity.RecentResults(), 190, true);
            return snapshot.ToString();
        }

        private string[] ActivityUpdateEvidence()
        {
            var evidence = new System.Collections.Generic.List<string>(4);
            if (!String.IsNullOrEmpty(activityError)) evidence.Add("Reported error: " + ClipInlineSummary(activityError, 110));
            if (!String.IsNullOrEmpty(activityDirection)) evidence.Add("Latest direction: " + ClipInlineSummary(activityDirection, 108));
            if (!String.IsNullOrEmpty(activityTaskBrief)) evidence.Add("Task: " + ClipInlineSummary(activityTaskBrief, 120));
            if (!String.IsNullOrEmpty(activity.LastResult)) evidence.Add("Latest tool result: " + activity.LastResult);
            return evidence.ToArray();
        }

        private static string ActivitySnippet(string value, int maximum, bool tail)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            if (value.Length > maximum)
                value = tail ? value.Substring(value.Length - maximum) : value.Substring(0, maximum);
            var result = new StringBuilder(value.Length);
            for (int index = 0; index < value.Length; index++)
            {
                char c = value[index];
                if (Char.IsHighSurrogate(c))
                {
                    if (index + 1 < value.Length && Char.IsLowSurrogate(value[index + 1])) result.Append(c).Append(value[++index]);
                }
                else if (!Char.IsLowSurrogate(c)) result.Append(Char.IsControl(c) ? ' ' : c);
            }
            return result.ToString().Trim();
        }

        private void AddActivityExchange(string name, string message)
        {
            if (activityQuestionTranscript.TextLength > 10000) activityQuestionTranscript.Clear();
            activityQuestionTranscript.AppendText("\r\n\r\n" + name + "\r\n" + message);
            activityQuestionTranscript.ScrollToCaret();
        }

        private void UpdateActivityQuestionControls()
        {
            if (activityQuestionSend != null && !activityQuestionSend.IsDisposed)
                activityQuestionSend.Enabled = !closing && !updating && !activityQuestionPending && !String.IsNullOrWhiteSpace(activityQuestionDraft.Text);
        }

        private void StopActivityQuestion()
        {
            if (activityQuestionRun == null) return;
            var run = activityQuestionRun;
            activityQuestionRun = null;
            activityQuestionPending = false;
            run.Cancel();
            if (!closing && !activityQuestionStatus.IsDisposed)
            {
                activityQuestionStatus.Text = "Question canceled.";
                UpdateActivityQuestionControls();
            }
        }

        private void ReleaseActivityQuestions()
        {
            if (!activityQuestionsOwnHost) return;
            activityQuestionsOwnHost = false;
            if (activityHost == null || closing) return;
            ApplyActivityModel();
            activityReleaseAt = DateTime.UtcNow;
            ShowActivityHelper(String.IsNullOrEmpty(activitySelection) ? "" : "Status helper ready · " + ActivityModelName());
        }

        private void ClearActivityQuestions()
        {
            StopActivityQuestion();
            ReleaseActivityQuestions();
            previousActivityQuestion = previousActivityAnswer = activityTaskBrief = activityDirection = activityFiles = activityError = null;
            activityQuestionStatus.Text = "";
            activityQuestionDraft.Clear();
            activityQuestionTranscript.Text = ActivityQuestionExamples;
        }
    }
}
