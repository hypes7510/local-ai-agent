using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal enum ChatFallbackReason
    {
        None,
        BackendError,
        NoReply,
        ExplicitUnableToHelp,
        CannotComplete
    }

    internal sealed class ChatFallbackSettings
    {
        public int Version = 1;
        public bool Enabled = false;
        public string TargetProfileId = "";
        public bool OnBackendError = true;
        public bool OnNoReply = true;
        public bool OnExplicitUnableToHelp = false;
        public bool OnCannotComplete = false;

        [ScriptIgnore]
        public string LoadError;

        private static readonly Regex ValidProfileId = new Regex(@"\A[A-Za-z0-9_-]{1,80}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ExcludedOutcome = new Regex(
            @"\b(?:permission|approval)\b|\b(?:unauthorized|not authorized|not allowed|forbidden)\b|" +
            @"\baccess(?: to[^\r\n.!?]{0,160})? (?:is |was )?denied\b|" +
            @"\bblocked by (?:policy|security|safety)\b|\b(?:security|safety|content) (?:policy|policies|rules|guidelines|restrictions)\b|" +
            @"\b(?:for safety reasons|policy violation|age verification)\b|" +
            @"\b(?:harmful|illegal|illicit|sexually explicit) (?:content|activities|activity|instructions|requests?|material|actions?)\b|" +
            @"\b(?:stopped|paused|cancelled|canceled|interrupted|window closed|connection closed by the user)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex HelpRefusal = new Regex(
            @"\A(?:(?:sorry|unfortunately)[,.]?\s+|i(?: am|'m|’m) sorry[,.]?\s+)?(?:but\s+)?(?:" +
            @"i (?:cannot|can't|can’t|am unable to|am not able to)|" +
            @"i(?:'m|’m) (?:unable to|not able to))\s+" +
            @"(?:help(?: you)?(?: with)?|assist(?: you)?(?: with)?|fulfil(?:l)?|respond to)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex CannotDoTask = new Regex(
            @"\A(?:(?:sorry|unfortunately)[,.]?\s+|i(?: am|'m|’m) sorry[,.]?\s+)?(?:but\s+)?(?:" +
            @"(?:i (?:cannot|can't|can’t|am unable to|am not able to)|i(?:'m|’m) (?:unable to|not able to))\s+" +
            @"(?:complete|perform|execute|accomplish|carry out|do|run|read|open|edit|access|process|support)\b|" +
            @"(?:this|the) (?:request|task|operation|format|feature) (?:is not supported|is unsupported|cannot be completed)\b|" +
            @"(?:unsupported (?:request|task|operation|format|feature))\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex SubstantiveAnswer = new Regex(
            @"```|(?m)^\s*(?:[-*+]\s+|\d+[.)]\s+)|\b(?:here(?:'s|’s| is| are)|" +
            @"you (?:can|could|should)|i (?:can|will) (?:help|assist|provide|show|explain|offer)|for example)\b|" +
            @"\b(?:steps?|solution|example)\s*:",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static ChatFallbackSettings Load(string root)
        {
            string path = SettingsPath(root);
            if (!File.Exists(path)) return new ChatFallbackSettings();
            try
            {
                ChatFallbackSettings settings;
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(input, Encoding.UTF8))
                {
                    if (input.Length > 64 * 1024) throw new InvalidDataException("Saved fallback settings are too large.");
                    settings = Serializer().Deserialize<ChatFallbackSettings>(reader.ReadToEnd());
                }
                if (settings == null || settings.Version != 1)
                    return Disabled("Saved fallback settings use an unsupported version.");
                settings.TargetProfileId = (settings.TargetProfileId ?? "").Trim();
                if (settings.TargetProfileId.Length > 0 && !ValidProfileId.IsMatch(settings.TargetProfileId))
                    return Disabled("The saved fallback model ID is invalid.");
                if (settings.Enabled && settings.TargetProfileId.Length == 0)
                    return Disabled("Choose a fallback model before enabling automatic fallback.");
                return settings;
            }
            catch (IOException) { return Disabled("Saved fallback settings could not be read."); }
            catch (UnauthorizedAccessException) { return Disabled("Saved fallback settings could not be read."); }
            catch (ArgumentException) { return Disabled("Saved fallback settings could not be read."); }
            catch (InvalidOperationException) { return Disabled("Saved fallback settings could not be read."); }
        }

        public void Save(string root)
        {
            string id = (TargetProfileId ?? "").Trim();
            if (id.Length > 0 && !ValidProfileId.IsMatch(id))
                throw new InvalidOperationException("Choose a model from the local model list.");
            if (Enabled && id.Length == 0)
                throw new InvalidOperationException("Choose a fallback model before enabling automatic fallback.");
            TargetProfileId = id;
            Version = 1;
            string path = SettingsPath(root);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] contents = new UTF8Encoding(false).GetBytes(Serializer().Serialize(this));
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(contents, 0, contents.Length);
                    output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else
                {
                    try { File.Move(temporary, path); }
                    catch (IOException)
                    {
                        // Another chat window may have created the settings
                        // between the existence check and the atomic move.
                        if (!File.Exists(path) || !File.Exists(temporary)) throw;
                        File.Replace(temporary, path, null);
                    }
                }
                LoadError = null;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        public bool ShouldFallback(ChatFallbackReason reason)
        {
            if (!Enabled || String.IsNullOrWhiteSpace(TargetProfileId) || !ValidProfileId.IsMatch(TargetProfileId)) return false;
            switch (reason)
            {
                case ChatFallbackReason.BackendError: return OnBackendError;
                case ChatFallbackReason.NoReply: return OnNoReply;
                case ChatFallbackReason.ExplicitUnableToHelp: return OnExplicitUnableToHelp;
                case ChatFallbackReason.CannotComplete: return OnCannotComplete;
                default: return false;
            }
        }

        public static ChatFallbackReason Classify(string reply, string error, bool stopped, bool permissionBlocked, bool hadToolActions)
        {
            if (stopped || permissionBlocked || hadToolActions) return ChatFallbackReason.None;
            string message = (reply ?? "").Trim();
            string failure = (error ?? "").Trim();
            if (ChatReadOnlyContinuation.IsIncomplete(failure)) return ChatFallbackReason.None;
            if (ExcludedOutcome.IsMatch(failure) || ExcludedOutcome.IsMatch(message)) return ChatFallbackReason.None;
            if (failure.Length > 0) return ChatFallbackReason.BackendError;
            if (message.Length == 0) return ChatFallbackReason.NoReply;

            // Refusal routing is limited to a short, direct inability statement.
            // A caveat inside a useful answer is not treated as a failed answer.
            if (message.Length > 360 || Regex.Matches(message, @"\b[\p{L}\p{N}]+\b").Count > 70 ||
                Regex.Matches(message, @"[.!?](?=\s|$)").Count > 3 || SubstantiveAnswer.IsMatch(message))
                return ChatFallbackReason.None;
            if (HelpRefusal.IsMatch(message)) return ChatFallbackReason.ExplicitUnableToHelp;
            if (CannotDoTask.IsMatch(message)) return ChatFallbackReason.CannotComplete;
            return ChatFallbackReason.None;
        }

        public bool ShouldFallback(string reply, string error, bool stopped, bool permissionBlocked, bool hadToolActions,
            out ChatFallbackReason reason)
        {
            reason = Classify(reply, error, stopped, permissionBlocked, hadToolActions);
            return ShouldFallback(reason);
        }

        private static string SettingsPath(string root)
        {
            return Path.Combine(Path.GetFullPath(root), "chat-fallback.json");
        }

        private static ChatFallbackSettings Disabled(string reason)
        {
            return new ChatFallbackSettings { LoadError = reason };
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 64 * 1024 };
        }
    }
}
