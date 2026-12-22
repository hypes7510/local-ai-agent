using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private int inlineActivityStart = -1, inlineActivityLength;
        private string inlinePainted, inlineSummary, suggestedPrompt;
        private Font inlineActivityFont;
        private Label draftActivityHint;
        private GenerationSample mainOutput, helperOutput;
        private int lastMainOutputCount;
        private double? lastMainOutputRate;
        private double? lastCombinedOutputRate;

        internal static bool ActivityUpdateDue(TimeSpan elapsed, TimeSpan lastUpdate)
        {
            TimeSpan cadence = TimeSpan.FromMinutes(elapsed.TotalMinutes >= 10 ? 5 : 2);
            return elapsed - lastUpdate >= cadence;
        }

        private void BeginInlineActivity()
        {
            AppendText("\r\n", bodyFont, MutedColor);
            inlineActivityStart = transcript.TextLength;
            inlineActivityLength = 0;
            inlinePainted = inlineSummary = null;
            lastActivityUpdate = TimeSpan.Zero;
            lastMainOutputCount = 0;
            lastMainOutputRate = null;
            lastCombinedOutputRate = null;
            helperOutput = null;
            RefreshInlineActivity();
            RefreshSuggestedPrompt();
            RefreshOutputRates();
        }

        private void RefreshInlineActivity()
        {
            if (inlineActivityStart < 0 || transcript == null || transcript.IsDisposed ||
                inlineActivityStart + inlineActivityLength > transcript.TextLength) return;
            string line = "Activity · " + (inlineSummary == null ? ShortActivity() : ClipInlineSummary(inlineSummary, 140));
            if (inlinePainted == line) return;
            if (inlineActivityFont == null) inlineActivityFont = new Font(Font.FontFamily, 9f, FontStyle.Italic);
            inlineActivityLength = transcript.ReplaceFormatted(inlineActivityStart, inlineActivityLength, line, inlineActivityFont, MutedColor);
            inlinePainted = line;
            MarkPhoneChatDirty();
        }

        private string ShortActivity()
        {
            switch (activity.Phase)
            {
                case AgentActivityPhase.Starting: return "Starting task";
                case AgentActivityPhase.Preparing: return "Reading prompt";
                case AgentActivityPhase.Replying: return "Writing reply";
                case AgentActivityPhase.Tool: return AgentActivity.ToolLabel(activity.Tool);
                case AgentActivityPhase.Result: return "Tool result received";
                case AgentActivityPhase.Approval: return "Waiting for approval";
                case AgentActivityPhase.Saving: return "Saving progress";
                case AgentActivityPhase.Paused: return "Paused";
                case AgentActivityPhase.Finished: return "Reply finished";
                case AgentActivityPhase.NeedsAttention: return "Needs attention";
                case AgentActivityPhase.Updating: return "Installing update";
                default: return "Ready";
            }
        }

        private static string ClipInlineSummary(string text, int maximum)
        {
            if (text.Length <= maximum) return text;
            int cutoff = text.LastIndexOf(' ', maximum);
            if (cutoff > 0) return text.Substring(0, cutoff).TrimEnd('.') + "…";
            if (Char.IsHighSurrogate(text[maximum - 1])) maximum--;
            return text.Substring(0, maximum) + "…";
        }

        private void RefreshSuggestedPrompt()
        {
            if (draftActivityHint == null || draft == null) return;
            string suggestion = null;
            if (draft.TextLength == 0 && !closing && !updating && dictation == null)
            {
                switch (activity.Phase)
                {
                    case AgentActivityPhase.Preparing:
                    case AgentActivityPhase.Tool:
                    case AgentActivityPhase.Replying:
                    case AgentActivityPhase.Result:
                        suggestion = "Summarize the progress and give me the next step.";
                        break;
                    case AgentActivityPhase.Paused:
                        suggestion = "Continue from the saved checkpoint with one small step.";
                        break;
                    case AgentActivityPhase.Approval:
                    case AgentActivityPhase.NeedsAttention:
                        suggestion = "Tell me what needs my attention and what you tried.";
                        break;
                    case AgentActivityPhase.Finished:
                        suggestion = "What did you verify, and what is still open?";
                        break;
                }
            }
            suggestedPrompt = suggestion;
            draftActivityHint.Text = suggestion == null ? "Message" : "Tab to fill · " + suggestion;
            draftActivityHint.AccessibleName = suggestion == null ? "Message" : "Suggested prompt. Press Tab to fill. " + suggestion;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Tab && draft != null && draft.Focused && draft.TextLength == 0 && !draft.ReadOnly &&
                !String.IsNullOrEmpty(suggestedPrompt))
            {
                draft.Text = suggestedPrompt;
                draft.Select(draft.TextLength, 0);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void RefreshOutputRates()
        {
            if (rateLabel == null || rateLabel.IsDisposed) return;
            double? mainRate = mainOutput != null && mainOutput.IsGenerating ? mainOutput.TokensPerSecond : null;
            double? helperRate = helperOutput != null && helperOutput.IsProcessing && helperOutput.IsGenerating ? helperOutput.TokensPerSecond : null;
            bool mainWorking = mainOutput != null && mainOutput.Available && mainOutput.IsProcessing;
            bool helperWorking = helperOutput != null && helperOutput.IsProcessing;
            bool hasHelperResult = helperOutput != null && helperOutput.Available && !helperWorking;
            string main = mainRate.HasValue ? FormatRate(mainRate.Value) :
                lastMainOutputRate.HasValue ? FormatRate(lastMainOutputRate.Value) + " last" : "—";
            string helper = helperRate.HasValue ? FormatRate(helperRate.Value) :
                helperWorking ? "…" : hasHelperResult && helperOutput.TokensPerSecond.HasValue ? FormatRate(helperOutput.TokensPerSecond.Value) + " last" : "—";
            double? total = (!mainWorking || mainRate.HasValue) && (!helperWorking || helperRate.HasValue) &&
                (mainRate.HasValue || helperRate.HasValue) ? mainRate.GetValueOrDefault() + helperRate.GetValueOrDefault() : (double?)null;
            if (total.HasValue) lastCombinedOutputRate = total;
            string combined = total.HasValue ? FormatRate(total.Value) : lastCombinedOutputRate.HasValue ?
                FormatRate(lastCombinedOutputRate.Value) + " last" : "—";
            rateLabel.Text = "Main " + main + "  ·  Helper " + helper + "  ·  Total " + combined + " tok/s";
            int mainCount = lastMainOutputCount;
            int helpCount = helperOutput == null ? 0 : helperOutput.GeneratedTokens;
            string prompt = mainWorking && !mainOutput.IsGenerating ? "  |  Input " + mainOutput.PromptTokensProcessed +
                (mainOutput.PromptTokensPerSecond.HasValue ? " tokens · " + FormatRate(mainOutput.PromptTokensPerSecond.Value) + " tok/s" : " tokens") : "";
            string outputCounts = "Output  " + mainCount + " main + " + helpCount + " helper = " + (mainCount + helpCount) + " tokens";
            tokenCountLabel.Text = outputCounts + prompt;
            hints.SetToolTip(rateLabel, rateLabel.Text + "\r\n" + tokenCountLabel.Text);
        }

        private static string FormatRate(double value)
        {
            return value.ToString("0.0", CultureInfo.InvariantCulture);
        }
    }
}
