using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal static class Program
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        internal static readonly int OpenTabMessage = RegisterWindowMessage("LocalAI.Agent.OpenTab.v1");

        private static bool OpenExisting(string executablePath, string tab)
        {
            if (OpenTabMessage == 0) return false;
            using (var self = Process.GetCurrentProcess())
            {
                foreach (var candidate in Process.GetProcessesByName(self.ProcessName))
                {
                    using (candidate)
                    {
                        try
                        {
                            if (candidate.Id == self.Id || !String.Equals(candidate.MainModule.FileName, executablePath, StringComparison.OrdinalIgnoreCase)) continue;
                            IntPtr window = candidate.MainWindowHandle;
                            int index = tab == "importer" ? 2 : tab == "models" ? 1 : 0;
                            if (window != IntPtr.Zero && PostMessage(window, OpenTabMessage, new IntPtr(index), IntPtr.Zero))
                            {
                                SetForegroundWindow(window);
                                return true;
                            }
                        }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
                }
            }
            return false;
        }

        [STAThread]
        private static void Main(string[] args)
        {
            if ((args.Length == 2 || args.Length == 3) && args[0] == "--handoff-mcp")
            {
                if (args.Length == 3 && args[2] != "--local-helper") { Environment.ExitCode = 2; return; }
                Environment.ExitCode = AssistantHandoffMcp.Run(args[1], args.Length == 3);
                return;
            }
            SetCurrentProcessExplicitAppUserModelID("LocalAI.Agent");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                string root = AppDomain.CurrentDomain.BaseDirectory;
                string initialTab = args.Length == 1 && args[0] == "--importer" ? "importer" :
                    args.Length == 1 && args[0] == "--models" ? "models" : null;
                if ((args.Length == 0 || initialTab != null) && OpenExisting(Application.ExecutablePath, initialTab)) return;
                UpdateHandoff handoff = initialTab == null ? LauncherUpdate.ReadHandoff(root, args) : null;
                var form = new LocalChatForm(root, handoff, initialTab);
                if (handoff != null) form.Shown += delegate { LauncherUpdate.ConfirmHandoff(root, args); };
                Application.Run(form);
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "Could not open Local AI", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    internal sealed partial class LocalChatForm : Form
    {
        private static readonly Color Background = Color.FromArgb(18, 15, 31);
        private static readonly Color PanelColor = Color.FromArgb(28, 24, 47);
        private static readonly Color InputColor = Color.FromArgb(39, 32, 62);
        private static readonly Color TextColor = Color.FromArgb(249, 245, 255);
        private static readonly Color MutedColor = Color.FromArgb(210, 198, 232);
        private static readonly Color AccentColor = Color.FromArgb(205, 177, 255);
        private static readonly Color ReviewColor = Color.FromArgb(60, 43, 29);
        private static readonly Color ReviewText = Color.FromArgb(255, 228, 180);

        private readonly string root;
        private string folder;
        private readonly TableLayoutPanel layout;
        private readonly StableChatTranscript transcript;
        private readonly Button latestButton;
        private readonly Timer streamPaint = new Timer { Interval = 75 };
        private readonly System.Text.StringBuilder pendingReplyText = new System.Text.StringBuilder();
        private readonly TextBox draft;
        private readonly Label folderLabel;
        private readonly Label modelLabel;
        private readonly Label statusLabel;
        private readonly Label rateLabel;
        private readonly Label tokenCountLabel;
        private readonly Panel welcome;
        private readonly Panel approvalPanel;
        private readonly Label approvalTitle;
        private readonly TextBox approvalDetails;
        private readonly Button updateButton;
        private readonly Button chooseFolderButton;
        private readonly Button newChatButton;
        private readonly Button sendButton;
        private readonly Button stopButton;
        private readonly Button pauseButton;
        private readonly Button steerButton;
        private readonly TableLayoutPanel attachmentBar;
        private readonly Button micButton;
        private readonly Button speakButton;
        private readonly Button copyButton;
        private readonly FlowLayoutPanel attachmentStrip;
        private readonly Label attachmentHint;
        private readonly Button addFilesButton;
        private readonly Button clearFilesButton;
        private readonly Button queuedButton;
        private readonly ContextMenuStrip queueMenu = new ContextMenuStrip();
        private readonly List<string> attachments = new List<string>();
        private readonly List<QueuedPrompt> queuedPrompts = new List<QueuedPrompt>();
        private readonly ToolTip hints = new ToolTip();
        private readonly Timer modelRefresh = new Timer { Interval = 2000 };
        private readonly Timer busyRefresh = new Timer { Interval = 1000 };
        private readonly Timer queuedSteerTimer = new Timer { Interval = 400 };
        private readonly Stopwatch turnClock = new Stopwatch();
        private readonly JavaScriptSerializer settingsJson = new JavaScriptSerializer();
        private readonly Font roleFont = new Font("Segoe UI Semibold", 10f);
        private readonly Font bodyFont = new Font("Segoe UI", 12.5f);
        private readonly Font titleFont = LocalBrand.HeadingFont(30f);
        private readonly Queue<ToolApproval> approvals = new Queue<ToolApproval>();
        private readonly System.Text.StringBuilder reply = new System.Text.StringBuilder();
        private AgentSession session;
        private GenerationMeter generationMeter;
        private int meterEpoch;
        private volatile int turnSerial;
        private IChatDictation dictation;
        private SpeechSynthesizer speaker;
        private Prompt spokenPrompt;
        private string latestReply = "";
        private string selectedModel;
        private string connectedModel;
        private string displayedApprovalId;
        private string sentDraft;
        private string[] sentAttachments;
        private int attachmentRevision;
        private int sentAttachmentRevision;
        private string statusText = "Ready to chat";
        private bool busy;
        private bool stoppingTurn;
        private bool pausingTurn;
        private bool pauseFinishedReceived;
        private string pauseFinishedError;
        private bool turnActionApproved;
        private bool stoppingMic;
        private bool heardSpeech;
        private bool readingAloud;
        private bool closing;
        private bool updating;
        private bool handoffConfirmed;
        private string availableUpdate;
        private string pendingUpdate;
        private QueuedPrompt pendingQueueDirection;
        private bool applyingQueuedDirection;
        private bool resumePausedAfterUpdate;
        private DateTime nextUpdateCheck;
        private QueuedPrompt activePrompt;
        private string pausedBatch;

        private sealed class QueuedPrompt
        {
            internal string Folder;
            internal string Prompt;
            internal string Draft;
            internal string[] Paths;
            internal bool FallbackAttempted;
            internal string Batch, Label;
            internal bool Blocked;
        }

        public LocalChatForm(string root, UpdateHandoff handoff = null, string initialTab = null)
        {
            this.root = root;
            RestorePhoneChatOnOpen(ref handoff);
            folder = handoff != null ? handoff.Folder : AgentSession.FindPausedFolder(root) ?? Path.Combine(root, "Work");
            Directory.CreateDirectory(folder);

            Text = "Local AI Chat";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(930, 740);
            MinimumSize = new Size(670, 550);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Background;
            ForeColor = TextColor;
            Font = new Font("Segoe UI", 10f);
            InitializeVisuals();

            layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 165));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 208));

            var header = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, BackColor = PanelColor, ColumnCount = 2,
                RowCount = 5, Margin = Padding.Empty, Padding = new Padding(22, 12, 22, 9)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 342));
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 29));
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(header, 0, 0);

            var title = BuildBrandTitle("Local AI", LocalBrand.HeadingFont(23f));
            var titleRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            titleRow.Controls.Add(title, 0, 0);
            updateButton = MakeButton("Update", 85, false);
            updateButton.Visible = false;
            updateButton.AccessibleName = "Install the available chat update";
            updateButton.Click += delegate { RequestUpdate(); };
            hints.SetToolTip(updateButton, "Install the update when this reply and any dictation finish.");
            titleRow.Controls.Add(updateButton, 1, 0);
            header.Controls.Add(titleRow, 0, 0);
            folderLabel = MakeLabel(folder, MutedColor);
            folderLabel.AutoEllipsis = true;
            folderLabel.AccessibleName = "Working folder";
            header.Controls.Add(folderLabel, 0, 1);

            var headerActions = MakeActions();
            headerActions.FlowDirection = FlowDirection.RightToLeft;
            header.Controls.Add(headerActions, 1, 0);
            chooseFolderButton = MakeButton("Choose folder", 118, false);
            var openFolder = MakeButton("Open folder", 105, false);
            newChatButton = MakeButton("New chat", 92, false);
            chooseFolderButton.Click += delegate { ChooseFolder(); };
            openFolder.Click += delegate { OpenFolder(); };
            newChatButton.Click += delegate { StartNewChat(); };
            headerActions.Controls.Add(chooseFolderButton);
            headerActions.Controls.Add(openFolder);
            headerActions.Controls.Add(newChatButton);
            hints.SetToolTip(openFolder, "Open the working folder in File Explorer");

            statusLabel = MakeLabel("Ready to chat", AccentColor);
            statusLabel.AutoEllipsis = true;
            statusLabel.TextAlign = ContentAlignment.MiddleRight;
            statusLabel.AccessibleName = "Chat status";
            header.Controls.Add(statusLabel, 1, 1);
            modelLabel = MakeLabel("Model selection unavailable", MutedColor);
            modelLabel.AutoEllipsis = true;
            modelLabel.AccessibleName = "Chat model";
            header.Controls.Add(modelLabel, 0, 2);
            rateLabel = MakeLabel("", MutedColor);
            rateLabel.Font = roleFont;
            rateLabel.AccessibleName = "Generation speed";
            header.Controls.Add(rateLabel, 0, 3);
            header.SetColumnSpan(rateLabel, 2);
            tokenCountLabel = MakeLabel("", MutedColor);
            tokenCountLabel.AccessibleName = "Token counts";
            header.Controls.Add(tokenCountLabel, 0, 4);
            header.SetColumnSpan(tokenCountLabel, 2);
            BuildActivityLine(header);
            RefreshOutputRates();

            var conversation = new Panel { Dock = DockStyle.Fill, Padding = new Padding(24, 15, 24, 14), Margin = Padding.Empty };
            SetUpLoadingPanel();
            var conversationArea = BuildActivityQuestionArea(conversation);
            layout.Controls.Add(conversationArea, 0, 2);
            transcript = new StableChatTranscript
            {
                Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Background,
                ForeColor = TextColor, Font = bodyFont, ReadOnly = true, DetectUrls = false,
                ScrollBars = RichTextBoxScrollBars.Vertical, AccessibleName = "Conversation"
            };
            conversation.Controls.Add(transcript);
            var readingActions = new Panel { Dock = DockStyle.Bottom, Height = 32 };
            conversation.Controls.Add(readingActions);
            latestButton = MakeButton("Jump to latest", 128, false);
            latestButton.Dock = DockStyle.Right;
            latestButton.Height = 30;
            latestButton.Enabled = false;
            latestButton.Click += delegate { FlushReplyText(); transcript.GoToEnd(); };
            readingActions.Controls.Add(latestButton);
            AddActivityQuestionButton(readingActions);
            transcript.ViewChanged += delegate { latestButton.Enabled = transcript.TextLength > 0 && !transcript.IsAtEnd; };
            streamPaint.Tick += delegate { FlushReplyText(); };

            welcome = new Panel { Dock = DockStyle.Fill, BackColor = Background, Padding = new Padding(22, 22, 22, 6) };
            var welcomeTitle = MakeLabel("What would you like to do?", TextColor);
            welcomeTitle.Font = titleFont;
            welcomeTitle.Dock = DockStyle.Top;
            welcomeTitle.Height = 61;
            var welcomeHint = MakeLabel("Try: Show me the files in this folder.", MutedColor);
            welcomeHint.Font = bodyFont;
            welcomeHint.Dock = DockStyle.Top;
            welcomeHint.Height = 39;
            hints.SetToolTip(welcomeHint, "You can also drop files into this chat, then type what you want the AI to do with them.");
            welcome.Controls.Add(welcomeHint);
            welcome.Controls.Add(welcomeTitle);
            conversation.Controls.Add(welcome);
            welcome.BringToFront();

            approvalPanel = new Panel { Dock = DockStyle.Fill, BackColor = ReviewColor, Margin = new Padding(22, 0, 22, 10), Padding = new Padding(12, 4, 12, 3), Visible = false };
            layout.Controls.Add(approvalPanel, 0, 3);
            var approvalLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            approvalLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            approvalLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            approvalLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            approvalLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 41));
            approvalPanel.Controls.Add(approvalLayout);
            approvalTitle = MakeLabel("Review this action", ReviewText);
            approvalTitle.AccessibleName = "Permission request";
            approvalTitle.Font = roleFont;
            approvalLayout.Controls.Add(approvalTitle, 0, 0);
            approvalDetails = new TextBox
            {
                Dock = DockStyle.Fill, BackColor = Background, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle,
                ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 10f),
                AccessibleName = "Action details", Margin = Padding.Empty
            };
            approvalLayout.Controls.Add(approvalDetails, 0, 1);
            var approvalActions = MakeActions();
            approvalLayout.Controls.Add(approvalActions, 0, 2);
            var allowButton = MakeButton("Allow once", 111, true);
            var denyButton = MakeButton("Deny", 77, false);
            allowButton.Click += delegate { Respond(true); };
            denyButton.Click += delegate { Respond(false); };
            approvalActions.Controls.Add(allowButton);
            approvalActions.Controls.Add(denyButton);

            var composer = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, BackColor = PanelColor, ColumnCount = 2, RowCount = 3,
                Margin = Padding.Empty, Padding = new Padding(22, 14, 22, 12)
            };
            composer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            composer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 225));
            composer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            composer.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            composer.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
            layout.Controls.Add(composer, 0, 4);

            var draftPanel = new LocalRoundedComposer
            {
                Dock = DockStyle.Fill, FillColor = InputColor, OutlineColor = Color.FromArgb(110, 92, 148),
                BackColor = PanelColor, Margin = Padding.Empty, Padding = new Padding(13, 7, 13, 8),
                ColumnCount = 1, RowCount = 2
            };
            draftPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            draftPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            draftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            composer.Controls.Add(draftPanel, 0, 0);
            composer.SetColumnSpan(draftPanel, 2);
            draft = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true,
                ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                BackColor = InputColor, ForeColor = TextColor, Font = bodyFont, Margin = Padding.Empty,
                AccessibleName = "Message Local AI", AccessibleDescription = "Enter sends. Shift plus Enter adds a new line."
            };
            var draftHint = MakeLabel("Message", MutedColor);
            draftActivityHint = draftHint;
            draftHint.AutoEllipsis = true;
            draftHint.Font = roleFont;
            draftHint.BackColor = InputColor;
            draftHint.Cursor = Cursors.IBeam;
            draftHint.Click += delegate { draft.Focus(); };
            draftPanel.Controls.Add(draftHint, 0, 0);
            draftPanel.Controls.Add(draft, 0, 1);
            draft.TextChanged += delegate { UpdateActions(); };
            draft.KeyDown += DraftKeyDown;

            attachmentBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1,
                Margin = Padding.Empty, Padding = new Padding(0, 5, 0, 0)
            };
            attachmentBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
            attachmentBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            attachmentBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
            attachmentBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
            attachmentBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
            attachmentBar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            composer.Controls.Add(attachmentBar, 0, 1);
            composer.SetColumnSpan(attachmentBar, 2);
            addFilesButton = MakeButton("Add files", 97, false);
            addFilesButton.Height = 29;
            addFilesButton.Margin = new Padding(0, 0, 8, 0);
            addFilesButton.Click += delegate { ChooseFiles(); };
            attachmentBar.Controls.Add(addFilesButton, 0, 0);
            hints.SetToolTip(addFilesButton, "Add or drop local files and folders. Use Steer to give them to the current task or Send to use them in a new message. Tool actions still ask for approval.");
            attachmentStrip = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true,
                FlowDirection = FlowDirection.LeftToRight, Margin = Padding.Empty, Padding = Padding.Empty,
                AccessibleName = "Files attached to the next message"
            };
            attachmentBar.Controls.Add(attachmentStrip, 1, 0);
            attachmentHint = new Label
            {
                Text = "Drop files or folders here", AutoSize = true,
                ForeColor = MutedColor, Margin = new Padding(1, 5, 0, 0)
            };
            attachmentStrip.Controls.Add(attachmentHint);
            clearFilesButton = MakeButton("Clear files", 88, false);
            clearFilesButton.Height = 29;
            clearFilesButton.Margin = Padding.Empty;
            clearFilesButton.Click += delegate { ClearAttachments(true); };
            steerButton = MakeButton("Steer", 77, true);
            steerButton.Height = 29;
            steerButton.Margin = new Padding(0, 0, 8, 0);
            steerButton.AccessibleName = "Steer the current task";
            steerButton.Click += delegate { SteerCurrentTask(); };
            queuedButton = MakeButton("Queue (0)", 117, false);
            queuedButton.Height = 29;
            queuedButton.Margin = new Padding(0, 0, 8, 0);
            queuedButton.Click += delegate { ShowQueueMenu(); };
            attachmentBar.Controls.Add(steerButton, 2, 0);
            attachmentBar.Controls.Add(queuedButton, 3, 0);
            attachmentBar.Controls.Add(clearFilesButton, 4, 0);

            var utilityActions = MakeActions();
            composer.Controls.Add(utilityActions, 0, 2);
            speakButton = MakeButton("Read aloud", 96, false);
            speakButton.Click += delegate { ToggleSpeaking(); };
            utilityActions.Controls.Add(speakButton);
            copyButton = MakeButton("Copy reply", 90, false);
            copyButton.Click += delegate { CopyReply(); };
            utilityActions.Controls.Add(copyButton);
            pauseButton = MakeButton("Pause", 80, false);
            pauseButton.Click += delegate { PauseOrResume(); };
            utilityActions.Controls.Add(pauseButton);
            stopButton = MakeButton("Stop", 78, false);
            stopButton.Click += delegate { StopTurn(); };
            utilityActions.Controls.Add(stopButton);

            var sendActions = MakeActions();
            sendActions.FlowDirection = FlowDirection.RightToLeft;
            composer.Controls.Add(sendActions, 1, 2);
            sendButton = MakeButton("Send", 89, true);
            sendButton.Click += delegate { SendDraft(); };
            micButton = MakeButton("Dictate", 105, false);
            micButton.AccessibleName = "Dictate with the microphone";
            micButton.Click += delegate { ToggleDictation(); };
            sendActions.Controls.Add(sendButton);
            sendActions.Controls.Add(micButton);
            hints.SetToolTip(sendButton, "Send your message (Enter)");
            hints.SetToolTip(micButton, "Record a message and add the local transcript to your draft. Review it before sending.");
            hints.SetToolTip(speakButton, "Read the latest response aloud");
            hints.SetToolTip(copyButton, "Copy the latest response");
            hints.SetToolTip(stopButton, "Stop the current response");
            hints.SetToolTip(pauseButton, "Save this task so you can resume it later, even after closing the app.");
            SetUpModelTabs(initialTab);

            Activated += delegate { RefreshSelectedModel(); RefreshAvailableUpdate(); };
            Shown += delegate { if (initialTab == null) draft.Select(); RefreshModelCatalog(); RefreshAvailableUpdate(); RefreshModelLoading(); modelRefresh.Start(); BeginInvoke((Action)delegate { ContinueAfterOpen(handoff != null && handoff.ResumePausedAfterUpdate); }); };
            modelRefresh.Tick += delegate { RefreshSelectedModel(); RefreshAvailableUpdate(); RefreshModelLoading(); };
            busyRefresh.Tick += delegate { RefreshStatusText(); };
            queuedSteerTimer.Tick += delegate { ApplyPendingQueueDirection(); };
            ResetSession();
            if (handoff == null) RestorePausedView();
            else RestoreHandoff(handoff);
            UpdateActions();
            if (phoneStore != null) StartPhoneAutosave();
        }

        private static Label MakeLabel(string text, Color color)
        {
            return new Label { Text = text, ForeColor = color, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty };
        }

        private static FlowLayoutPanel MakeActions()
        {
            return new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
        }

        private static Button MakeButton(string text, int width, bool primary)
        {
            var button = new LocalActionButton
            {
                Text = text, AutoEllipsis = true, Width = width, Height = 34, Margin = new Padding(0, 5, 8, 0),
                FlatStyle = FlatStyle.Flat, BackColor = primary ? AccentColor : InputColor,
                ForeColor = primary ? Background : TextColor, Cursor = Cursors.Hand, UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? AccentColor : Color.FromArgb(90, 74, 118);
            return button;
        }

        private void Dispatch(Action action)
        {
            if (closing || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private void ResetSession()
        {
            var previous = session;
            session = null;
            if (previous != null) previous.Dispose();
            LoadFolderPermissions();
            connectedModel = null;
            var selected = new AgentSession(root, folder);
            session = selected;
            SetChatProjectApproval(selected.ChatProjectApproval);
            ApplyFolderPermissions();
            selected.TextReceived += text =>
            {
                int serial = turnSerial;
                Dispatch(delegate { if (session == selected && busy && turnSerial == serial) ReceiveText(text); });
            };
            selected.ModelConnected += model => Dispatch(delegate
            {
                if (session != selected) return;
                connectedModel = model;
                RefreshSelectedModel();
            });
            selected.ConversationReset += model => Dispatch(delegate
            {
                if (session != selected || !busy || String.IsNullOrWhiteSpace(model)) return;
                AppendText("\r\n\r\nStarted a fresh model session with " + model + ". Your messages remain visible above.", roleFont, MutedColor);
            });
            selected.StatusChanged += status =>
            {
                int serial = turnSerial;
                Dispatch(delegate
                {
                    if (session == selected && turnSerial == serial && busy && !stoppingTurn && !pausingTurn && approvals.Count == 0 && !String.IsNullOrWhiteSpace(status))
                        SetStatus(status, MutedColor);
                });
            };
            selected.ToolActivity += (tool, success) =>
            {
                int serial = turnSerial;
                Dispatch(delegate
                {
                    if (session != selected || turnSerial != serial || !busy || pausingTurn || stoppingTurn) return;
                    if (success.HasValue)
                    {
                        activity.RecordResult(tool, success.Value);
                        if (approvals.Count > 0) activity.Change(AgentActivityPhase.Approval);
                        ShowActivity();
                    }
                    else if (approvals.Count == 0) ChangeActivity(AgentActivityPhase.Tool, tool);
                });
            };
            selected.ApprovalRequested += approval =>
            {
                int serial = turnSerial;
                Dispatch(delegate
                {
                    if (session != selected || turnSerial != serial || !busy || stoppingTurn || pausingTurn || approval == null) return;
                    approvals.Enqueue(approval);
                    ShowCurrentApproval();
                    UpdateActions();
                });
            };
            selected.ApprovalDismissed += id =>
            {
                int serial = turnSerial;
                Dispatch(delegate
                {
                    if (session != selected || turnSerial != serial || approvals.Count == 0) return;
                    int count = approvals.Count;
                    for (int i = 0; i < count; i++)
                    {
                        ToolApproval approval = approvals.Dequeue();
                        if (approval.Id != id) approvals.Enqueue(approval);
                    }
                    if (approvals.Count == 0 && busy && !stoppingTurn) SetStatus("Working on it\u2026", MutedColor);
                    ShowCurrentApproval();
                    UpdateActions();
                });
            };
            selected.TurnFinished += error =>
            {
                int serial = turnSerial;
                Dispatch(delegate { if (session == selected && busy && turnSerial == serial) FinishTurn(error); });
            };
            hints.SetToolTip(folderLabel, folder);
            RefreshSelectedModel();
        }

        private void RefreshSelectedModel()
        {
            try
            {
                if (computeSelected) selectedModel = ComputePair.ApiAlias;
                else
                {
                string path = Path.Combine(root, "config.json");
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    var settings = settingsJson.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                    object model;
                    selectedModel = settings != null && settings.TryGetValue("modelName", out model) ? model as string : null;
                }
                }
            }
            catch (IOException) { /* Keep the current display while the model picker replaces the file. */ }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }

            string description;
            if (!String.IsNullOrWhiteSpace(connectedModel))
            {
                description = "Chat model  \u2022  " + ComputeModelLabel(connectedModel);
                if (!String.IsNullOrWhiteSpace(selectedModel) && !String.Equals(selectedModel, connectedModel, StringComparison.Ordinal))
                    description += "   |   New selection  \u2022  " + ComputeModelLabel(selectedModel);
            }
            else description = String.IsNullOrWhiteSpace(selectedModel) ? "Model selection unavailable" : "Selected model  \u2022  " + ComputeModelLabel(selectedModel);

            if (modelLabel.Text == description) return;
            modelLabel.Text = description;
            hints.SetToolTip(modelLabel, description);
        }

        private void RefreshAvailableUpdate()
        {
            DateTime now = DateTime.UtcNow;
            if (pendingUpdate != null || updating || closing || now < nextUpdateCheck) return;
            nextUpdateCheck = now.AddSeconds(10);
            try { availableUpdate = LauncherUpdate.FindNewerBuild(root); }
            catch (Exception error)
            {
                availableUpdate = null;
                if (!busy && dictation == null && statusText == "Ready to chat") SetStatus("Could not check for an update: " + error.Message, ReviewText);
            }
            UpdateUpdateButton();
        }

        private void RequestUpdate()
        {
            if (availableUpdate == null || pendingUpdate != null || updating || transferringModel || closing) return;
            ClearPendingQueueDirection();
            pendingUpdate = availableUpdate;
            resumePausedAfterUpdate = busy || (session != null && session.CanSafelyResumePausedTurn);
            UpdateActions();
            RefreshStatusText();
            StartPendingUpdate();
        }

        private bool StartPendingUpdate()
        {
            if (pendingUpdate == null) return false;
            if (!busy && dictation == null && !updating && !switchingModel && !transferringModel && !importer.IsImporting && !closing) ApplyPendingUpdateAsync();
            return true;
        }

        private async void ApplyPendingUpdateAsync()
        {
            string executable = pendingUpdate;
            pendingUpdate = null;
            updating = true;
            ChangeActivity(AgentActivityPhase.Updating);
            queueMenu.Close();
            SetStatus("Installing chat update\u2026", AccentColor);
            UpdateActions();
            try
            {
                var state = CaptureChatHandoff();
                state.ResumePausedAfterUpdate = resumePausedAfterUpdate && session != null && session.CanSafelyResumePausedTurn;
                resumePausedAfterUpdate = false;
                if (session != null) state.Session = await session.WaitForUpdateAsync();
                if (phoneStore != null) SavePhoneChatForClose();
                await LauncherUpdate.LaunchAsync(root, executable, state);
                handoffConfirmed = true;
                Close();
            }
            catch (Exception error)
            {
                updating = false;
                ChangeActivity(AgentActivityPhase.NeedsAttention);
                ChatErrorLog.Record(root, "App update", error.Message);
                SetStatus("Could not update: " + error.Message, ReviewText);
                UpdateActions();
                StartNextQueued();
            }
        }

        private UpdateHandoff CaptureChatHandoff()
        {
            FlushReplyText();
            return new UpdateHandoff
            {
                Folder = folder, Draft = draft.Text, TranscriptRtf = transcript.Rtf, LatestReply = latestReply,
                ApproveChatProjectActions = approveChatProjectActions.Checked, PausedBatch = pausedBatch,
                PhoneChatId = phoneStore == null ? null : phoneConversation, PhoneChatRevision = phoneRevision,
                Attachments = attachments.ToArray(), Queue = queuedPrompts.ConvertAll(item => new UpdateQueuedPrompt
                {
                    Folder = item.Folder, Prompt = item.Prompt, Draft = item.Draft, Paths = item.Paths,
                    Batch = item.Batch, Label = item.Label, Blocked = item.Blocked
                }).ToArray()
            };
        }

        private void RestoreHandoff(UpdateHandoff state)
        {
            SetChatProjectApproval(session.CanEnableFolderPermissions && (session.PausedChatProjectApproval ?? state.ApproveChatProjectActions));
            ApplyFolderPermissions();
            pausedBatch = state.PausedBatch;
            if (!String.IsNullOrEmpty(state.TranscriptRtf)) transcript.Rtf = state.TranscriptRtf;
            welcome.Visible = transcript.TextLength == 0;
            transcript.GoToEnd();
            latestReply = state.LatestReply ?? "";
            draft.Text = state.Draft ?? "";
            draft.Select(draft.TextLength, 0);
            if (state.Attachments != null) attachments.AddRange(state.Attachments);
            if (state.Queue != null)
            {
                foreach (UpdateQueuedPrompt item in state.Queue)
                    queuedPrompts.Add(new QueuedPrompt { Folder = item.Folder, Prompt = item.Prompt, Draft = item.Draft, Paths = item.Paths ?? new string[0],
                        Batch = item.Batch, Label = item.Label, Blocked = item.Blocked });
            }
            RefreshAttachments();

            if (HasPausedTask)
            {
                ChangeActivity(AgentActivityPhase.Paused);
                if (transcript.TextLength == 0) RestorePausedView();
                else reply.Append(session.PausedOutput);
                SetStatus("Updated · paused task ready to resume", AccentColor);
            }
            else SetStatus("Updated · ready to chat", AccentColor);

            if (state.Session != null)
            {
                try { session.RestoreUpdateSession(state.Session); }
                catch (Exception error) { SetStatus("Updated. Could not restore model session: " + error.Message, ReviewText); }
            }
        }

        private void StartNewChat()
        {
            if (pendingUpdate != null || updating || switchingModel || transferringModel || pausingTurn) return;
            if (busy && MessageBox.Show(this, "Stop the current task and start a new chat?", "New chat", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            if (!busy && HasPausedTask)
            {
                if (MessageBox.Show(this, "Discard the paused task and start a new chat?", "New chat", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                try { session.DiscardPausedTurn(); }
                catch (Exception error) { SetStatus("Could not discard the paused task. " + error.Message, ReviewText); return; }
            }
            ClearChat();
        }

        private void ChooseFolder()
        {
            if (pendingUpdate != null || updating || switchingModel || transferringModel || pausingTurn) return;
            using (var picker = new FolderBrowserDialog { Description = "Choose a folder for this chat.", SelectedPath = folder, ShowNewFolderButton = true })
            {
                if (picker.ShowDialog(this) != DialogResult.OK || String.Equals(folder, picker.SelectedPath, StringComparison.OrdinalIgnoreCase)) return;
                if (busy && MessageBox.Show(this, "Stop the current task and start a chat in the new folder?", "Choose folder", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
                StartNewPhoneConversation();
                ClosePhoneListener();
                folder = picker.SelectedPath;
                folderLabel.Text = folder;
                ClearChat(false);
            }
        }

        private void OpenFolder()
        {
            try
            {
                if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
                using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { }
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Could not open the working folder", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ChooseFiles()
        {
            if (updating) return;
            using (var picker = new OpenFileDialog
            {
                Title = "Add files to your next message", Multiselect = true,
                Filter = "All files (*.*)|*.*", CheckFileExists = true,
                RestoreDirectory = true, InitialDirectory = folder
            })
            {
                if (picker.ShowDialog(this) == DialogResult.OK) AddAttachments(picker.FileNames);
            }
        }

        private void EnableFileDrop(Control surface)
        {
            surface.AllowDrop = true;
            surface.DragEnter += FileDragEnter;
            surface.DragDrop += FilesDropped;
            foreach (Control child in surface.Controls) EnableFileDrop(child);
        }

        private void FileDragEnter(object sender, DragEventArgs drag)
        {
            drag.Effect = !updating && drag.Data != null && drag.Data.GetDataPresent(DataFormats.FileDrop, false)
                && (drag.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void FilesDropped(object sender, DragEventArgs drag)
        {
            if (updating || drag.Data == null || !drag.Data.GetDataPresent(DataFormats.FileDrop, false)) return;
            var paths = drag.Data.GetData(DataFormats.FileDrop, false) as string[];
            if (paths != null) AddAttachments(paths);
        }

        private void AddAttachments(IEnumerable<string> paths)
        {
            var invalid = new List<string>();
            bool changed = false;
            foreach (string path in paths)
            {
                string fullPath;
                try
                {
                    if (String.IsNullOrWhiteSpace(path)) throw new ArgumentException("The path is empty.");
                    fullPath = Path.GetFullPath(path);
                    string pathRoot = Path.GetPathRoot(fullPath);
                    if (fullPath.Length > pathRoot.Length) fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) throw new FileNotFoundException("The file or folder cannot be found.", fullPath);
                }
                catch (ArgumentException error) { invalid.Add((path ?? "") + " — " + error.Message); continue; }
                catch (IOException error) { invalid.Add((path ?? "") + " — " + error.Message); continue; }
                catch (UnauthorizedAccessException error) { invalid.Add((path ?? "") + " — " + error.Message); continue; }
                catch (NotSupportedException error) { invalid.Add((path ?? "") + " — " + error.Message); continue; }
                catch (System.Security.SecurityException error) { invalid.Add((path ?? "") + " — " + error.Message); continue; }

                bool duplicate = attachments.Exists(existing => String.Equals(existing, fullPath, StringComparison.OrdinalIgnoreCase));
                if (duplicate) continue;
                attachments.Add(fullPath);
                changed = true;
            }
            if (changed)
            {
                attachmentRevision++;
                RefreshAttachments();
            }
            if (invalid.Count > 0)
            {
                string detail = String.Join("\r\n", invalid.GetRange(0, Math.Min(5, invalid.Count)).ToArray());
                if (invalid.Count > 5) detail += "\r\nAnd " + (invalid.Count - 5) + " more.";
                MessageBox.Show(this, detail, "Some files could not be added", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ClearAttachments(bool userChanged)
        {
            if (updating || attachments.Count == 0) return;
            attachments.Clear();
            if (userChanged) attachmentRevision++;
            RefreshAttachments();
        }

        private void RefreshAttachments()
        {
            attachmentStrip.SuspendLayout();
            attachmentStrip.Controls.Remove(attachmentHint);
            while (attachmentStrip.Controls.Count > 0) attachmentStrip.Controls[0].Dispose();
            if (attachments.Count == 0) attachmentStrip.Controls.Add(attachmentHint);
            else foreach (string path in attachments) attachmentStrip.Controls.Add(MakeAttachmentChip(path));
            attachmentStrip.ResumeLayout(true);
            clearFilesButton.Enabled = attachments.Count > 0;
            UpdateActions();
        }

        private Control MakeAttachmentChip(string path)
        {
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (String.IsNullOrEmpty(name)) name = path;
            bool isFolder = Directory.Exists(path);
            if (isFolder) name += " (folder)";
            var chip = new Panel
            {
                Width = Math.Max(115, Math.Min(260, TextRenderer.MeasureText(name, Font).Width + 35)),
                Height = 24, BackColor = InputColor, Margin = new Padding(0, 1, 6, 0),
                AccessibleName = path
            };
            var remove = new Button
            {
                Text = "×", Dock = DockStyle.Right, Width = 24, FlatStyle = FlatStyle.Flat,
                BackColor = InputColor, ForeColor = TextColor, Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false, AccessibleName = "Remove " + name
            };
            remove.FlatAppearance.BorderSize = 0;
            remove.Click += delegate
            {
                if (updating || !attachments.Remove(path)) return;
                attachmentRevision++;
                RefreshAttachments();
            };
            chip.Controls.Add(remove);
            var label = new Label
            {
                Text = name, Dock = DockStyle.Fill, ForeColor = TextColor,
                AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(5, 0, 0, 0), AccessibleName = path
            };
            chip.Controls.Add(label);
            label.BringToFront();
            string access = isFolder ? "The agent can access this folder." : "The agent can access this file's containing folder.";
            hints.SetToolTip(label, path + "\r\n" + access + " Actions still ask for approval.");
            hints.SetToolTip(remove, "Remove from the next message: " + path);
            EnableFileDrop(chip);
            return chip;
        }

        private void CopyReply()
        {
            if (String.IsNullOrWhiteSpace(latestReply)) return;
            try
            {
                Clipboard.SetText(latestReply);
                hints.Show("Reply copied", copyButton, copyButton.Width / 2, 0, 1500);
            }
            catch (System.Runtime.InteropServices.ExternalException error)
            {
                MessageBox.Show(this, error.Message, "Could not copy the reply", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ClearChat(bool savePhoneConversation = true)
        {
            ClearPendingQueueDirection();
            inlineActivityStart = -1;
            ResetActivity(AgentActivityPhase.Idle);
            ClearActivityQuestions();
            if (savePhoneConversation) StartNewPhoneConversation();
            SetChatProjectApproval(false);
            BlockQueuedBatch(pausedBatch);
            if (busy && activePrompt != null) BlockQueuedBatch(activePrompt.Batch);
            CloseDictation();
            StopSpeaking();
            StopGenerationMeter();
            turnSerial++;
            busy = false;
            busyRefresh.Stop();
            turnClock.Reset();
            stoppingTurn = false;
            pausingTurn = false;
            pauseFinishedReceived = false;
            pauseFinishedError = null;
            pausedBatch = null;
            sentDraft = null;
            sentAttachments = null;
            activePrompt = null;
            turnActionApproved = false;
            approvals.Clear();
            ShowCurrentApproval();
            latestReply = "";
            reply.Clear();
            streamPaint.Stop();
            pendingReplyText.Clear();
            transcript.Clear();
            latestButton.Enabled = false;
            draft.Clear();
            ClearAttachments(true);
            welcome.Visible = true;
            SetStatus("Ready to chat", AccentColor);
            try { ResetSession(); RestorePausedView(); }
            catch (Exception error) { SetStatus(error.Message, ReviewText); }
            UpdateActions();
            draft.Focus();
            StartNextQueued();
        }

        private void DraftKeyDown(object sender, KeyEventArgs key)
        {
            if (key.KeyCode != Keys.Enter || key.Shift || key.Alt || (key.Control && !busy && !HasPausedTask)) return;
            key.Handled = true;
            key.SuppressKeyPress = true;
            if (key.Control) SteerCurrentTask();
            else SendDraft();
        }

        private async void SendDraft()
        {
            string prompt = draft.Text.Trim();
            if (updating || switchingModel || transferringModel || dictation != null || (prompt.Length == 0 && attachments.Count == 0)) return;
            if (prompt.Length == 0) prompt = "Please inspect these files.";
            await SendChatMessage(prompt, draft.Text, attachments.ToArray(), true);
        }

        private async Task SendChatMessage(string prompt, string originalDraft, string[] files, bool fromComposer)
        {
            var steps = LocalRequestSplitter.Split(prompt);
            if (steps.Count > 1)
            {
                string batch = Guid.NewGuid().ToString("N");
                for (int index = 0; index < steps.Count; index++)
                {
                    var step = steps[index];
                    queuedPrompts.Add(new QueuedPrompt { Folder = folder, Prompt = step.Prompt, Draft = index == 0 ? originalDraft : "", Paths = files,
                        Batch = batch, Label = step.Label });
                }
                if (fromComposer) { draft.Clear(); ClearAttachments(false); }
                UpdateActions();
                hints.Show(steps.Count + " steps queued", queuedButton, queuedButton.Width / 2, 0, 1700);
                StartNextQueued();
                return;
            }
            var item = new QueuedPrompt { Folder = folder, Prompt = LocalRequestSplitter.ForBoundedWork(prompt), Draft = originalDraft, Paths = files };
            if (busy || HasPausedTask || pendingUpdate != null || queuedPrompts.Exists(entry => entry.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase) && !entry.Blocked))
            {
                queuedPrompts.Add(item);
                if (fromComposer) { draft.Clear(); ClearAttachments(false); }
                UpdateActions();
                hints.Show("Message queued", queuedButton, queuedButton.Width / 2, 0, 1500);
                StartNextQueued();
                return;
            }
            await SubmitPromptAsync(item, fromComposer);
        }

        private async Task SubmitPromptAsync(QueuedPrompt item, bool clearComposer, bool showPrompt = true)
        {
            if (busy || HasPausedTask || pendingUpdate != null || updating || switchingModel || transferringModel || closing) return;
            if (session == null)
            {
                try { ResetSession(); }
                catch (Exception error) { SetStatus(error.Message, ReviewText); return; }
            }
            var selected = session;
            turnSerial++;
            busy = true;
            activePrompt = item;
            activityTaskBrief = ActivitySnippet(item.Draft, 530, false);
            activityFiles = ActivityFileNames(item.Paths);
            activityDirection = activityError = null;
            inlineActivityStart = -1;
            ResetActivity(AgentActivityPhase.Starting);
            turnClock.Restart();
            busyRefresh.Start();
            stoppingTurn = false;
            pausingTurn = false;
            sentDraft = item.Draft;
            sentAttachments = item.Paths;
            sentAttachmentRevision = attachmentRevision;
            turnActionApproved = false;
            StopSpeaking();
            reply.Clear();
            if (clearComposer)
            {
                draft.Clear();
                ClearAttachments(false);
            }
            welcome.Visible = false;
            if (showPrompt)
            {
                if (transcript.TextLength > 0) AppendText("\r\n\r\n", bodyFont, TextColor);
                AppendText("You\r\n", roleFont, AccentColor);
                AppendText(item.Label ?? (!String.IsNullOrWhiteSpace(item.Draft) ? item.Draft.Trim() : item.Prompt), bodyFont, TextColor);
            }
            if (sentAttachments.Length > 0)
            {
                AppendText("\r\n\r\nAttached local paths:", roleFont, MutedColor);
                foreach (string path in sentAttachments) AppendText("\r\n• " + path, bodyFont, MutedColor);
            }
            BeginInlineActivity();
            SetStatus("Working on it\u2026", MutedColor);
            StartGenerationMeter();
            UpdateActions();

            try { await selected.SendAsync(item.Prompt, item.Paths); }
            catch (Exception error)
            {
                if (session == selected && busy) FinishTurn(error.Message);
            }
        }

        private bool HasPausedTask { get { return session != null && session.HasPausedTurn; } }

        private void RestorePausedView()
        {
            if (!HasPausedTask) return;
            ChangeActivity(AgentActivityPhase.Paused);
            welcome.Visible = false;
            AppendText("You\r\n", roleFont, AccentColor);
            AppendText(session.PausedPrompt ?? "Saved task", bodyFont, TextColor);
            string[] paths = session.PausedAttachments ?? new string[0];
            activityTaskBrief = ActivitySnippet(session.PausedPrompt, 530, false);
            activityFiles = ActivityFileNames(paths);
            if (paths.Length > 0)
            {
                AppendText("\r\n\r\nAttached local paths:", roleFont, MutedColor);
                foreach (string path in paths) AppendText("\r\n• " + path, bodyFont, MutedColor);
            }
            reply.Clear();
            string output = session.PausedOutput;
            if (!String.IsNullOrEmpty(output)) ReceiveText(output);
            if (reply.Length > 0) latestReply = reply.ToString();
            foreach (string note in session.PausedSteeringNotes)
            {
                activityDirection = ActivitySnippet(note, 330, false);
                AppendText("\r\n\r\nYou · steering\r\n", roleFont, AccentColor);
                AppendText(note, bodyFont, TextColor);
            }
            AppendText("\r\n\r\nSaved task restored. Click Resume to continue.", roleFont, AccentColor);
            SetStatus("Paused — ready to resume", AccentColor);
        }

        private async void PauseOrResume()
        {
            if (session == null || pausingTurn || stoppingTurn || updating || transferringModel) return;
            if (!busy && HasPausedTask)
            {
                await ResumeTaskAsync(null, attachmentRevision);
                return;
            }
            if (busy)
            {
                ClearPendingQueueDirection();
                await PauseCurrentTaskAsync(false);
            }
        }

        private async void SteerCurrentTask()
        {
            if (session == null || closing || updating || pendingUpdate != null || pausingTurn || stoppingTurn || transferringModel ||
                dictation != null || (!busy && !HasPausedTask)) return;
            if (approvals.Count > 0)
            {
                SetStatus("Resolve the current tool approval before steering.", ReviewText);
                return;
            }
            string direction = draft.Text.Trim();
            if (direction.Length == 0 && attachments.Count == 0) return;
            if (direction.Length == 0) direction = "Use the attached local files to continue the current task.";
            var item = new QueuedPrompt { Folder = folder, Prompt = direction, Draft = draft.Text, Paths = attachments.ToArray() };
            int filesRevision = attachmentRevision;
            if (busy && !await PauseCurrentTaskAsync(true))
            {
                if (!busy && !HasPausedTask && !closing && !updating && pendingUpdate == null)
                    SetStatus("The task already finished. Your direction is still in the message box.", ReviewText);
                return;
            }
            if (!closing && !updating && pendingUpdate == null && HasPausedTask)
                await ResumeTaskAsync(item, filesRevision);
        }

        private bool CanSteerQueued(QueuedPrompt item)
        {
            return queuedPrompts.Contains(item) && String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase) &&
                session != null && (busy || HasPausedTask) && approvals.Count == 0 && !closing && !updating && pendingUpdate == null &&
                !pausingTurn && !stoppingTurn && !transferringModel && !switchingModel && dictation == null;
        }

        private async Task ResumeTaskAsync(QueuedPrompt steering, int filesRevision, bool compactRecovery = false, bool queuedDirection = false)
        {
            var selected = session;
            string savedGoal = selected.PausedPrompt;
            string recoveryStatus = compactRecovery ? selected.ContextRecoveryStatus : null;
            turnSerial++;
            Task resume;
            try { resume = selected.ResumeAsync(steering == null ? null : steering.Prompt, steering == null ? null : steering.Paths, compactRecovery); }
            catch (Exception error)
            {
                ChatErrorLog.Record(root, "Resume", error.Message);
                SetStatus(error.Message, ReviewText);
                return;
            }

            StopSpeaking();
            busy = true;
            ChangeActivity(AgentActivityPhase.Starting);
            activityTaskBrief = ActivitySnippet(savedGoal, 530, false);
            turnActionApproved = false;
            sentDraft = null;
            sentAttachments = null;
            activePrompt = null;
            turnClock.Restart();
            busyRefresh.Start();
            if (compactRecovery) AppendText("\r\n\r\n" + recoveryStatus + " with one small read-only step.\r\n", roleFont, AccentColor);
            else if (steering == null) AppendText("\r\n\r\nResuming saved task\r\n", roleFont, AccentColor);
            else
            {
                activityDirection = ActivitySnippet(steering.Draft, 330, false);
                if (steering.Paths.Length > 0) activityFiles = ActivityFileNames(steering.Paths);
                AppendText("\r\n\r\nYou · steering\r\n", roleFont, AccentColor);
                AppendText(steering.Prompt, bodyFont, TextColor);
                if (steering.Paths.Length > 0)
                {
                    AppendText("\r\n\r\nAttached local paths:", roleFont, MutedColor);
                    foreach (string path in steering.Paths) AppendText("\r\n• " + path, bodyFont, MutedColor);
                }
                if (queuedDirection)
                {
                    queuedPrompts.Remove(steering);
                    MarkPhoneChatDirty();
                    SavePhoneChatForClose();
                }
                else
                {
                    if (draft.Text == steering.Draft) draft.Clear();
                    if (attachmentRevision == filesRevision) ClearAttachments(false);
                }
            }
            BeginInlineActivity();
            SetStatus(compactRecovery ? recoveryStatus : steering == null ? "Resuming…" : "Continuing with your direction…", MutedColor);
            StartGenerationMeter();
            UpdateActions();
            try { await resume; }
            catch (Exception error) { if (session == selected && busy) FinishTurn(error.Message); }
        }

        private async Task<bool> PauseCurrentTaskAsync(bool forSteering, Task startedPause = null)
        {
            var selected = session;
            pausingTurn = true;
            ChangeActivity(AgentActivityPhase.Saving);
            pauseFinishedReceived = false;
            pauseFinishedError = null;
            StopGenerationMeter();
            SetStatus(forSteering ? "Saving progress before steering…" : "Saving paused task…", MutedColor);
            UpdateActions();
            try
            {
                await (startedPause ?? selected.PauseAsync());
                if (session != selected || closing) return false;
                pausingTurn = false;
                if (selected.HasPausedTurn)
                {
                    FinishPausedTurn(null, forSteering && pendingUpdate == null);
                    return true;
                }
                else if (pauseFinishedReceived) FinishTurn(pauseFinishedError);
                else UpdateActions();
            }
            catch (Exception error)
            {
                if (session != selected || closing) return false;
                pausingTurn = false;
                if (selected.HasPausedTurn && pauseFinishedReceived) FinishPausedTurn(pauseFinishedError ?? error.Message);
                else if (pauseFinishedReceived) FinishTurn(pauseFinishedError ?? error.Message);
                else
                {
                    ChangeActivity(AgentActivityPhase.NeedsAttention);
                    SetStatus((forSteering ? "Could not steer: " : "Could not pause: ") + error.Message, ReviewText);
                    if (busy && approvals.Count == 0) StartGenerationMeter();
                    UpdateActions();
                }
            }
            return false;
        }

        private void FinishPausedTurn(string error, bool forSteering = false)
        {
            FlushReplyText();
            activityError = ActivitySnippet(error, 350, false);
            turnSerial++;
            busy = false;
            stoppingTurn = false;
            pausingTurn = false;
            ChangeActivity(String.IsNullOrWhiteSpace(error) ? AgentActivityPhase.Paused : AgentActivityPhase.NeedsAttention);
            inlineActivityStart = -1;
            busyRefresh.Stop();
            turnClock.Stop();
            StopGenerationMeter();
            approvals.Clear();
            ShowCurrentApproval();
            if (reply.Length > 0) latestReply = reply.ToString();
            if (!String.IsNullOrWhiteSpace(error))
            {
                AppendText("\r\n\r\n" + error, bodyFont, ReviewText);
                if (ChatErrorLog.IsContextPressure(error))
                    AppendText("\r\nUse Steer with the next small step or the specific file and lines to read.", bodyFont, ReviewText);
            }
            if (!forSteering) AppendText("\r\n\r\nTask saved and paused. Click Resume to continue, including after reopening the app.", roleFont, AccentColor);
            SetStatus(String.IsNullOrWhiteSpace(error) ? "Paused — task saved" : "Task paused — review the message above", AccentColor);
            sentDraft = null;
            sentAttachments = null;
            if (activePrompt != null) pausedBatch = activePrompt.Batch;
            activePrompt = null;
            turnActionApproved = false;
            pauseFinishedReceived = false;
            pauseFinishedError = null;
            UpdateActions();
            StartPendingUpdate();
        }

        private int CurrentQueueCount()
        {
            int count = 0;
            foreach (var item in queuedPrompts) if (String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase)) count++;
            return count;
        }

        private void ShowQueueMenu()
        {
            if (updating) return;
            queueMenu.Items.Clear();
            var run = queueMenu.Items.Add("Run queued messages, including held steps");
            run.Enabled = !busy && !HasPausedTask && pendingUpdate == null && CurrentQueueCount() > 0;
            run.Click += delegate
            {
                foreach (var entry in queuedPrompts) if (entry.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)) entry.Blocked = false;
                StartNextQueued();
            };
            var clear = queueMenu.Items.Add("Clear queued messages in this folder");
            clear.Enabled = CurrentQueueCount() > 0;
            clear.Click += delegate
            {
                queuedPrompts.RemoveAll(item => String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase));
                UpdateActions();
            };
            queueMenu.Items.Add(new ToolStripSeparator());
            int number = 0;
            foreach (var item in queuedPrompts)
            {
                if (!String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase)) continue;
                var selected = item;
                string summary = (item.Label ?? item.Prompt).Replace("\r", " ").Replace("\n", " ");
                if (summary.Length > 65) summary = summary.Substring(0, 62) + "…";
                var entry = new ToolStripMenuItem((++number) + ". " + (item.Blocked ? "Held · " : "") + summary);
                entry.ToolTipText = item.Prompt + (item.Paths.Length > 0 ? "\r\n" + String.Join("\r\n", item.Paths) : "");
                bool active = busy || HasPausedTask;
                var sendNow = entry.DropDownItems.Add("Send now");
                sendNow.Enabled = pendingUpdate == null && pendingQueueDirection != selected && !applyingQueuedDirection;
                sendNow.ToolTipText = active ? "Steer this task as soon as its current tool action or approval is settled." : "Send this message first.";
                sendNow.Click += delegate { RequestQueuedSendNow(selected); };
                if (active)
                {
                    var sendNext = entry.DropDownItems.Add("Send next");
                    sendNext.Click += delegate { SendQueuedNow(selected); };
                }
                if (pendingQueueDirection == selected)
                    entry.DropDownItems.Add("Cancel Send now", null, delegate { ClearPendingQueueDirection(); RefreshStatusText(); });
                entry.DropDownItems.Add("Remove queued message", null, delegate { queuedPrompts.Remove(selected); UpdateActions(); });
                queueMenu.Items.Add(entry);
            }
            if (number == 0) queueMenu.Items.Add("No messages queued in this folder").Enabled = false;
            queueMenu.Show(queuedButton, new Point(0, queuedButton.Height));
        }

        private void SendQueuedNow(QueuedPrompt item)
        {
            if (closing || updating || !queuedPrompts.Contains(item) ||
                !String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase)) return;
            if (pendingQueueDirection == item)
            {
                ClearPendingQueueDirection();
                RefreshStatusText();
            }
            int first = queuedPrompts.FindIndex(entry => String.Equals(entry.Folder, folder, StringComparison.OrdinalIgnoreCase));
            queuedPrompts.Remove(item);
            item.Blocked = false;
            queuedPrompts.Insert(first, item);
            UpdateActions();
            SavePhoneChatForClose();
            StartNextQueued();
        }

        private void RequestQueuedSendNow(QueuedPrompt item)
        {
            if (closing || updating || pendingUpdate != null || applyingQueuedDirection || !queuedPrompts.Contains(item) ||
                !String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase)) return;
            if (!busy && !HasPausedTask)
            {
                SendQueuedNow(item);
                return;
            }
            pendingQueueDirection = item;
            queuedSteerTimer.Start();
            RefreshStatusText();
            ApplyPendingQueueDirection();
        }

        private void ClearPendingQueueDirection()
        {
            pendingQueueDirection = null;
            queuedSteerTimer.Stop();
        }

        private async void ApplyPendingQueueDirection()
        {
            var direction = pendingQueueDirection;
            if (direction == null || applyingQueuedDirection) return;
            if (closing || updating || !queuedPrompts.Contains(direction) ||
                !String.Equals(direction.Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                ClearPendingQueueDirection();
                if (!closing) RefreshStatusText();
                return;
            }
            if (pausingTurn || stoppingTurn || switchingModel || transferringModel || pendingUpdate != null || dictation != null ||
                approvals.Count > 0 || session == null) return;
            applyingQueuedDirection = true;
            try
            {
                if (busy)
                {
                    Task pause = session.TryPauseForQueuedSteering();
                    if (pause == null) return;
                    if (!await PauseCurrentTaskAsync(true, pause))
                    {
                        ClearPendingQueueDirection();
                        return;
                    }
                    if (pendingQueueDirection != direction || closing || updating || pendingUpdate != null) return;
                }
                ClearPendingQueueDirection();
                if (!HasPausedTask) SendQueuedNow(direction);
                else if (session.CanSafelyResumePausedTurn && CanSteerQueued(direction))
                    await ResumeTaskAsync(direction, attachmentRevision, queuedDirection: true);
                else SetStatus("Review the saved tool action before sending this direction. The message is still queued.", ReviewText);
            }
            catch (Exception error)
            {
                ClearPendingQueueDirection();
                if (!closing) SetStatus("Could not send the direction. " + error.Message, ReviewText);
            }
            finally { applyingQueuedDirection = false; }
        }

        private async void StartNextQueued()
        {
            if (closing || busy || HasPausedTask || pendingQueueDirection != null || pendingUpdate != null || updating ||
                switchingModel || transferringModel || dictation != null) return;
            if (session == null)
            {
                try { ResetSession(); }
                catch (Exception error) { SetStatus(error.Message, ReviewText); return; }
                if (HasPausedTask) { RestorePausedView(); UpdateActions(); return; }
            }
            QueuedPrompt next = queuedPrompts.Find(item => !item.Blocked && String.Equals(item.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (next == null) { UpdateActions(); return; }
            queuedPrompts.Remove(next);
            UpdateActions();
            await SubmitPromptAsync(next, false);
        }

        private void BlockQueuedBatch(string batch)
        {
            if (batch == null) return;
            foreach (var item in queuedPrompts) if (item.Batch == batch) item.Blocked = true;
        }

        private void StartGenerationMeter()
        {
            StopGenerationMeter();
            if (!busy || pausingTurn || stoppingTurn || approvals.Count > 0) return;
            int epoch = meterEpoch;
            generationMeter = new GenerationMeter(root, sample => Dispatch(delegate
            {
                if (epoch != meterEpoch || !busy || pausingTurn || stoppingTurn || approvals.Count > 0) return;
                mainOutput = sample;
                if (sample != null && sample.GeneratedTokens > 0) lastMainOutputCount = sample.GeneratedTokens;
                if (sample != null && sample.IsGenerating && sample.TokensPerSecond.HasValue) lastMainOutputRate = sample.TokensPerSecond;
                RefreshOutputRates();
                if (sample == null || !sample.Available || !sample.IsProcessing) return;
                if (activity.Phase == AgentActivityPhase.Starting || activity.Phase == AgentActivityPhase.Preparing)
                    ChangeActivity(sample.IsGenerating ? AgentActivityPhase.Replying : AgentActivityPhase.Preparing);
            }), () => computeSelected ? (session == null || session.ComputeMeterPort == 0 ? -1 : session.ComputeMeterPort) : 0);
            generationMeter.Start();
        }

        private void StopGenerationMeter()
        {
            meterEpoch++;
            var previous = generationMeter;
            generationMeter = null;
            if (previous != null) { previous.Stop(); previous.Dispose(); }
            mainOutput = null;
            RefreshOutputRates();
        }

        private void ReceiveText(string text)
        {
            if (String.IsNullOrEmpty(text)) return;
            if (busy && approvals.Count == 0 && !pausingTurn && !stoppingTurn) ChangeActivity(AgentActivityPhase.Replying);
            if (reply.Length == 0) AppendText("\r\n\r\nLocal AI\r\n", roleFont, AccentColor);
            reply.Append(text);
            pendingReplyText.Append(text);
            if (!streamPaint.Enabled) streamPaint.Start();
        }

        private void FlushReplyText()
        {
            streamPaint.Stop();
            if (pendingReplyText.Length == 0) return;
            string text = pendingReplyText.ToString();
            pendingReplyText.Clear();
            transcript.AppendFormatted(text, bodyFont, TextColor);
            MarkPhoneChatDirty();
        }

        private void AppendText(string text, Font font, Color color)
        {
            if (String.IsNullOrEmpty(text)) return;
            FlushReplyText();
            transcript.AppendFormatted(text, font, color);
            MarkPhoneChatDirty();
        }

        private void ShowCurrentApproval()
        {
            bool hasApproval = approvals.Count > 0;
            bool approvalHadFocus = approvalPanel.ContainsFocus;
            layout.RowStyles[3].Height = hasApproval ? 176 : 0;
            approvalPanel.Visible = hasApproval;
            if (!hasApproval)
            {
                displayedApprovalId = null;
                if (approvalHadFocus) draft.Focus();
                if (busy && !stoppingTurn && !pausingTurn && generationMeter == null) StartGenerationMeter();
                return;
            }
            StopGenerationMeter();

            ToolApproval current = approvals.Peek();
            ChangeActivity(AgentActivityPhase.Approval);
            if (displayedApprovalId == current.Id) return;
            displayedApprovalId = current.Id;
            approvalTitle.Text = "Review this action: " + current.Name;
            approvalTitle.AccessibleName = "Permission request for " + current.Name;
            approvalDetails.Text = (current.Details ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            approvalDetails.Select(0, 0);
            approvalDetails.Focus();
            SetStatus("Waiting for your approval", ReviewText);
            PlayVisualCue(VisualCue.Approval);
        }

        private void Respond(bool allowed)
        {
            if (!busy || stoppingTurn || pausingTurn || approvals.Count == 0 || session == null) return;
            try
            {
                if (allowed) turnActionApproved = true;
                session.RespondToApproval(approvals.Peek().Id, allowed);
                approvals.Dequeue();
                if (approvals.Count == 0) ChangeActivity(AgentActivityPhase.Tool, null);
                SetStatus("Working on it\u2026", MutedColor);
                ShowCurrentApproval();
                UpdateActions();
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Could not send approval", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void StopTurn()
        {
            if (session == null || stoppingTurn || pausingTurn || updating || transferringModel) return;
            ClearPendingQueueDirection();
            if (!busy && HasPausedTask)
            {
                try
                {
                    session.DiscardPausedTurn();
                    AppendText("\r\n\r\nSaved task discarded.", roleFont, MutedColor);
                    BlockQueuedBatch(pausedBatch);
                    pausedBatch = null;
                    SetStatus("Ready to chat", AccentColor);
                    UpdateActions();
                    StartNextQueued();
                }
                catch (Exception error) { SetStatus("Could not discard task: " + error.Message, ReviewText); }
                return;
            }
            if (!busy) return;
            stoppingTurn = true;
            StopGenerationMeter();
            SetStatus("Stopping\u2026", MutedColor);
            UpdateActions();
            try
            {
                session.Stop();
                approvals.Clear();
                ShowCurrentApproval();
            }
            catch (Exception error)
            {
                stoppingTurn = false;
                SetStatus(error.Message, ReviewText);
                UpdateActions();
            }
        }

        private async void FinishTurn(string error)
        {
            FlushReplyText();
            if (pausingTurn)
            {
                pauseFinishedReceived = true;
                pauseFinishedError = error;
                return;
            }
            if (HasPausedTask)
            {
                bool steer = pendingQueueDirection != null && session.CanSafelyResumePausedTurn;
                bool recover = !steer && ChatErrorLog.IsContextPressure(error) && !stoppingTurn && CanStartAutomaticCompactRecovery();
                FinishPausedTurn(error, recover || steer);
                if (recover) await ResumeTaskAsync(null, attachmentRevision, true);
                return;
            }
            bool wasStopped = stoppingTurn;
            stoppingTurn = false;
            busy = false;
            busyRefresh.Stop();
            turnClock.Stop();
            StopGenerationMeter();
            approvals.Clear();
            ShowCurrentApproval();
            if (reply.Length > 0) latestReply = reply.ToString();
            var item = activePrompt;
            activePrompt = null;
            string finishedBatch = item == null ? pausedBatch : item.Batch;
            pausedBatch = null;
            ChatFallbackReason reason = default(ChatFallbackReason);
            var fallback = computeSelected ? null : ChooseFallbackModel(item, error, wasStopped, turnActionApproved ||
                (session != null && session.LastTurnUsedOrRequestedAction), out reason);
            if (fallback != null)
            {
                item.FallbackAttempted = true;
                AppendText("\r\n\r\nTrying " + fallback.DisplayName + " · " + DescribeFallbackReason(reason) + ".", roleFont, AccentColor);
                string fallbackError = await LoadChatModelAsync(fallback);
                if (closing) return;
                if (fallbackError == null)
                {
                    await SubmitPromptAsync(item, false);
                    return;
                }
                error = String.IsNullOrWhiteSpace(error) ? fallbackError : error + "\r\n\r\n" + fallbackError;
            }
            if (!String.IsNullOrWhiteSpace(error))
            {
                BlockQueuedBatch(finishedBatch);
                bool stepPending = ChatReadOnlyContinuation.IsIncomplete(error);
                bool restored = !stepPending && draft.TextLength == 0 && !String.IsNullOrEmpty(sentDraft);
                if (restored)
                {
                    draft.Text = sentDraft;
                    draft.Select(draft.TextLength, 0);
                }
                bool filesRestored = !stepPending && attachments.Count == 0 && attachmentRevision == sentAttachmentRevision
                    && sentAttachments != null && sentAttachments.Length > 0;
                if (filesRestored)
                {
                    attachments.AddRange(sentAttachments);
                    RefreshAttachments();
                }

                if (!wasStopped || error != "Stopped.") AppendText("\r\n\r\n" + error, bodyFont, ReviewText);
                if (turnActionApproved && !stepPending) AppendText("\r\n\r\nCheck any approved actions before sending the request again.", bodyFont, ReviewText);

                bool contextOverloaded = ChatErrorLog.IsContextPressure(error);
                if (contextOverloaded) AppendText("\r\n\r\nContinue with a smaller request, such as one file or a short range of lines.", bodyFont, ReviewText);
                string status = wasStopped ? "Stopped" : stepPending ? "Follow-up needed" : contextOverloaded ? "The local model ran out of context" : "The task could not finish";
                if (restored) status += ". Draft restored.";
                if (filesRestored) status += " Files restored.";
                SetStatus(status, wasStopped ? MutedColor : ReviewText);
            }
            else SetStatus("Ready to chat", AccentColor);
            activityError = ActivitySnippet(error, 350, false);
            ChangeActivity(String.IsNullOrWhiteSpace(error) ? AgentActivityPhase.Finished : AgentActivityPhase.NeedsAttention);
            inlineActivityStart = -1;
            if (!wasStopped) PlayVisualCue(String.IsNullOrWhiteSpace(error) ? VisualCue.Complete : VisualCue.Error);
            sentDraft = null;
            sentAttachments = null;
            turnActionApproved = false;
            UpdateActions();
            if (!StartPendingUpdate()) StartNextQueued();
        }

        private bool CanStartAutomaticCompactRecovery()
        {
            return !closing && !updating && pendingUpdate == null && !switchingModel && !transferringModel &&
                session != null && session.CanAutomaticallyRecoverContext;
        }

        private async void ContinueAfterOpen(bool resumeAfterUpdate)
        {
            if (CanStartAutomaticCompactRecovery()) await ResumeTaskAsync(null, attachmentRevision, true);
            else if (resumeAfterUpdate && session != null && session.CanSafelyResumePausedTurn && !session.HasContextRecoveryCheckpoint)
                await ResumeTaskAsync(null, attachmentRevision);
            else StartNextQueued();
        }

        private void ToggleDictation()
        {
            if (updating || (pendingUpdate != null && dictation == null)) return;
            if (dictation != null)
            {
                if (stoppingMic) return;
                stoppingMic = true;
                if (dictation is LocalWhisperDictation) SetStatus("Transcribing on this PC…", AccentColor);
                UpdateActions();
                try { dictation.Stop(); }
                catch (Exception error) { FinishDictation(dictation, error.Message); }
                return;
            }

            StopSpeaking();
            heardSpeech = false;
            IChatDictation selected = null;
            try
            {
                Action<string> text = value => Dispatch(delegate { if (dictation == selected) InsertDictation(value); });
                Action<string> stopped = error => Dispatch(delegate { if (dictation == selected) FinishDictation(selected, error); });
                selected = LocalWhisperDictation.IsAvailable(root)
                    ? (IChatDictation)new LocalWhisperDictation(root, text, stopped)
                    : new SpeechDictation(text, stopped);
                dictation = selected;
                SetStatus(selected is LocalWhisperDictation ? "Recording on this PC…" : "Listening…", AccentColor);
                UpdateActions();
                selected.Start();
            }
            catch (Exception error) { FinishDictation(selected, error.Message); }
        }

        private void InsertDictation(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return;
            heardSpeech = true;
            string before = draft.Text;
            string separator = before.Length > 0 && !Char.IsWhiteSpace(before[before.Length - 1]) ? " " : "";
            draft.AppendText(separator + text.Trim());
        }

        private void FinishDictation(IChatDictation selected, string error)
        {
            if (dictation != selected) return;
            CloseDictation();
            if (!String.IsNullOrWhiteSpace(error))
            {
                SetStatus("Dictation could not finish", ReviewText);
                MessageBox.Show(this, error, "Dictation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (approvals.Count == 0)
            {
                if (heardSpeech) SetStatus(busy || HasPausedTask ? "Review your message, then queue" : "Review your message, then send", AccentColor);
                else SetStatus("No speech detected", MutedColor);
            }
            UpdateActions();
            draft.Focus();
            draft.Select(draft.TextLength, 0);
            if (!StartPendingUpdate()) StartNextQueued();
        }

        private void CloseDictation()
        {
            var previous = dictation;
            dictation = null;
            stoppingMic = false;
            if (previous != null) previous.Dispose();
        }

        private void ToggleSpeaking()
        {
            if (readingAloud) { StopSpeaking(); UpdateActions(); return; }
            if (String.IsNullOrWhiteSpace(latestReply) || dictation != null) return;
            try
            {
                if (speaker == null)
                {
                    speaker = new SpeechSynthesizer();
                    speaker.SpeakCompleted += (sender, result) => Dispatch(delegate
                    {
                        if (spokenPrompt != result.Prompt) return;
                        spokenPrompt = null;
                        readingAloud = false;
                        UpdateActions();
                    });
                }
                readingAloud = true;
                spokenPrompt = speaker.SpeakAsync(latestReply);
            }
            catch (Exception error)
            {
                readingAloud = false;
                MessageBox.Show(this, error.Message, "Read aloud", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            UpdateActions();
        }

        private void StopSpeaking()
        {
            if (speaker != null && readingAloud) speaker.SpeakAsyncCancelAll();
            spokenPrompt = null;
            readingAloud = false;
        }

        private void SetStatus(string text, Color color)
        {
            statusText = text;
            statusLabel.ForeColor = color;
            RefreshStatusText();
        }

        private void RefreshStatusText()
        {
            string text = statusText;
            if (busy && turnClock.IsRunning)
            {
                TimeSpan elapsed = turnClock.Elapsed;
                text += " · " + ((int)elapsed.TotalMinutes).ToString("00") + ":" + elapsed.Seconds.ToString("00");
            }
            if (pendingUpdate != null) text += busy ? " · Update after this reply" : " · Update after dictation";
            if (pendingQueueDirection != null && !pausingTurn)
                text = approvals.Count > 0 ? "Send now · waiting for your approval" : "Send now · waiting to steer";
            statusLabel.Text = text;
            hints.SetToolTip(statusLabel, text);
        }

        private void UpdateUpdateButton()
        {
            updateButton.Visible = availableUpdate != null;
            updateButton.Enabled = availableUpdate != null && pendingUpdate == null && !updating && !switchingModel && !transferringModel;
            updateButton.Text = updating ? "Updating…" : pendingUpdate != null ? "Queued" : "Update";
        }

        private void UpdateActions()
        {
            MarkPhoneChatDirty();
            UpdateActivityQuestionControls();
            UpdateComputeControls();
            RefreshSuggestedPrompt();
            bool recording = dictation != null;
            bool paused = HasPausedTask;
            int queued = CurrentQueueCount();
            if (queued != activityQueueCount) ShowActivity();
            UpdateUpdateButton();
            chooseFolderButton.Enabled = pendingUpdate == null && !updating && !switchingModel && !transferringModel && !pausingTurn;
            newChatButton.Enabled = pendingUpdate == null && !updating && !switchingModel && !transferringModel && !pausingTurn;
            draft.ReadOnly = updating;
            addFilesButton.Enabled = !updating;
            sendButton.Enabled = !updating && !switchingModel && !transferringModel && !recording && (!String.IsNullOrWhiteSpace(draft.Text) || attachments.Count > 0);
            sendButton.Text = busy || paused || queued > 0 ? "Queue" : "Send";
            hints.SetToolTip(sendButton, sendButton.Text == "Queue" ? "Add this message to the queue (Enter). It runs when the current task finishes and the chat is ready." : "Send your message (Enter)");
            clearFilesButton.Enabled = !updating && attachments.Count > 0;
            steerButton.Visible = busy || paused;
            attachmentBar.ColumnStyles[2].Width = busy || paused ? 85 : 0;
            steerButton.Enabled = pendingUpdate == null && !updating && !recording && !pausingTurn && !stoppingTurn && !transferringModel && approvals.Count == 0
                && (busy || paused) && (!String.IsNullOrWhiteSpace(draft.Text) || attachments.Count > 0);
            hints.SetToolTip(steerButton, "Apply this message and attached files to the current task (Ctrl+Enter). The app saves progress first.");
            queuedButton.Text = "Queue (" + queued + ")";
            queuedButton.Enabled = !updating && queued > 0;
            hints.SetToolTip(queuedButton, queued + " messages queued in this folder. Click to run, remove or clear them. " + (queuedPrompts.Count - queued) + " queued in other folders.");
            micButton.Enabled = !updating && !switchingModel && !transferringModel && !stoppingMic && (pendingUpdate == null || recording);
            micButton.Text = stoppingMic ? (dictation is LocalWhisperDictation ? "Transcribing…" : "Finishing…") : recording ? "Stop mic" : "Dictate";
            micButton.AccessibleName = stoppingMic ? micButton.Text : recording ? "Stop microphone" : "Dictate with the microphone";
            pauseButton.Visible = busy || paused;
            pauseButton.Enabled = !updating && !pausingTurn && !stoppingTurn && !transferringModel && (busy || paused);
            pauseButton.Text = pausingTurn ? "Saving\u2026" : !busy && paused ? "Resume" : "Pause";
            pauseButton.AccessibleName = !busy && paused ? "Resume saved task" : "Pause and save current task";
            stopButton.Visible = busy || paused;
            stopButton.Enabled = !updating && !pausingTurn && !stoppingTurn && !transferringModel && (busy || paused);
            stopButton.Text = !busy && paused ? "Discard" : "Stop";
            hints.SetToolTip(stopButton, !busy && paused ? "Delete this saved task. Independent queued messages can run next." : "Stop the current response. Independent queued messages can run next.");
            speakButton.Enabled = !recording && !String.IsNullOrWhiteSpace(latestReply);
            speakButton.Text = readingAloud ? "Stop audio" : "Read aloud";
            copyButton.Enabled = !String.IsNullOrWhiteSpace(latestReply);
            UpdateModelActions();
            RefreshFolderPermissionControls();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (updating && !handoffConfirmed && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            if (e.CloseReason == CloseReason.UserClosing && (switchingModel || transferringModel || (importer != null && importer.IsImporting)))
            {
                e.Cancel = true;
                if (switchingModel || transferringModel) SetStatus("Wait for the model to finish loading before closing.", ReviewText);
                else importer.CancelImport();
            }
            base.OnFormClosing(e);
            if (!e.Cancel && !handoffConfirmed) SavePhoneChatForClose();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closing = true;
            StopActivityHelper();
            if (inlineActivityFont != null) inlineActivityFont.Dispose();
            ClosePhoneChat();
            streamPaint.Dispose();
            DisposeVisuals();
            StopGenerationMeter();
            CloseDictation();
            StopSpeaking();
            if (speaker != null) speaker.Dispose();
            if (session != null) session.Dispose();
            modelRefresh.Dispose();
            busyRefresh.Dispose();
            queuedSteerTimer.Dispose();
            hints.Dispose();
            queueMenu.Dispose();
            base.OnFormClosed(e);
        }
    }
}
