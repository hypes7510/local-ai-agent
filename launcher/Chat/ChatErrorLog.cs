using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal static class ChatErrorLog
    {
        private const long MaximumFileBytes = 1024 * 1024;
        private const int BackupCount = 3;
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Regex Compact = Pattern(@"\b(?:auto[ -]?compact(?:ing|ion)?|automatic(?:ally)? compact(?:ing|ion)?|compaction)\b");
        private static readonly Regex Pressure = Pattern(
            @"\bcontext[_ -]length[_ -]exceeded\b|\b(?:prompt|input)(?: is)? too long\b|" +
            @"\bcontext(?: window| length| size)?(?: is| was)? (?:full|exceeded|exhausted|too (?:large|long)|over (?:the )?limit)\b|" +
            @"\b(?:exceeds?|exceeded|exceeding)[^\r\n.!?]{0,80}\b(?:available context|context (?:window|length|size)|(?:input|prompt) token limit)\b|" +
            @"\b(?:context[_ -]limit|(?:prompt|input)[_ -]token[_ -]limit)(?:[_ -]exceeded| reached| exceeded)\b|" +
            @"\b(?:not enough|insufficient|no remaining) context(?: (?:space|tokens))?\b");
        private static readonly Regex Repeated = Pattern(@"\b(?:keeps?|repeated(?:ly)?|repeating|continual(?:ly)?|loop(?:ing)?|thrash(?:ing)?|again|over and over)\b|\b[2-9][0-9]* times\b");
        private static readonly Regex CompactFailure = Pattern(@"\b(?:failed|failing|failure|could not|cannot|unable|timed out|timeout|error)\b");
        private static readonly Dictionary<string, string> Operations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Chat turn", "Chat turn" }, { "Resume", "Resume" }, { "Pause", "Pause" },
            { "Model load", "Model load" }, { "App update", "App update" }, { "Agent startup", "Agent startup" },
            { "Import", "Import" }, { "Reported issue", "Reported issue" }, { "Steer", "Steer" },
            { "Fallback", "Fallback" }, { "Auto compact", "Auto compact" }, { "Permission settings", "Permission settings" }
        };

        public static bool IsContextPressure(string error)
        {
            try
            {
                string text = Bounded(error);
                return Pressure.IsMatch(text) || (Compact.IsMatch(text) && (Repeated.IsMatch(text) || CompactFailure.IsMatch(text)));
            }
            catch (Exception) { return false; }
        }

        public static void Record(string root, string operation, string error)
        {
            if (String.IsNullOrWhiteSpace(error)) return;
            try
            {
                string install = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
                if (!Directory.Exists(install) || Path.GetPathRoot(install).TrimEnd(Path.DirectorySeparatorChar).Equals(install, StringComparison.OrdinalIgnoreCase)) return;
                string text = Bounded(error);
                bool pressure = IsContextPressure(text);
                string category, summary;
                Classify(text, pressure, out category, out summary);
                string safeOperation;
                if (operation == null || operation.Length > 64 || !Operations.TryGetValue(operation.Trim(), out safeOperation)) safeOperation = "Other";
                var entry = new Dictionary<string, object>
                {
                    { "schema", 1 }, { "timestampUtc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) },
                    { "operation", safeOperation }, { "category", category }, { "summary", summary }, { "contextPressure", pressure }
                };
                AddModelMetadata(install, entry);
                byte[] line = Utf8.GetBytes(new JavaScriptSerializer().Serialize(entry) + "\n");
                using (var mutex = new Mutex(false, @"Local\LocalAI.ChatErrors." + Hash(install.ToUpperInvariant())))
                {
                    bool held = false;
                    try
                    {
                        try { held = mutex.WaitOne(75); }
                        catch (AbandonedMutexException) { held = true; }
                        if (!held) return;
                        string directory = Path.Combine(install, "logs");
                        if (Directory.Exists(directory) && Reparse(directory)) return;
                        Directory.CreateDirectory(directory);
                        if (Reparse(directory)) return;
                        string path = Path.Combine(directory, "chat-errors.jsonl");
                        for (int index = 0; index <= BackupCount; index++)
                        {
                            string file = index == 0 ? path : path + "." + index.ToString(CultureInfo.InvariantCulture);
                            if (File.Exists(file) && (Reparse(file) || (File.GetAttributes(file) & FileAttributes.Directory) != 0)) return;
                        }
                        if (File.Exists(path) && new FileInfo(path).Length + line.Length > MaximumFileBytes)
                        {
                            string oldest = path + "." + BackupCount.ToString(CultureInfo.InvariantCulture);
                            if (File.Exists(oldest)) File.Delete(oldest);
                            for (int index = BackupCount - 1; index >= 1; index--)
                            {
                                string previous = path + "." + index.ToString(CultureInfo.InvariantCulture);
                                if (File.Exists(previous)) File.Move(previous, path + "." + (index + 1).ToString(CultureInfo.InvariantCulture));
                            }
                            File.Move(path, path + ".1");
                        }
                        using (var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                            output.Write(line, 0, line.Length);
                    }
                    finally { if (held) mutex.ReleaseMutex(); }
                }
            }
            // Error reporting must not break a chat or recursively report its own failure.
            catch (Exception) { }
        }

        private static void AddModelMetadata(string root, IDictionary<string, object> entry)
        {
            try
            {
                using (var input = new FileStream(Path.Combine(root, "config.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(input, Utf8))
                {
                    if (input.Length > 1024 * 1024) return;
                    var config = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 }.DeserializeObject(reader.ReadToEnd()) as IDictionary<string, object>;
                    if (config == null) return;
                    object value;
                    string id = config.TryGetValue("profileId", out value) ? value as string : null;
                    if (id != null && Regex.IsMatch(id, @"\A[0-9a-fA-F]{20,64}\z")) entry["profileId"] = id.ToLowerInvariant();
                    string name = config.TryGetValue("modelName", out value) ? value as string : null;
                    string path = config.TryGetValue("modelPath", out value) ? value as string : null;
                    if (name != null || path != null) entry["model"] = "model-" + Hash((name ?? "") + "\n" + (path ?? ""));
                    if (config.TryGetValue("contextLength", out value) && (value is int || value is long))
                    {
                        long context = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                        if (context >= 1 && context <= 20000000) entry["contextTokens"] = context;
                    }
                }
            }
            catch (Exception) { }
        }

        private static void Classify(string text, bool pressure, out string category, out string summary)
        {
            if (Compact.IsMatch(text)) { category = "auto_compact"; summary = "Automatic context compaction reported an issue."; }
            else if (pressure) { category = "context_limit"; summary = "The prompt or saved context exceeded the model's context limit."; }
            else if (text == ChatReadOnlyContinuation.ChangePending)
            { category = "tool_step_pending"; summary = "A read-only check completed, and a separate action remains pending."; }
            else if (text == ChatReadOnlyContinuation.ChangeAnnounced)
            { category = "tool_step_pending"; summary = "The model announced an action and ended the reply before carrying it out."; }
            else if (ChatReadOnlyContinuation.IsIncomplete(text))
            { category = "tool_step_incomplete"; summary = "The model stopped before making its announced read-only tool call."; }
            else if (Pattern(@"\b(?:permission|approval|access denied|unauthorized|forbidden|policy|not authorized)\b").IsMatch(text))
            { category = "permission"; summary = "A permission, authorization, or policy check prevented the operation."; }
            else if (Pattern(@"\b(?:out of memory|insufficient memory|cuda|cublas|ggml_cuda)\b").IsMatch(text))
            { category = "model_memory"; summary = "The model runtime reported a memory or GPU error."; }
            else if (Pattern(@"\b(?:timeout|timed out|deadline exceeded)\b").IsMatch(text))
            { category = "timeout"; summary = "The operation timed out."; }
            else if (Pattern(@"\b(?:stopped|paused|cancelled|canceled|interrupted)\b").IsMatch(text))
            { category = "interrupted"; summary = "The operation was stopped or interrupted."; }
            else if (Pattern(@"\b(?:connection|connect|http|api error|api_error|server error|server exited|backend|service unavailable)\b").IsMatch(text))
            { category = "backend"; summary = "The local agent or model backend reported a request or connection error."; }
            else { category = "other"; summary = "The operation reported an issue. Raw details were omitted for privacy."; }
        }

        private static string Bounded(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            return value.Length <= 16384 ? value : value.Substring(0, 8192) + "\n" + value.Substring(value.Length - 8192);
        }
        private static bool Reparse(string path) { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        private static Regex Pattern(string pattern) { return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(40)); }
        private static string Hash(string value)
        {
            using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(Utf8.GetBytes(value))).Replace("-", "").Substring(0, 20).ToLowerInvariant();
        }
    }
}
