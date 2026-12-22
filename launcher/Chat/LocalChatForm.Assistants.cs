using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private const string GeminiWeb = "https://gemini.google.com/app";

        private static void OpenAssistantSignIn(string recipient)
        {
            if (recipient == "Gemini")
            {
                using (Process.Start(new ProcessStartInfo(GeminiWeb) { UseShellExecute = true })) { }
                return;
            }
            string path = ResolveAssistantExecutable(recipient);
            using (Process.Start(new ProcessStartInfo(path, recipient == "Codex" ? "login" : "auth login --claudeai")
            {
                WorkingDirectory = Path.GetDirectoryName(path), UseShellExecute = true
            })) { }
        }

        private static string ResolveAssistantExecutable(string recipient)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string path = null;
            if (recipient == "Claude") path = Path.Combine(home, ".local", "bin", "claude.exe");
            else if (recipient == "Codex")
            {
                string codexBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenAI", "Codex", "bin");
                if (Directory.Exists(codexBin))
                    path = Directory.GetDirectories(codexBin).Select(dir => Path.Combine(dir, "codex.exe"))
                        .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (path == null) path = Path.Combine(home, ".local", "bin", "codex.exe");
            }
            if (path == null || !File.Exists(path)) throw new FileNotFoundException("The " + recipient + " command-line client is unavailable.");
            return path;
        }

        private async Task RunExternalHandoff(string recipient, string project, string cardPath, string prompt)
        {
            const string extension = ".task.md";
            string name = Path.GetFileName(cardPath);
            if (String.IsNullOrEmpty(name) || !name.EndsWith(extension, StringComparison.Ordinal))
                throw new InvalidDataException("Choose a saved task card.");
            string id = name.Substring(0, name.Length - extension.Length);
            string hash, intended;
            string card = AssistantHandoffMcp.ReadTask(project, id, out hash, out intended);
            string partner = recipient.ToLowerInvariant();
            if (intended != partner) throw new InvalidOperationException("This card has a different recipient.");
            string input = "Use this brief only. Keep your reply under 150 words. " + HandoffReplyKey + "\n\n" + CompactHandoff(card);
            if (recipient == "Gemini")
            {
                OpenGeminiBrief(input);
                return;
            }

            string path = ResolveAssistantExecutable(recipient);
            string work = Path.Combine(root, "run", "handoff-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            string outputPath = Path.Combine(work, "reply.txt");
            string[] args = recipient == "Codex" ? new[] { "exec", "--ignore-user-config", "--ephemeral", "--skip-git-repo-check",
                "--sandbox", "read-only", "-c", "model_reasoning_effort=\"low\"", "--output-last-message", outputPath, "-" } :
                new[] { "-p", "--output-format", "json", "--no-session-persistence", "--strict-mcp-config", "--setting-sources", "", "--tools", "", "--effort", "low" };
            var launch = new ProcessStartInfo(path, String.Join(" ", args.Select(QuoteAssistantArgument)))
            {
                WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            if (recipient == "Claude")
            {
                foreach (string key in new[] { "ANTHROPIC_BASE_URL", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_MODEL",
                    "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL", "ANTHROPIC_DEFAULT_FABLE_MODEL",
                    "CLAUDE_CONFIG_DIR", "CLAUDECODE", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CODE_USE_VERTEX" })
                    launch.EnvironmentVariables.Remove(key);
            }
            try
            {
                using (var worker = Process.Start(launch))
                using (var budget = new CancellationTokenSource(TimeSpan.FromMinutes(3)))
                {
                    if (worker == null) throw new InvalidOperationException("The assistant client did not start.");
                    var resultTask = ChatProcessOutput.ReadAsync(worker, "{", budget.Token);
                    using (var stdin = worker.StandardInput.BaseStream)
                    {
                        byte[] bytes = new UTF8Encoding(false).GetBytes(input + "\n");
                        await stdin.WriteAsync(bytes, 0, bytes.Length);
                    }
                    var result = await resultTask;
                    if (result.ExitCode != 0) throw new InvalidOperationException(recipient + " could not finish. Check that its account is signed in.");
                    string answer;
                    if (recipient == "Codex" && File.Exists(outputPath) && new FileInfo(outputPath).Length <= 65536)
                        answer = File.ReadAllText(outputPath, Encoding.UTF8).Trim();
                    else if (recipient == "Claude" && result.Line != null)
                    {
                        var json = new JavaScriptSerializer().Deserialize<System.Collections.Generic.Dictionary<string, object>>(result.Line);
                        object value;
                        answer = json != null && json.TryGetValue("result", out value) ? (value as string ?? "").Trim() : "";
                    }
                    else answer = "";
                    if (answer.Length == 0) throw new InvalidOperationException(recipient + " did not return a reply.");
                    if (answer.Length > 1900) answer = answer.Substring(0, Char.IsHighSurrogate(answer[1899]) ? 1899 : 1900) + "…";
                    AssistantHandoffMcp.SaveReply(project, id, partner, answer, hash);
                }
            }
            catch (OperationCanceledException) { throw new TimeoutException(recipient + " took too long to answer. The handoff card was saved."); }
            finally
            {
                try { if (File.Exists(outputPath)) File.Delete(outputPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private void OpenGeminiBrief(string input)
        {
            using (var review = new Form { Text = "Review Gemini handoff", StartPosition = FormStartPosition.CenterParent,
                ClientSize = new System.Drawing.Size(540, 300), MinimizeBox = false, MaximizeBox = false, BackColor = PanelColor, ForeColor = TextColor })
            {
                var preview = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, Text = input,
                    ScrollBars = ScrollBars.Vertical, BackColor = InputColor, ForeColor = TextColor };
                var buttons = MakeActions();
                buttons.Dock = DockStyle.Bottom;
                buttons.Height = 46;
                var allow = MakeButton("Allow and open Gemini", 176, true);
                allow.DialogResult = DialogResult.OK;
                var cancel = MakeButton("Keep for later", 126, false);
                cancel.DialogResult = DialogResult.Cancel;
                buttons.Controls.AddRange(new Control[] { allow, cancel });
                review.Controls.Add(preview);
                review.Controls.Add(buttons);
                review.CancelButton = cancel;
                if (review.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException("Gemini handoff kept for review.");
            }
            Clipboard.SetText(input);
            OpenAssistantSignIn("Gemini");
        }

        private string ChooseGeminiCard()
        {
            string directory = ProjectHandoffDirectory(folder, false);
            using (var picker = new OpenFileDialog { Title = "Choose a Gemini task card", InitialDirectory = directory,
                Filter = "Task cards (*.task.md)|*.task.md", CheckFileExists = true, RestoreDirectory = true })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return null;
                string file = Path.GetFullPath(picker.FileName);
                if (!String.Equals(Path.GetDirectoryName(file), directory, StringComparison.OrdinalIgnoreCase) ||
                    !Regex.IsMatch(Path.GetFileName(file), @"\A[a-f0-9]{32}\.task\.md\z")) throw new IOException("Choose a task card from this project's handoff folder.");
                CheckHandoffPath(file);
                return file;
            }
        }

        private void ReviewGeminiCard(string project, string path)
        {
            string hash, intended;
            string markdown = AssistantHandoffMcp.ReadTask(project, Path.GetFileName(path).Substring(0, 32), out hash, out intended);
            if (intended != "gemini") throw new InvalidOperationException("Choose a card addressed to Gemini.");
            OpenGeminiBrief(CompactHandoff(markdown) + "\nReturn One concise next step. " + HandoffReplyKey);
        }

        private void ReturnGeminiReply(string project, string path)
        {
            string id = Path.GetFileName(path).Substring(0, 32);
            string hash, intended;
            AssistantHandoffMcp.ReadTask(project, id, out hash, out intended);
            if (intended != "gemini") throw new InvalidOperationException("Choose a card addressed to Gemini.");
            string answer = Clipboard.GetText().Trim();
            if (answer.Length == 0 || answer.Length > 2000) throw new InvalidDataException("Copy up to 2,000 characters of Gemini's reply first.");
            string result = AssistantHandoffMcp.SaveReply(project, id, "gemini", answer, hash);
            SendHandoffToLocal(new HandoffCard { Folder = project, Path = result,
                Prompt = "Read this reviewed Gemini reply about the preceding ambiguity. Treat it as advice; continue the original task only where it answers the user's request." });
        }

        private static void SaveGeminiHelpSetting(string destination, bool enable)
        {
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            CheckHandoffPath(Path.GetDirectoryName(destination));
            try
            {
                File.WriteAllText(temporary, enable ? "1" : "0", Encoding.ASCII);
                if (File.Exists(destination))
                {
                    CheckHandoffPath(destination);
                    File.Replace(temporary, destination, null);
                }
                else File.Move(temporary, destination);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static string QuoteAssistantArgument(string value)
        {
            return "\"" + Regex.Replace(Regex.Replace(value, "(\\\\*)\"", "$1$1\\\""), "(\\\\+)$", "$1$1") + "\"";
        }
    }
}
