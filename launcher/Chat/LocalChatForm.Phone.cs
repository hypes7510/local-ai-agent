using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private const int PhonePort = 11436;
        private PhoneChatServer phoneServer;
        private PhoneChatStore phoneStore;
        private Timer phoneSaveTimer;
        private Task phoneSaving;
        private Label phoneStatus;
        private string phoneConversation = Guid.NewGuid().ToString("N");
        private long phoneRevision;
        private int phoneServerGeneration;
        private bool phoneDirty, phoneInterrupted;
        private volatile string phoneSaveError;
        private Action resetPhoneControls;

        private Control BuildPhoneControls()
        {
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var addresses = MakeActions();
            addresses.Width = 570;
            addresses.Height = 41;
            var toggle = MakeButton("Enable phone chat", 151, false);
            var local = MakeButton("PC preview", 116, false);
            var pair = MakeButton("Copy phone link", 139, false);
            var history = MakeButton("Saved chats", 99, false);
            local.Enabled = pair.Enabled = false;
            resetPhoneControls = delegate
            {
                toggle.Text = "Enable phone chat";
                local.Enabled = pair.Enabled = false;
            };
            addresses.Controls.AddRange(new Control[] { toggle, local, pair, history });
            panel.Controls.Add(addresses);
            var origin = new TextBox { Width = 550, MaxLength = 240, AccessibleName = "Private HTTPS address for phone chat",
                BackColor = InputColor, ForeColor = TextColor, BorderStyle = BorderStyle.FixedSingle };
            panel.Controls.Add(new Label { Text = "Private HTTPS address for your phone", AutoSize = true, ForeColor = TextColor });
            panel.Controls.Add(origin);
            phoneStatus = new Label { AutoSize = false, Width = 550, Height = 55, ForeColor = MutedColor,
                AccessibleName = "Phone chat status", Text = phoneSaveError ?? "Enable phone chat to make a private link. Chat history is saved on this PC." };
            panel.Controls.Add(phoneStatus);

            toggle.Click += delegate
            {
                try
                {
                    if (phoneServer == null)
                    {
                        StartPhoneChat();
                        toggle.Text = "Disable phone chat";
                        local.Enabled = pair.Enabled = true;
                        PhoneStatus(phoneSaveError ?? ("PC preview is ready. For your phone, route private HTTPS to 127.0.0.1:" + phoneServer.Port + ", then paste that HTTPS address above."));
                    }
                    else
                    {
                        ClosePhoneListener();
                        PhoneStatus("Phone link disabled. Saved chat history stays on this PC.");
                    }
                }
                catch (Exception error) { PhoneStatus(error.Message); }
            };
            local.Click += delegate
            {
                if (phoneServer == null) return;
                OpenConnectionLink("http://127.0.0.1:" + phoneServer.Port + "/#key=" + phoneServer.PairingKey, phoneStatus);
            };
            pair.Click += delegate
            {
                if (phoneServer == null) return;
                try
                {
                    Uri address;
                    if (!Uri.TryCreate(origin.Text.Trim(), UriKind.Absolute, out address) || address.Scheme != Uri.UriSchemeHttps ||
                        address.AbsolutePath != "/" || address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0)
                        throw new ArgumentException("Enter the private HTTPS address, with no path or query.");
                    string authority = address.GetLeftPart(UriPartial.Authority);
                    phoneServer.SetPublicOrigin(authority);
                    Clipboard.SetText(authority + "/#key=" + phoneServer.PairingKey);
                    PhoneStatus("Phone link copied. Open it on your iPhone. Anyone with this link can read and control this chat while it is enabled.");
                }
                catch (Exception error) { PhoneStatus(error.Message); }
            };
            history.Click += delegate
            {
                try { ShowPhoneChatHistory(); }
                catch (Exception error) { PhoneStatus(error.Message); }
            };
            return panel;
        }

        private void ShowPhoneChatHistory()
        {
            if (busy || HasPausedTask || updating || pendingUpdate != null || switchingModel || transferringModel)
                throw new InvalidOperationException("Finish the current task before opening another saved chat.");
            var store = new PhoneChatStore(root);
            string[] ids = store.ListIds().Where(id => id != phoneConversation).ToArray();
            if (ids.Length == 0) { PhoneStatus("No other saved chats yet."); return; }
            using (var dialog = new Form { Text = "Saved chats", StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(540, 270), MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false })
            {
                var select = new ComboBox { Left = 16, Top = 16, Width = 505, DropDownStyle = ComboBoxStyle.DropDownList,
                    AccessibleName = "Saved chats, most recent first" };
                var preview = new TextBox { Left = 16, Top = 54, Width = 505, Height = 153, ReadOnly = true,
                    Multiline = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Saved chat preview" };
                var open = new Button { Text = "Open chat", Left = 309, Top = 222, Width = 100, Enabled = false, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", Left = 419, Top = 222, Width = 101, DialogResult = DialogResult.Cancel };
                PhoneChatSaved selected = null;
                for (int index = 0; index < ids.Length; index++) select.Items.Add("Saved chat " + (index + 1) + " · " + ids[index].Substring(0, 8));
                select.SelectedIndexChanged += delegate
                {
                    selected = null;
                    open.Enabled = false;
                    try
                    {
                        var saved = store.Load(ids[select.SelectedIndex]);
                        if (saved == null || !Directory.Exists(saved.Chat.Folder)) { preview.Text = "This chat's working folder is unavailable."; return; }
                        string excerpt = saved.Chat.LatestReply ?? "";
                        preview.Text = Path.GetFileName(saved.Chat.Folder) + Environment.NewLine + Environment.NewLine +
                            (excerpt.Length > 900 ? excerpt.Substring(0, 900) + "…" : excerpt);
                        open.Enabled = true;
                        selected = saved;
                    }
                    catch (Exception error) { preview.Text = error.Message; }
                };
                dialog.Controls.AddRange(new Control[] { select, preview, open, cancel });
                dialog.AcceptButton = open;
                dialog.CancelButton = cancel;
                select.SelectedIndex = 0;
                if (dialog.ShowDialog(this) != DialogResult.OK || selected == null) return;
                if (busy || HasPausedTask || updating || pendingUpdate != null || switchingModel || transferringModel ||
                    String.Equals(AgentSession.FindPausedFolder(root), selected.Chat.Folder, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Finish or resume the paused task before opening this saved chat.");
                SavePhoneChatForClose();
                if (!folder.Equals(selected.Chat.Folder, StringComparison.OrdinalIgnoreCase)) ClosePhoneListener();
                folder = selected.Chat.Folder;
                folderLabel.Text = folder;
                queuedPrompts.Clear();
                ClearChat(false);
                phoneStore = store;
                phoneConversation = selected.Id;
                phoneRevision = selected.Revision;
                // Opening history should show old queued work without re-executing it.
                if (selected.Chat.Queue != null) foreach (UpdateQueuedPrompt item in selected.Chat.Queue) item.Blocked = true;
                RestoreHandoff(selected.Chat);
                StartPhoneAutosave();
                SavePhoneChatForClose();
                SetStatus("Saved chat opened", AccentColor);
                UpdateActions();
                tabs.SelectedIndex = 0;
            }
        }

        private void StartPhoneChat()
        {
            string page;
            using (var html = typeof(LocalChatForm).Assembly.GetManifestResourceStream("LocalAI.PhoneChat.html"))
            {
                if (html == null) throw new IOException("The phone chat page is missing. Install the Local AI chat update again.");
                using (var reader = new StreamReader(html)) page = reader.ReadToEnd();
            }
            int generation = ++phoneServerGeneration;
            phoneServer = new PhoneChatServer(PhonePort, page,
                () => OnPhoneUi(generation, () => Task.FromResult(CapturePhoneState())),
                action => OnPhoneUi(generation, () => HandlePhoneAction(action)));
            if (phoneStore == null) phoneStore = new PhoneChatStore(root);
            StartPhoneAutosave();
            SavePhoneChatForClose();
        }

        private Task<T> OnPhoneUi<T>(int generation, Func<Task<T>> work)
        {
            var completed = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                BeginInvoke(new Action(async delegate
                {
                    if (closing || IsDisposed || generation != phoneServerGeneration || phoneServer == null)
                    {
                        completed.TrySetCanceled();
                        return;
                    }
                    try { completed.TrySetResult(await work()); }
                    catch (Exception error) { completed.TrySetException(error); }
                }));
            }
            catch (InvalidOperationException) { completed.TrySetCanceled(); }
            return completed.Task;
        }

        private bool PhoneCanSend { get { return !closing && !updating && !switchingModel && !transferringModel && dictation == null && session != null; } }
        private bool PhoneCanPause { get { return PhoneCanSend && busy && !pausingTurn && !stoppingTurn && approvals.Count == 0; } }
        private bool PhoneCanResume { get { return PhoneCanSend && !busy && HasPausedTask && pendingUpdate == null; } }

        private PhoneChatState CapturePhoneState()
        {
            FlushReplyText();
            string text = transcript.Text;
            return new PhoneChatState
            {
                transcript = text, status = statusText, busy = busy, canSend = PhoneCanSend, canPause = PhoneCanPause,
                canResume = PhoneCanResume, queueCount = CurrentQueueCount(), revision = phoneRevision,
                conversation = phoneConversation, approvalPending = approvals.Count > 0,
                activity = activityLine, activityHelper = activityHelper,
                model = String.IsNullOrEmpty(connectedModel ?? selectedModel) ? "" : ChatModelLibrary.FriendlyName(connectedModel ?? selectedModel)
            };
        }

        private async Task<PhoneChatReply> HandlePhoneAction(PhoneChatAction input)
        {
            if (input.conversation != phoneConversation) return PhoneReply(false, "The PC switched chats. Review the current chat and try again.");
            if (input.action == "send" && PhoneCanSend)
            {
                string text = (input.text ?? "").Trim();
                if (text.Length == 0) return PhoneReply(false, "Enter a message first.");
                if (CurrentQueueCount() >= 48) return PhoneReply(false, "The PC queue is full.");
                var operation = SendChatMessage(text, text, new string[0], false);
                if (operation.IsFaulted) await operation;
                return PhoneReply(true, "Message accepted by the PC.");
            }
            if (input.action == "pause" && PhoneCanPause)
            {
                bool saved = await PauseCurrentTaskAsync(false);
                return PhoneReply(saved, saved ? "Task saved and paused on the PC." : "The PC could not pause at this point.");
            }
            if (input.action == "resume" && PhoneCanResume)
            {
                var operation = ResumeTaskAsync(null, attachmentRevision);
                if (operation.IsCompleted) await operation;
                return PhoneReply(busy, busy ? "Task resumed on the PC." : "Check the task status on the PC.");
            }
            return PhoneReply(false, "That action is unavailable in the current chat state.");
        }

        private static PhoneChatReply PhoneReply(bool success, string message) { return new PhoneChatReply { ok = success, message = message }; }

        private void RestorePhoneChatOnOpen(ref UpdateHandoff handoff)
        {
            try
            {
                var store = new PhoneChatStore(root);
                if (handoff != null)
                {
                    Guid id;
                    if (Guid.TryParseExact(handoff.PhoneChatId, "N", out id))
                    {
                        phoneStore = store;
                        phoneConversation = handoff.PhoneChatId;
                        phoneRevision = handoff.PhoneChatRevision;
                    }
                    return;
                }
                PhoneChatSaved saved = store.LoadCurrent();
                if (saved == null || !Directory.Exists(saved.Chat.Folder)) return;
                string paused = AgentSession.FindPausedFolder(root);
                if (paused != null && !paused.Equals(saved.Chat.Folder, StringComparison.OrdinalIgnoreCase)) return;
                phoneStore = store;
                phoneConversation = saved.Id;
                phoneRevision = saved.Revision;
                handoff = saved.Chat;
                phoneInterrupted = saved.WasBusy && paused == null;
                if (phoneInterrupted && handoff.Queue != null)
                    foreach (UpdateQueuedPrompt prompt in handoff.Queue) prompt.Blocked = true;
            }
            catch (Exception error)
            {
                phoneSaveError = "Could not restore phone chat history. " + error.Message;
                ChatErrorLog.Record(root, "Chat turn", error.Message);
            }
        }

        private void StartPhoneAutosave()
        {
            if (phoneSaveTimer == null)
            {
                phoneSaveTimer = new Timer { Interval = 2000 };
                phoneSaveTimer.Tick += delegate { SavePhoneChat(false); };
                phoneSaveTimer.Start();
            }
            if (phoneInterrupted)
            {
                phoneInterrupted = false;
                SetStatus("Previous run was interrupted. Review any pending work before continuing.", ReviewText);
            }
            phoneDirty = true;
        }

        private void MarkPhoneChatDirty()
        {
            if (phoneStore == null) return;
            phoneRevision++;
            phoneDirty = true;
        }

        private void SavePhoneChat(bool final)
        {
            if (phoneStore == null || (!final && (!phoneDirty || (phoneSaving != null && !phoneSaving.IsCompleted)))) return;
            try
            {
                if (final && phoneSaving != null) phoneSaving.GetAwaiter().GetResult();
                var file = CaptureChatHandoff();
                if (!busy && session != null) file.Session = session.SnapshotIdleConversation();
                var store = phoneStore;
                var saved = new PhoneChatSaved { Id = phoneConversation, Revision = phoneRevision, WasBusy = busy, Chat = file };
                phoneDirty = false;
                if (final) WritePhoneChat(store, saved); else phoneSaving = Task.Run(() => WritePhoneChat(store, saved));
            }
            catch (Exception error)
            {
                PhoneStatus("Could not save chat history. " + error.Message);
            }
        }

        private void WritePhoneChat(PhoneChatStore store, PhoneChatSaved saved)
        {
            try { store.Save(saved); phoneSaveError = null; }
            catch (Exception error)
            {
                ChatErrorLog.Record(root, "Chat turn", error.Message);
                string message = "Could not save chat history. " + error.Message;
                phoneSaveError = message;
                if (InvokeRequired) Dispatch(() => PhoneStatus(message));
                else PhoneStatus(message);
            }
        }

        private void StartNewPhoneConversation()
        {
            SavePhoneChatForClose();
            phoneConversation = Guid.NewGuid().ToString("N");
            MarkPhoneChatDirty();
        }

        private void SavePhoneChatForClose() { SavePhoneChat(true); }

        private void PhoneStatus(string message)
        {
            if (phoneStatus != null && !phoneStatus.IsDisposed) phoneStatus.Text = message;
        }

        private void ClosePhoneListener()
        {
            if (phoneServer == null) return;
            phoneServerGeneration++;
            phoneServer.Dispose();
            phoneServer = null;
            if (resetPhoneControls != null) resetPhoneControls();
        }

        private void ClosePhoneChat()
        {
            ClosePhoneListener();
            if (phoneSaveTimer != null) phoneSaveTimer.Dispose();
        }
    }
}
