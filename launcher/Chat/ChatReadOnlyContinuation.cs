using System;
using System.Text.RegularExpressions;

namespace LocalAIChat
{
    internal enum PendingReadStep { None, Inspection, BeforeChange }

    internal static class ChatReadOnlyContinuation
    {
        public const string Direction = "Continue from the last confirmed result. Use one real read-only tool now to check the specific file or folder you just mentioned. Use Glob, Grep, bounded Read, or inspect_file_bytes for a binary header. Stay in approved folders and do not write or repeat work. If a tool or path is unavailable, state the blocker.";
        public const string BeforeChangeDirection = "Continue from the last confirmed result. Perform only the read-only check that comes before the change you announced. Use one real tool now within the approved folders. Report what the tool confirmed and the remaining action. Leave all changes pending. If the format, path, or tool is unavailable, state the specific blocker.";
        public const string Incomplete = "The model ended the reply without doing the read-only step it announced.";
        public const string InspectionUnverified = "The read-only step could not be verified. The task is still open.";
        public const string ChangePending = "The read-only check ran. The remaining change is still pending.";
        public const string ChangeAnnounced = "The model announced another action and ended the turn before carrying it out.";

        private const string Change = @"(?:write|rewrite|edit|change|overwrite|save|add|replace|copy|duplicate|remove|delete|move|rename|run|execute|deploy|install|send|upload)";
        private static readonly Regex FinalPromise = new Regex(
            @"(?:\A|[.!?]\s+|[\r\n])(?:(?:now|next|first),? )?(?:let me|I need to|I(?:['’]ll| will)(?: need to)?|I am going to|I['’]m going to) " +
            @"(?:(?:next|first|now) )?(?:(?:read|list|search|check|locate|find|scan|open|inspect|verify|look (?:at|for|through))\b(?= )|" +
            @"(?:start|begin) (?:(?:by|with|on) (?:reading|listing|searching|checking|locating|finding|scanning|opening|inspecting|verifying)\b(?= )|" +
            @"(?:with|on) (?:the |these |those |some )?(?:main |first |relevant |project |attached |source |local )?(?=files?\b|folders?\b|director(?:y|ies)\b|paths?\b)))" +
            @"(?<tail>(?:[^.!?\r\n]|\.(?=\S)){1,170})[.:…]?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Excluded = new Regex(
            @"\b(?:approve|approval|authorize|authorization|permission|consent|if you|unless|proceed with)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Mixed = new Regex(@"\b(?:and(?: then)?|then)\s+" + Change + @"\b\s+(?<target>\S.+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex HasChange = new Regex(@"\b" + Change + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ReadTarget = new Regex(@"\b(?:files?|folders?|director(?:y|ies)|paths?|copies|artifacts?|references?|output|config(?:uration)?|formats?|headers?|signatures?|registration|results?|contents?|logs?|filesystems?)\b|[\\/]|\.[a-z0-9]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex FinalChange = new Regex(
            @"(?:\A|[.!?]\s+|[\r\n])(?:(?:now|next|first),? (?:I (?:need to|will)|I['’]ll(?: need to)?)|I still need to|I['’]ll need to) " +
            Change + @"\b(?<tail> (?:[^.!?\r\n]|\.(?=\S)){1,170})[.:…]?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool IsUnfinished(string text) { return Classify(text) != PendingReadStep.None; }

        public static bool IsIncomplete(string message)
        {
            return message == Incomplete || message == InspectionUnverified || message == ChangePending || message == ChangeAnnounced;
        }

        public static bool AnnouncedChange(string text)
        {
            string reply = (text ?? "").Trim();
            if (reply.Length == 0 || reply.Length > 2500 || reply.Contains("```")) return false;
            Match announcement = FinalChange.Match(reply);
            return announcement.Success && !Excluded.IsMatch(announcement.Value) &&
                ReadTarget.IsMatch(announcement.Groups["tail"].Value.TrimEnd('.', ':', '…'));
        }

        public static PendingReadStep Classify(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return PendingReadStep.None;
            string reply = text.Trim();
            if (reply.Length > 2500 || reply.Contains("```")) return PendingReadStep.None;
            Match promise = FinalPromise.Match(reply);
            if (!promise.Success || Excluded.IsMatch(promise.Value)) return PendingReadStep.None;
            string tail = promise.Groups["tail"].Value;
            Match change = Mixed.Match(tail);
            if (!change.Success) return !HasChange.IsMatch(tail) ? PendingReadStep.Inspection : PendingReadStep.None;
            string inspect = tail.Substring(0, change.Index).Trim();
            string target = change.Groups["target"].Value;
            return !HasChange.IsMatch(inspect) &&
                (ReadTarget.IsMatch(inspect) || (inspect.Length == 0 && ReadTarget.IsMatch(target)))
                ? PendingReadStep.BeforeChange : PendingReadStep.None;
        }
    }
}
