using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private bool computeSelected;
        private Label computeStatus;
        private Button pairComputeButton, useThisPcButton;

        private Control BuildComputeControls()
        {
            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 9), Padding = new Padding(10, 5, 10, 5),
                BackColor = PanelColor, ColumnCount = 1, RowCount = 5 };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 24, 30, 30, 43, 27 }) panel.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            panel.Controls.Add(MakeLabel("Run the main model on another PC", TextColor), 0, 0);
            panel.Controls.Add(MakeLabel("Start Compute Host on the other PC and paste its pairing code.", MutedColor), 0, 1);
            var code = new TextBox { Dock = DockStyle.Top, BorderStyle = BorderStyle.FixedSingle, UseSystemPasswordChar = true,
                BackColor = InputColor, ForeColor = TextColor, MaxLength = 220, AccessibleName = "Model PC pairing code" };
            panel.Controls.Add(code, 0, 2);
            var actions = MakeActions();
            pairComputeButton = MakeButton("Connect model PC", 153, true);
            useThisPcButton = MakeButton("Use this PC", 112, false);
            actions.Controls.AddRange(new Control[] { pairComputeButton, useThisPcButton });
            string installers = Path.Combine(root, "Installers", "Second PC");
            if (Directory.Exists(installers))
            {
                var openPackage = MakeButton("Installer folder", 125, false);
                openPackage.Click += delegate
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installers) { UseShellExecute = true }); }
                    catch (Exception error) { SetComputeStatus(error.Message); }
                };
                actions.Controls.Add(openPackage);
            }
            panel.Controls.Add(actions, 0, 3);
            computeStatus = MakeLabel("This PC is selected.", MutedColor);
            computeStatus.AutoEllipsis = true;
            computeStatus.AccessibleName = "Active compute PC";
            panel.Controls.Add(computeStatus, 0, 4);
            try { computeSelected = ComputePairStore.Load(root) != null; }
            catch (Exception error) { SetComputeStatus(error.Message); }
            if (computeSelected) SetComputeStatus("The paired PC is selected for the main model.");
            pairComputeButton.Click += async delegate
            {
                try
                {
                    if (await ChangeComputeAsync(ComputePair.Parse(code.Text))) code.Clear();
                }
                catch (Exception error) { SetComputeStatus(error.Message); }
            };
            useThisPcButton.Click += async delegate { await ChangeComputeAsync(null); };
            return panel;
        }

        private void SetComputeStatus(string message)
        {
            if (computeStatus == null || computeStatus.IsDisposed) return;
            computeStatus.Text = message;
            hints.SetToolTip(computeStatus, message);
        }

        private void UpdateComputeControls()
        {
            if (pairComputeButton == null) return;
            bool available = !busy && !updating && !switchingModel && !transferringModel && !closing && pendingUpdate == null && dictation == null;
            pairComputeButton.Enabled = available;
            useThisPcButton.Enabled = available && computeSelected;
        }

        private async Task<bool> ChangeComputeAsync(ComputePair next)
        {
            if (busy || closing || updating || switchingModel || transferringModel || pendingUpdate != null || session == null) return false;
            if (HasPausedTask && !session.CanRebindPausedModel)
            {
                SetComputeStatus("Review the saved tool action before moving this chat.");
                return false;
            }
            var selected = session;
            transferringModel = true;
            UpdateActions();
            try
            {
                if (next != null)
                {
                    SetComputeStatus("Checking the encrypted connection and model…");
                    using (var test = ComputeRelay.ForDesktop(next))
                    {
                        var catalog = await LocalModelHost.CheckAsync("http://127.0.0.1:" + test.Port);
                        if (!catalog.Models.Contains(ComputePair.ApiAlias))
                            throw new InvalidOperationException("This PC is not serving the bundled Qwen3 4B model.");
                    }
                }
                if (closing || selected != session) return false;
                var previous = ComputePairStore.Load(root);
                bool changedModel = previous == null || next == null || previous.Identity != next.Identity;
                var history = await selected.WaitForUpdateAsync();
                if (closing || selected != session) return false;
                ComputePairStore.Save(root, next);
                try
                {
                    if (HasPausedTask && changedModel) selected.RebindPausedModel();
                    else if (!HasPausedTask && history != null && changedModel) selected.RestoreTransferredModelSession(history);
                }
                catch { ComputePairStore.Save(root, previous); throw; }
                computeSelected = next != null;
                if (computeSelected && activityHost != null)
                {
                    StopActivityQuestion();
                    ReleaseActivityQuestions();
                    var helper = activityHost;
                    if (!await Task.Run(() => helper.ReleaseIdleServer())) activityReleaseAt = DateTime.UtcNow;
                    ShowActivityHelper("");
                }
                RefreshSelectedModel();
                RefreshModelLoading();
                SetComputeStatus(computeSelected ? "Connected. Chat inference will run on " + next.Address + "." : "This PC is selected.");
                SetStatus(computeSelected ? "Model PC connected" : "This PC selected", AccentColor);
                if (computeSelected)
                {
                    try { await ReleaseLocalModelAsync(); }
                    catch (Exception) { SetComputeStatus("Model PC connected. Could not release the local server."); }
                }
                return true;
            }
            catch (Exception error) { SetComputeStatus("Could not switch compute. " + error.Message); return false; }
            finally
            {
                transferringModel = false;
                if (!closing) { UpdateActions(); StartNextQueued(); }
            }
        }

        private async Task ReleaseLocalModelAsync()
        {
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" +
                Path.Combine(root, "Stop-LocalAI.ps1") + "\" -RequireIdle -NoDialogs") { WorkingDirectory = root,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var process = System.Diagnostics.Process.Start(start))
            {
                var result = await ChatProcessOutput.ReadAsync(process, "Local AI stopped.");
                if (result.ExitCode != 0) SetComputeStatus("Model PC connected. The local server is still in use by another task.");
            }
        }

        private static string ComputeModelLabel(string alias) { return alias == ComputePair.ApiAlias ? ComputePair.Alias : ChatModelLibrary.FriendlyName(alias); }
    }
}
