using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private const string LightActivityModel = "Qwen3.5-0.8B-Q8_0.gguf";
        private const string LargerActivityModel = "Qwen3-4B-Instruct-2507-Q4_K_M.gguf";
        private const string DefiantActivityModel = ActivityModelHost.DefiantModel;
        private readonly AgentActivity activity = new AgentActivity();
        private ActivityModelHost activityHost;
        private CancellationTokenSource activityLifetime;
        private System.Windows.Forms.Timer activityTimer;
        private Label activityHelperLabel;
        private string activityLine = "Ready for a task.", activityHelper = "";
        private string activitySelection = LightActivityModel, activityDevice;
        private TimeSpan lastActivityUpdate;
        private DateTime activityReleaseAt = DateTime.MaxValue;
        private int activityVersion;
        private int activityQueueCount;
        private bool activityInFlight;

        private sealed class ActivityChoice
        {
            public string DisplayName { get; private set; }
            public readonly string Id;
            public ActivityChoice(string id, string name) { Id = id; DisplayName = name; }
        }

        private void BuildActivityLine(TableLayoutPanel header)
        {
            activityHelperLabel = MakeLabel("", MutedColor);
            activityHelperLabel.AutoEllipsis = true;
            activityHelperLabel.TextAlign = ContentAlignment.MiddleRight;
            activityHelperLabel.AccessibleName = "Status helper activity";
            header.Controls.Add(activityHelperLabel, 1, 2);
        }

        private void SetUpActivityHelper(Control models)
        {
            activityHost = new ActivityModelHost(root, new[] { LightActivityModel, LargerActivityModel, DefiantActivityModel });
            activityHost.OutputMeterChanged += sample => Dispatch(delegate
            {
                if (closing) return;
                helperOutput = sample;
                RefreshOutputRates();
            });
            activityLifetime = new CancellationTokenSource();
            ReadActivityPreference();
            string preferredDevice = activityDevice;
            bool appliedByUser = false;
            var title = AddModelLabel(models, "Activity updates", TextColor);
            title.Font = roleFont;
            title.Margin = new Padding(3, 15, 3, 5);
            AddModelLabel(models, "The status model updates the activity line in Chat. It uses system RAM in CPU mode.", MutedColor);
            var row = ModelActionsRow(models);
            var picker = AddModelPicker(row, "Status model");
            var available = activityHost.ReadAvailableModels();
            picker.Items.Add(new ActivityChoice("", "Live activity only"));
            if (available.Contains(LightActivityModel)) picker.Items.Add(new ActivityChoice(LightActivityModel, "Qwen3.5 0.8B · default"));
            if (available.Contains(LargerActivityModel)) picker.Items.Add(new ActivityChoice(LargerActivityModel, "Qwen3 4B Instruct"));
            if (available.Contains(DefiantActivityModel)) picker.Items.Add(new ActivityChoice(DefiantActivityModel, "Defiant 9B"));
            picker.SelectedItem = picker.Items.OfType<ActivityChoice>().FirstOrDefault(item => item.Id == activitySelection) ?? picker.Items[0];
            var deviceRow = ModelActionsRow(models);
            var device = AddModelPicker(deviceRow, "Status model device");
            device.Items.Add(new ActivityChoice(null, "CPU · system RAM"));
            device.SelectedIndex = 0;
            var save = MakeButton("Apply status model", 156, false);
            deviceRow.Controls.Add(save);
            var note = AddModelLabel(models, "", MutedColor);
            save.Click += delegate
            {
                try
                {
                    var choice = (ActivityChoice)picker.SelectedItem;
                    var target = (ActivityChoice)device.SelectedItem;
                    SelectActivityHelper(choice.Id, target.Id);
                    SaveActivityPreference(choice.Id, target.Id);
                    appliedByUser = true;
                    note.Text = "Status model preference saved.";
                }
                catch (Exception error) { note.Text = error.Message; }
            };
            models.Disposed += delegate { StopActivityHelper(); };
            Shown += async delegate
            {
                try
                {
                    if (activityHost == null || activityLifetime == null) return;
                    var choices = await activityHost.ReadAvailableDevicesAsync(activityLifetime.Token);
                    if (closing || device.IsDisposed) return;
                    foreach (string id in choices.Where(id => id != "CPU"))
                        device.Items.Add(new ActivityChoice(id, id + " · secondary GPU"));
                    if (appliedByUser) return;
                    if (preferredDevice == null)
                    {
                        if (device.Items.Count == 1) note.Text = "No supported secondary GPU found.";
                        return;
                    }
                    var selected = device.Items.OfType<ActivityChoice>().FirstOrDefault(choice => choice.Id == preferredDevice);
                    if (selected != null)
                    {
                        device.SelectedItem = selected;
                        SelectActivityHelper(activitySelection, preferredDevice);
                    }
                    else note.Text = "The selected GPU is unavailable. Using CPU for this run.";
                }
                catch (Exception) { }
            };

            SelectActivityHelper(((ActivityChoice)picker.SelectedItem).Id, null);
            activityTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            activityTimer.Tick += RefreshActivitySummary;
            activityTimer.Start();
        }

        private string ActivityPreferencePath { get { return Path.Combine(root, "Settings", "activity-model.txt"); } }

        private void ReadActivityPreference()
        {
            try
            {
                if (!File.Exists(ActivityPreferencePath) || new FileInfo(ActivityPreferencePath).Length > 1024) return;
                string[] lines = File.ReadAllLines(ActivityPreferencePath);
                if (lines.Length > 0 && (lines[0] == "" || lines[0] == LightActivityModel || lines[0] == LargerActivityModel || lines[0] == DefiantActivityModel))
                    activitySelection = lines[0];
                if (lines.Length > 1 && System.Text.RegularExpressions.Regex.IsMatch(lines[1], @"\ACUDA[1-9][0-9]*\z")) activityDevice = lines[1];
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SaveActivityPreference(string model, string device)
        {
            string path = ActivityPreferencePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, new[] { model, device ?? "" });
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private void SelectActivityHelper(string filename, string device)
        {
            string selection = activityQuestionsOwnHost && filename != DefiantActivityModel ? LargerActivityModel : filename;
            activityHost.SelectModel(String.IsNullOrEmpty(selection) ? null : selection, device);
            activitySelection = filename;
            activityDevice = device;
            helperOutput = null;
            RefreshOutputRates();
            activityReleaseAt = DateTime.MaxValue;
            activityVersion++;
            if (activityQuestionModelLabel != null)
                activityQuestionModelLabel.Text = ActivityQuestionModelName() + " · Local activity";
            ShowActivityHelper(String.IsNullOrEmpty(filename) ? "" : "Status helper ready · " + ActivityModelName());
        }

        private void ApplyActivityModel()
        {
            string selection = activityQuestionsOwnHost && activitySelection != DefiantActivityModel ? LargerActivityModel : activitySelection;
            activityHost.SelectModel(String.IsNullOrEmpty(selection) ? null : selection, activityDevice);
        }

        private string ActivityModelName()
        {
            if (activitySelection == DefiantActivityModel) return "Defiant 9B";
            return activitySelection == LargerActivityModel ? "Qwen3 4B" : "Qwen3.5 0.8B";
        }

        private string ActivityQuestionModelName() { return activitySelection == DefiantActivityModel ? "Defiant 9B" : "Qwen3 4B"; }

        private void ResetActivity(AgentActivityPhase phase)
        {
            activity.Reset(phase);
            lastActivityUpdate = TimeSpan.Zero;
            ShowActivity();
        }

        private void ChangeActivity(AgentActivityPhase phase, string tool = null)
        {
            if (activity.Change(phase, tool)) ShowActivity();
        }

        private void ShowActivity()
        {
            activityVersion++;
            inlineSummary = null;
            activityQueueCount = CurrentQueueCount();
            string[] lines = activity.Lines(activityQueueCount);
            ShowActivityLine(lines.Length > 1 ? lines[1] : lines[0]);
        }

        private void ShowActivityLine(string text)
        {
            activityLine = text;
            RefreshInlineActivity();
            RefreshSuggestedPrompt();
        }

        private void ShowActivityHelper(string text)
        {
            activityHelper = text;
            if (activityHelperLabel == null || activityHelperLabel.IsDisposed) return;
            activityHelperLabel.Text = text;
            hints.SetToolTip(activityHelperLabel, text);
        }

        private async void RefreshActivitySummary(object sender, EventArgs args)
        {
            if (activityQuestionsOwnHost)
            {
                if (!activityQuestionPending && DateTime.UtcNow >= activityQuestionsUntil) ReleaseActivityQuestions();
                return;
            }
            if (closing || activityInFlight || activityHost == null || String.IsNullOrEmpty(activitySelection)) return;
            if (DateTime.UtcNow >= activityReleaseAt && (!busy || activitySelection != DefiantActivityModel))
            {
                var idleHost = activityHost;
                activityReleaseAt = DateTime.MaxValue;
                bool released = await System.Threading.Tasks.Task.Run(() => idleHost.ReleaseIdleServer());
                if (!released && !closing && activityReleaseAt == DateTime.MaxValue)
                    activityReleaseAt = DateTime.UtcNow.AddSeconds(5);
                return;
            }
            if (!busy || pausingTurn || stoppingTurn || updating || approvals.Count > 0 ||
                !ActivityUpdateDue(turnClock.Elapsed, lastActivityUpdate)) return;
            string snapshot = ActivityQuestionSnapshot(false);
            string[] evidence = ActivityUpdateEvidence();
            if (evidence.Length == 0) return;
            int version = activityVersion;
            int serial = turnSerial;
            string model = activitySelection;
            string device = activityDevice;
            activityInFlight = true;
            lastActivityUpdate = turnClock.Elapsed;
            ShowActivityHelper(ActivityModelName() + " · preparing an update");
            try
            {
                string summary = evidence[0];
                if (evidence.Length > 1)
                {
                    var input = new ActivityModelInput { Operation = "Local AI chat", Phase = activity.Phase.ToString(),
                        Detail = snapshot, Candidates = evidence };
                    summary = await activityHost.SummarizeAsync(input, activityLifetime.Token) ?? summary;
                }
                if (closing || activityQuestionsOwnHost || model != activitySelection || device != activityDevice) return;
                if (busy && serial == turnSerial && version == activityVersion && !String.IsNullOrEmpty(summary))
                {
                    inlineSummary = ShortActivity() + " · " + summary;
                    ShowActivityLine(ConfirmedActivity() + " " + summary);
                }
                ShowActivityHelper("Status helper ready · " + ActivityModelName());
                activityReleaseAt = DateTime.UtcNow.AddSeconds(30);
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!closing && !activityQuestionsOwnHost && model == activitySelection && device == activityDevice)
                {
                    ShowActivityHelper("Status helper unavailable · showing live activity");
                    activityReleaseAt = DateTime.UtcNow.AddSeconds(30);
                }
            }
            finally { activityInFlight = false; }
        }

        private void StopActivityHelper()
        {
            StopActivityQuestion();
            if (activityTimer != null) { activityTimer.Dispose(); activityTimer = null; }
            if (activityLifetime != null) { activityLifetime.Cancel(); activityLifetime.Dispose(); activityLifetime = null; }
            if (activityHost != null) { activityHost.Dispose(); activityHost = null; }
        }
    }
}
