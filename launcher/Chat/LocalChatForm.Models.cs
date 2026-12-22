using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private TabControl tabs;
        private TabPage modelPage;
        private ModelImporterPanel importer;
        private ChatModelLibrary modelLibrary;
        private ChatModelCatalog modelCatalog;
        private ChatFallbackSettings fallbackSettings;
        private ComboBox modelPicker, fallbackPicker;
        private CheckBox fallbackEnabled, fallbackError, fallbackNoReply, fallbackRefusal, fallbackUnsupported;
        private Button loadModelButton, continueOnModelButton, saveFallbackButton, keepModelButton;
        private Label loadedModelLabel, liveModelLabel, modelDetailsLabel, modelStatus;
        private bool switchingModel;
        private bool transferringModel;

        protected override void WndProc(ref Message message)
        {
            if (Program.OpenTabMessage != 0 && message.Msg == Program.OpenTabMessage && tabs != null)
            {
                long index = message.WParam.ToInt64();
                if (index >= 0 && index < tabs.TabCount)
                {
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    tabs.SelectedIndex = (int)index;
                    BringToFront();
                    Activate();
                }
                return;
            }
            base.WndProc(ref message);
        }

        private void SetUpModelTabs(string initialTab)
        {
            modelLibrary = new ChatModelLibrary(root);
            fallbackSettings = ChatFallbackSettings.Load(root);
            tabs = new LocalSectionTabs { Dock = DockStyle.Fill, AccessibleName = "Local AI sections" };
            ConfigureTabAppearance(tabs);
            var chatPage = new TabPage("Chat") { BackColor = Background };
            modelPage = new TabPage("Models") { BackColor = PanelColor, AutoScroll = true };
            var importPage = new TabPage("Importer") { BackColor = Background };
            tabs.TabPages.AddRange(new[] { chatPage, modelPage, importPage, BuildPermissionsPage(), BuildHandoffsPage(RunExternalHandoff, OpenAssistantSignIn), BuildToolsPage(), BuildConnectionsPage() });
            chatPage.Controls.Add(layout);
            EnableFileDrop(chatPage);
            importer = new ModelImporterPanel(root);
            importPage.Controls.Add(importer);
            BuildModelsPage();
            Controls.Add(tabs);

            modelLabel.Cursor = Cursors.Hand;
            modelLabel.Click += delegate { tabs.SelectedTab = modelPage; };
            tabs.SelectedIndexChanged += delegate { if (tabs.SelectedTab == modelPage) RefreshModelCatalog(); };
            importer.ModelImported += (sender, imported) => RefreshModelCatalog(imported.ProfilePath);
            importer.ImportStateChanged += delegate { UpdateActions(); StartPendingUpdate(); };

            if (initialTab == "importer") tabs.SelectedTab = importPage;
            if (initialTab == "models") tabs.SelectedTab = modelPage;
        }

        private void BuildModelsPage()
        {
            var content = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(24, 17, 18, 17), BackColor = PanelColor
            };
            modelPage.Controls.Add(content);

            var label = MakeLabel("Installed models", TextColor);
            label.Font = LocalBrand.HeadingFont(17f);
            label.AutoSize = true;
            content.Controls.Add(label);
            loadedModelLabel = AddModelLabel(content, "Reading the model library…", MutedColor);
            liveModelLabel = AddModelLabel(content, "Checking the local server…", AccentColor);
            liveModelLabel.AccessibleName = "Model running on the server";
            var modelActions = ModelActionsRow(content);
            modelPicker = AddModelPicker(modelActions, "Installed model");
            loadModelButton = MakeButton("Load model", 109, false);
            loadModelButton.Click += async delegate { await SwitchFromPickerAsync(); };
            modelActions.Controls.Add(loadModelButton);
            var refresh = MakeButton("Refresh", 87, false);
            refresh.Click += delegate { RefreshModelCatalog(); };
            modelActions.Controls.Add(refresh);
            modelDetailsLabel = AddModelLabel(content, "", MutedColor);
            continueOnModelButton = MakeButton("Load and continue chat", 176, true);
            continueOnModelButton.Click += async delegate { await ContinueOnPickedModelAsync(); };
            content.Controls.Add(continueOnModelButton);
            modelPicker.SelectedIndexChanged += delegate { UpdateModelActions(); };
            keepModelButton = MakeButton("Keep only loaded model…", 193, false);
            keepModelButton.Click += async delegate { await KeepLoadedModelAsync(); };
            content.Controls.Add(keepModelButton);

            fallbackEnabled = AddModelCheckBox(content, "Automatically try a fallback model");
            fallbackEnabled.Margin = new Padding(3, 15, 3, 4);
            var fallbackActions = ModelActionsRow(content);
            fallbackPicker = AddModelPicker(fallbackActions, "Fallback model");
            fallbackError = AddModelCheckBox(content, "Model or server error");
            fallbackNoReply = AddModelCheckBox(content, "Completed without a reply");
            fallbackRefusal = AddModelCheckBox(content, "Brief reply says it can't help");
            fallbackUnsupported = AddModelCheckBox(content, "Brief reply says the task is unsupported or can't be completed");
            AddModelLabel(content, "Fallback tries the prompt once, before any tool use. Load and continue chat carries your current chat.", MutedColor);
            saveFallbackButton = MakeButton("Save fallback settings", 171, false);
            saveFallbackButton.Click += delegate { SaveFallbackSettings(); };
            content.Controls.Add(saveFallbackButton);
            modelStatus = AddModelLabel(content, fallbackSettings.LoadError ?? "", ReviewText);
            SetUpActivityHelper(content);
            AddSoundPreference(content);
            fallbackEnabled.Checked = fallbackSettings.Enabled;
            fallbackError.Checked = fallbackSettings.OnBackendError;
            fallbackNoReply.Checked = fallbackSettings.OnNoReply;
            fallbackRefusal.Checked = fallbackSettings.OnExplicitUnableToHelp;
            fallbackUnsupported.Checked = fallbackSettings.OnCannotComplete;
        }

        private static Label AddModelLabel(Control container, string text, Color color)
        {
            var label = new Label { AutoSize = true, Text = text, ForeColor = color, MaximumSize = new Size(570, 0), Margin = new Padding(3, 4, 3, 5) };
            container.Controls.Add(label);
            return label;
        }

        private static FlowLayoutPanel ModelActionsRow(Control container)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Padding = Padding.Empty };
            container.Controls.Add(row);
            return row;
        }

        private static ComboBox AddModelPicker(Control container, string name)
        {
            var picker = new ComboBox
            {
                Width = 340, DropDownWidth = 490, DropDownStyle = ComboBoxStyle.DropDownList,
                Margin = new Padding(3, 7, 8, 3), AccessibleName = name, DisplayMember = "DisplayName",
                BackColor = InputColor, ForeColor = TextColor, FlatStyle = FlatStyle.Flat
            };
            container.Controls.Add(picker);
            return picker;
        }

        private static CheckBox AddModelCheckBox(Control container, string text)
        {
            var check = new CheckBox { Text = text, AutoSize = true, ForeColor = TextColor, Margin = new Padding(3, 3, 3, 3) };
            container.Controls.Add(check);
            return check;
        }

        private void RefreshModelCatalog(string importedProfile = null)
        {
            if (switchingModel || closing) return;
            try
            {
                var selection = modelPicker.SelectedItem as ChatModelInfo;
                var fallback = fallbackPicker.SelectedItem as ChatModelInfo;
                modelCatalog = modelLibrary.ReadCatalog();
                string selectedId = selection == null ? modelCatalog.Current.ProfileId : selection.Id;
                var imported = modelCatalog.Models.FirstOrDefault(item => String.Equals(item.ProfilePath, importedProfile, StringComparison.OrdinalIgnoreCase));
                if (imported != null) selectedId = imported.Id;
                FillModelPicker(modelPicker, modelCatalog.Models, selectedId);
                FillModelPicker(fallbackPicker, modelCatalog.Models, fallback == null ? fallbackSettings.TargetProfileId : fallback.Id);
                loadedModelLabel.Text = "Selected model · " + ChatModelLibrary.FriendlyName(modelCatalog.Current.ModelAlias);
                if (modelCatalog.Models.Length == 0) modelStatus.Text = "Use the Importer tab to add a downloaded GGUF model.";
                else if (imported != null) modelStatus.Text = "Added to the library. Open Models and choose Load model when ready.";
                else if (modelCatalog.Warnings.Length > 0) modelStatus.Text = modelCatalog.Warnings[0];
            }
            catch (Exception error)
            {
                modelCatalog = null;
                modelStatus.Text = "Could not read the model library. " + error.Message;
            }
            UpdateModelActions();
        }

        private static void FillModelPicker(ComboBox picker, ChatModelInfo[] models, string selectedId)
        {
            picker.BeginUpdate();
            try
            {
                picker.Items.Clear();
                picker.Items.AddRange(models);
                picker.SelectedIndex = Array.FindIndex(models, item => String.Equals(item.Id, selectedId, StringComparison.OrdinalIgnoreCase));
            }
            finally { picker.EndUpdate(); }
        }

        private void UpdateModelActions()
        {
            if (modelPicker == null || saveFallbackButton == null) return;
            var selected = modelPicker.SelectedItem as ChatModelInfo;
            bool available = modelCatalog != null && !computeSelected && !switchingModel && !transferringModel && !updating && pendingUpdate == null && !importer.IsImporting;
            bool ready = available && !busy && !HasPausedTask;
            loadModelButton.Enabled = ready && selected != null;
            bool canContinue = busy || (HasPausedTask ? session.CanRebindPausedModel : transcript.TextLength > 0);
            continueOnModelButton.Enabled = available && selected != null && !selected.IsCurrent && session != null &&
                canContinue && !pausingTurn && !stoppingTurn && approvals.Count == 0 && dictation == null;
            keepModelButton.Enabled = ready && modelCatalog.Models.Length > 1 && selected != null && selected.IsCurrent;
            saveFallbackButton.Enabled = !switchingModel && !updating;
            modelDetailsLabel.Text = selected == null ? "" :
                String.Format("{0}  ·  {1:N1} GiB  ·  {2:N0} context tokens", selected.Architecture, selected.ModelBytes / 1073741824.0, selected.ContextLength);
            hints.SetToolTip(loadModelButton, computeSelected ? "Select Use this PC in Connect to load a local model." : HasPausedTask ? "Resume or discard the saved task before changing models." : busy ? "Wait for the current task to finish." : "Load the selected model.");
            hints.SetToolTip(continueOnModelButton, "Save the current task, load the selected model, and continue with the saved chat history.");
            hints.SetToolTip(keepModelButton, "Keep the selected model after the app verifies it can generate. This removes the other imported copies.");
        }

        private void SaveFallbackSettings()
        {
            var target = fallbackPicker.SelectedItem as ChatModelInfo;
            var settings = new ChatFallbackSettings
            {
                Enabled = fallbackEnabled.Checked, TargetProfileId = target == null ? "" : target.Id,
                OnBackendError = fallbackError.Checked, OnNoReply = fallbackNoReply.Checked,
                OnExplicitUnableToHelp = fallbackRefusal.Checked, OnCannotComplete = fallbackUnsupported.Checked
            };
            try
            {
                settings.Save(root);
                fallbackSettings = settings;
                modelStatus.Text = "Fallback settings saved.";
            }
            catch (Exception error) { modelStatus.Text = error.Message; }
        }

        private async Task SwitchFromPickerAsync()
        {
            var model = modelPicker.SelectedItem as ChatModelInfo;
            if (model == null) return;
            string error = await LoadChatModelAsync(model);
            if (error == null) SetStatus("Model ready · " + model.DisplayName, AccentColor);
            else SetStatus(error, ReviewText);
            if (!StartPendingUpdate()) StartNextQueued();
        }

        private async Task ContinueOnPickedModelAsync()
        {
            var model = modelPicker.SelectedItem as ChatModelInfo;
            if (model == null || !continueOnModelButton.Enabled) return;
            var selectedSession = session;
            bool resumeSaved = false;
            UpdateSession transfer = null;
            transferringModel = true;
            tabs.SelectedIndex = 0;
            UpdateActions();
            try
            {
                if (busy && !await PauseCurrentTaskAsync(true)) return;
                if (closing || session != selectedSession) return;
                resumeSaved = HasPausedTask;
                if (resumeSaved && !selectedSession.CanRebindPausedModel)
                    throw new InvalidOperationException("This saved task has a tool action that needs review before switching.");
                if (!resumeSaved)
                {
                    transfer = await selectedSession.WaitForUpdateAsync();
                    if (transfer == null)
                        throw new InvalidOperationException("There is no completed or paused model conversation to transfer.");
                }
                string error = await LoadChatModelAsync(model, true, delegate
                {
                    if (resumeSaved) selectedSession.RebindPausedModel();
                    else selectedSession.RestoreTransferredModelSession(transfer);
                });
                if (error != null)
                {
                    SetStatus(error, ReviewText);
                    return;
                }
                AppendText("\r\n\r\nContinuing this chat on " + model.DisplayName + ".", roleFont, AccentColor);
            }
            catch (Exception error) { SetStatus(error.Message, ReviewText); return; }
            finally
            {
                transferringModel = false;
                UpdateActions();
            }

            if (resumeSaved) await ResumeTaskAsync(null, attachmentRevision);
            else
            {
                const string followUp = "Continue the latest task using this saved conversation and its tool results. Do only work still outstanding. If it is already complete, briefly confirm that. Ask before repeating an action whose outcome is unclear.";
                await SubmitPromptAsync(new QueuedPrompt { Folder = folder, Prompt = followUp, Paths = new string[0], FallbackAttempted = true }, false, false);
            }
        }

        private async Task<string> LoadChatModelAsync(ChatModelInfo model, bool carryChat = false, Action onReady = null)
        {
            if (busy || (!carryChat && (HasPausedTask || transferringModel)) || switchingModel || closing || updating || pendingUpdate != null || importer.IsImporting)
                return "Wait for the current task, import, or update before changing models.";

            switchingModel = true;
            string message = "Loading " + model.DisplayName + "…";
            SetStatus(message, AccentColor);
            modelStatus.Text = message;
            UpdateActions();
            ChatModelChange change = null;
            try
            {
                string failure;
                try
                {
                    var catalog = modelLibrary.ReadCatalog();
                    change = await modelLibrary.SelectAsync(model.Id, catalog.Current.ConfigurationHash);
                    Uri backend = await WaitForSelectedModelAsync(change.Current.ModelAlias);
                    if (!String.Equals(modelLibrary.ReadCurrent().ProfileId, model.Id, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The selected model changed while it was loading.");
                    if (carryChat) await VerifyModelReplyAsync(backend, change.Current.ModelAlias);
                    if (onReady != null) onReady();
                    connectedModel = change.Current.ModelAlias;
                    modelStatus.Text = model.DisplayName + " is ready.";
                    return null;
                }
                catch (Exception error)
                {
                    ChatErrorLog.Record(root, "Model load", error.Message);
                    failure = "Could not load " + model.DisplayName + ". " + error.Message;
                }
                if (change != null && change.CanRestore)
                {
                    try
                    {
                        await modelLibrary.RestoreAsync(change);
                        await WaitForSelectedModelAsync(change.Previous.ModelAlias);
                    }
                    catch (Exception restoreError) { failure += " Could not restore the previous selection. " + restoreError.Message; }
                }
                modelStatus.Text = failure;
                return failure;
            }
            finally
            {
                switchingModel = false;
                RefreshModelCatalog();
                RefreshSelectedModel();
                UpdateActions();
            }
        }

        private async Task<Uri> WaitForSelectedModelAsync(string alias)
        {
            var plan = await RunModelWorkerAsync("Start-LocalAgent.ps1", "-PrepareForChat", "LOCALAI_PLAN ");
            object reported, address;
            if (!plan.TryGetValue("Model", out reported) || !String.Equals(alias, reported as string, StringComparison.Ordinal))
                throw new InvalidOperationException("The model server loaded a different model.");
            Uri backend;
            if (!plan.TryGetValue("BaseUrl", out address) || !Uri.TryCreate(address as string, UriKind.Absolute, out backend) ||
                backend.Scheme != Uri.UriSchemeHttp || !backend.IsLoopback || backend.UserInfo.Length != 0)
                throw new InvalidOperationException("The model helper did not return a local server address.");
            return backend;
        }

        private async Task VerifyModelReplyAsync(Uri backend, string alias)
        {
            SetStatus("Checking the new model before continuing…", AccentColor);
            var serializer = new JavaScriptSerializer();
            byte[] body = Encoding.UTF8.GetBytes(serializer.Serialize(new
            {
                model = alias, max_tokens = 32, temperature = 0,
                system = "This is a brief local connection test.",
                messages = new[] { new { role = "user", content = "Reply with READY." } }
            }));
            var request = (HttpWebRequest)WebRequest.Create(new Uri(backend, "/v1/messages"));
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Headers["anthropic-version"] = "2023-06-01";
            request.ContentLength = body.Length;
            using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(90)))
            using (timeout.Token.Register(request.Abort))
            {
                try
                {
                    using (var output = await request.GetRequestStreamAsync()) await output.WriteAsync(body, 0, body.Length);
                    using (var response = await request.GetResponseAsync())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        var result = serializer.DeserializeObject(await reader.ReadToEndAsync()) as System.Collections.Generic.Dictionary<string, object>;
                        object content;
                        var parts = result != null && result.TryGetValue("content", out content) ? content as object[] : null;
                        if (parts == null || !parts.OfType<System.Collections.Generic.Dictionary<string, object>>().Any(block =>
                            block.ContainsKey("type") && Object.Equals(block["type"], "text") && block.ContainsKey("text") && !String.IsNullOrWhiteSpace(block["text"] as string)))
                            throw new InvalidOperationException("The new model loaded but returned no chat text during its connection test.");
                    }
                }
                catch (WebException error)
                {
                    if (error.Response != null) error.Response.Dispose();
                    throw new InvalidOperationException(timeout.IsCancellationRequested ? "The model's connection test timed out." : "The local chat endpoint rejected the connection test. " + error.Message);
                }
            }
        }

        private async Task KeepLoadedModelAsync()
        {
            var model = modelPicker.SelectedItem as ChatModelInfo;
            if (model == null || !keepModelButton.Enabled) return;
            var confirmed = MessageBox.Show(this, "Keep " + model.DisplayName + " and delete the other imported model copies after this model passes a generation check? Original downloads outside this library will stay where they are.",
                "Keep only this model", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (confirmed != DialogResult.Yes || !keepModelButton.Enabled) return;
            switchingModel = true;
            UpdateActions();
            try
            {
                var current = modelLibrary.ReadCurrent();
                if (!String.Equals(current.ProfileId, model.Id, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The selected model changed. Refresh the model list.");
                var receipt = await RunModelWorkerAsync("Keep-ModelFromChat.ps1",
                    "-Root \"" + root.TrimEnd(Path.DirectorySeparatorChar) + "\" -ProfileId " + model.Id +
                    " -ExpectedConfigurationHash " + current.ConfigurationHash, "LOCALAI_KEEP_MODEL ");
                object requested;
                modelStatus.Text = receipt.TryGetValue("Requested", out requested) && Object.Equals(requested, true) ?
                    "Removal scheduled. The other imports are removed only after verification. Refresh to check the library." : "There are no other imported models to remove.";
            }
            catch (Exception error) { modelStatus.Text = error.Message; }
            finally
            {
                switchingModel = false;
                UpdateActions();
                StartPendingUpdate();
            }
        }

        private async Task<System.Collections.Generic.Dictionary<string, object>> RunModelWorkerAsync(string script, string arguments, string prefix)
        {
            string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var options = new ProcessStartInfo(shell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" +
                Path.Combine(root, script) + "\" " + arguments)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false)
            };
            using (var worker = Process.Start(options))
            {
                var result = await ChatProcessOutput.ReadAsync(worker, prefix);
                if (result.ExitCode != 0 || result.Line == null)
                    throw new InvalidOperationException(String.IsNullOrWhiteSpace(result.Error) ? "The model helper did not complete." : result.Error.Trim());
                var plan = new JavaScriptSerializer().Deserialize<System.Collections.Generic.Dictionary<string, object>>(result.Line.Substring(prefix.Length));
                if (plan == null) throw new InvalidOperationException("The model helper returned an invalid result.");
                return plan;
            }
        }

        private ChatModelInfo ChooseFallbackModel(QueuedPrompt item, string error, bool stopped, bool usedTools, out ChatFallbackReason reason)
        {
            reason = ChatFallbackReason.None;
            if (item == null || item.FallbackAttempted || closing || pausingTurn || switchingModel || updating || pendingUpdate != null || importer.IsImporting ||
                !fallbackSettings.ShouldFallback(reply.ToString(), error, stopped, false, usedTools, out reason)) return null;
            try
            {
                var catalog = modelLibrary.ReadCatalog();
                return catalog.Models.FirstOrDefault(model => !model.IsCurrent &&
                    String.Equals(model.Id, fallbackSettings.TargetProfileId, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception failure)
            {
                modelStatus.Text = "Could not read the fallback model. " + failure.Message;
                return null;
            }
        }

        private static string DescribeFallbackReason(ChatFallbackReason reason)
        {
            switch (reason)
            {
                case ChatFallbackReason.BackendError: return "model or server error";
                case ChatFallbackReason.NoReply: return "no reply";
                case ChatFallbackReason.ExplicitUnableToHelp: return "the first model said it couldn't help";
                default: return "the first model couldn't complete the request";
            }
        }
    }
}
