using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private ModelLoadingMonitor modelLoadingMonitor;
        private Panel modelLoadingPanel;
        private Label modelLoadingTitle, modelLoadingMemory;
        private ProgressBar modelLoadingBar;
        private bool loadingReadInProgress;

        private void SetUpLoadingPanel()
        {
            modelLoadingMonitor = new ModelLoadingMonitor(root);
            modelLoadingPanel = new Panel { Dock = DockStyle.Fill, BackColor = PanelColor, Padding = new Padding(22, 2, 22, 3), Margin = Padding.Empty };
            var cells = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Margin = Padding.Empty };
            cells.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            cells.RowStyles.Add(new RowStyle(SizeType.Absolute, 23));
            cells.RowStyles.Add(new RowStyle(SizeType.Absolute, 11));
            cells.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            modelLoadingTitle = MakeLabel("Checking model status…", TextColor);
            modelLoadingTitle.Font = roleFont;
            modelLoadingTitle.AccessibleName = "Model loading status";
            modelLoadingMemory = MakeLabel("", MutedColor);
            modelLoadingMemory.AccessibleName = "Model and system RAM";
            modelLoadingBar = new ProgressBar { Dock = DockStyle.Fill, Margin = Padding.Empty, AccessibleName = "Estimated model progress" };
            cells.Controls.Add(modelLoadingTitle, 0, 0);
            cells.Controls.Add(modelLoadingBar, 0, 1);
            cells.Controls.Add(modelLoadingMemory, 0, 2);
            modelLoadingPanel.Controls.Add(cells);
            layout.Controls.Add(modelLoadingPanel, 0, 1);
            modelLoadingPanel.Visible = false;
        }

        private async void RefreshModelLoading()
        {
            if (modelLoadingMonitor == null || loadingReadInProgress || closing) return;
            if (computeSelected)
            {
                modelLoadingPanel.Visible = false;
                layout.RowStyles[1].Height = 0;
                if (liveModelLabel != null) liveModelLabel.Text = "Compute on paired PC";
                return;
            }
            loadingReadInProgress = true;
            try
            {
                var sample = await modelLoadingMonitor.ReadAsync();
                if (!closing && !IsDisposed && !computeSelected) ShowModelLoading(sample);
            }
            finally { loadingReadInProgress = false; }
        }

        private void ShowModelLoading(ModelLoadingSample sample)
        {
            if (liveModelLabel != null)
            {
                string running = sample != null && sample.State == ModelLoadingState.Ready ?
                    "Running · " + ChatModelLibrary.FriendlyName(sample.ModelName) :
                    sample != null && sample.State == ModelLoadingState.Loading ?
                    "Loading · " + ChatModelLibrary.FriendlyName(sample.ModelName) : "Server ready status unavailable";
                liveModelLabel.Text = running;
                liveModelLabel.AccessibleDescription = running;
            }
            bool visible = sample != null && (sample.State == ModelLoadingState.Loading || sample.State == ModelLoadingState.Ready || switchingModel);
            modelLoadingPanel.Visible = visible;
            layout.RowStyles[1].Height = visible ? 64 : 0;
            if (!visible) return;

            bool ready = sample.State == ModelLoadingState.Ready;
            string modelName = ChatModelLibrary.FriendlyName(String.IsNullOrWhiteSpace(sample.ModelName) ? null : sample.ModelName);
            string heading = ready ? "Ready · " + modelName : "Loading · " + modelName;
            if (!ready && sample.EstimatedPercent.HasValue && sample.ReadBytes.HasValue && sample.ModelBytes.HasValue)
                heading += " · ~" + GiB(Math.Min(sample.ReadBytes.Value, sample.ModelBytes.Value)) + " / " + GiB(sample.ModelBytes.Value) + " read";
            modelLoadingTitle.Text = heading;
            modelLoadingTitle.AccessibleDescription = heading;
            hints.SetToolTip(modelLoadingTitle, heading);

            bool estimateAvailable = ready || sample.EstimatedPercent.HasValue;
            modelLoadingBar.Style = estimateAvailable ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            if (estimateAvailable)
                modelLoadingBar.Value = ready ? 100 : Math.Max(0, Math.Min(99, (int)sample.EstimatedPercent.Value));

            string memory = sample.ProcessWorkingSetBytes.HasValue ? "Model process RAM " + GiB(sample.ProcessWorkingSetBytes.Value) : "Model process RAM unavailable";
            if (sample.SystemTotalBytes.HasValue && sample.SystemAvailableBytes.HasValue)
                memory += " · System RAM " + GiB(sample.SystemTotalBytes.Value - sample.SystemAvailableBytes.Value) + " / " + GiB(sample.SystemTotalBytes.Value) + " used";
            modelLoadingMemory.Text = memory;
            modelLoadingMemory.AccessibleDescription = memory;
            hints.SetToolTip(modelLoadingMemory, "Model process RAM is its resident system memory. GPU memory is separate.");
        }

        private static string GiB(double bytes)
        {
            return (bytes / (1024 * 1024 * 1024.0)).ToString("0.0", CultureInfo.CurrentCulture) + " GiB";
        }
    }
}
