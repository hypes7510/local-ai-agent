using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAIChat
{
    internal sealed class LocalRequestStep
    {
        public string Prompt;
        public string Label;
    }

    internal static class LocalRequestSplitter
    {
        private const int LargeRequest = 1800;
        private const int MaximumSteps = 32;
        private const string BoundedPrefix = "Work in small sections. Make a plan of at most 3 short bullets, then complete and verify one bounded section at a time. Keep progress notes short; avoid repeating earlier text or completed actions.\n\n";
        private static readonly Regex Numbered = new Regex(@"\A([1-9][0-9]{0,2})[.)][ \t]+(.+?)\s*\z", RegexOptions.CultureInvariant);
        private static readonly Regex Markdown = new Regex(@"\A(#{1,6})[ \t]+(.+?)(?:[ \t]+#+)?[ \t]*\z", RegexOptions.CultureInvariant);
        private static readonly Regex NamedPart = new Regex(@"\A(?:part|task|section|phase|step)[ \t]+([1-9][0-9]{0,2})[ \t]*[:.)—-][ \t]*(.+?)\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex GuardHeading = new Regex(@"\A(?:shared instructions|global instructions|constraints|requirements|rules|important|safety|guardrails|acceptance criteria|output format|formatting|notes)[ \t]*:?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex UnheadedGuard = new Regex(@"\A(?:never\b|do not\b|don't\b|always\b|important:|constraint:|requirement:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LogLabel = new Regex(@"\A(?:\[?(?:trace|debug|info|warn(?:ing)?|error|fatal)\]?\b|[0-9]{4}-[0-9]{2}-[0-9]{2}[T ])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ActionLabel = new Regex(@"\A(?:create|build|implement|fix|repair|update|change|add|remove|delete|analy[sz]e|inspect|review|read|write|edit|test|run|check|verify|compare|research|find|explain|summari[sz]e|report|document|generate|design|install|configure|set up|refactor|audit|calculate|convert|export|import|optimi[sz]e|migrate|plan)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private sealed class Heading
        {
            public int Start, Level, Number;
            public string Label, Kind;
            public bool Guard;
        }

        // An empty result means the caller should keep a single request. This
        // never invents tasks or adds another model round trip for planning.
        public static List<LocalRequestStep> Split(string prompt)
        {
            var result = new List<LocalRequestStep>();
            if (String.IsNullOrWhiteSpace(prompt) || prompt.Length > 1024 * 1024) return result;
            var headings = new List<Heading>();
            var guardLines = new List<int>();
            char fence = '\0';
            int fenceLength = 0;
            foreach (Match line in Regex.Matches(prompt, @"[^\r\n]*(?:\r\n|\r|\n|\z)"))
            {
                if (line.Length == 0) continue;
                string text = line.Value.TrimEnd('\r', '\n');
                string trimmed = text.TrimStart(' ');
                int indent = text.Length - trimmed.Length;
                if (indent <= 3 && trimmed.Length >= 3 && (trimmed[0] == '`' || trimmed[0] == '~'))
                {
                    int length = 0;
                    while (length < trimmed.Length && trimmed[length] == trimmed[0]) length++;
                    if (length >= 3)
                    {
                        if (fence == '\0') { fence = trimmed[0]; fenceLength = length; }
                        else if (fence == trimmed[0] && length >= fenceLength && trimmed.Substring(length).Trim().Length == 0) fence = '\0';
                        continue;
                    }
                }
                if (fence != '\0' || text.Length == 0 || Char.IsWhiteSpace(text[0])) continue;
                Match match = Numbered.Match(text);
                if (match.Success)
                {
                    headings.Add(new Heading { Start = line.Index, Kind = "number", Number = Int32.Parse(match.Groups[1].Value), Label = match.Groups[2].Value, Guard = GuardHeading.IsMatch(match.Groups[2].Value) });
                    continue;
                }
                match = Markdown.Match(text);
                if (match.Success)
                {
                    headings.Add(new Heading { Start = line.Index, Kind = "markdown", Level = match.Groups[1].Length, Label = match.Groups[2].Value, Guard = GuardHeading.IsMatch(match.Groups[2].Value) });
                    continue;
                }
                match = NamedPart.Match(text);
                if (match.Success)
                {
                    headings.Add(new Heading { Start = line.Index, Kind = "part", Number = Int32.Parse(match.Groups[1].Value), Label = match.Groups[2].Value, Guard = GuardHeading.IsMatch(match.Groups[2].Value) });
                    continue;
                }
                if (GuardHeading.IsMatch(text)) headings.Add(new Heading { Start = line.Index, Kind = "guard", Label = text, Guard = true });
                else if (UnheadedGuard.IsMatch(text)) guardLines.Add(line.Index);
            }
            // Unclosed fences and code/log dumps should stay one intact request.
            if (fence != '\0' || headings.Count > 128) return result;
            List<Heading> tasks = PickTasks(headings);
            if (tasks.Count < 2 || tasks.Count > MaximumSteps || tasks.Any(item => LogLabel.IsMatch(item.Label))) return result;
            bool clearlyNumbered = tasks.All(item => item.Kind == "number" || item.Kind == "part");
            if (tasks.All(item => item.Kind == "number") && tasks.Any(item => !ActionLabel.IsMatch(item.Label))) return result;
            if (prompt.Length < LargeRequest && (!clearlyNumbered || tasks.Count < 4)) return result;
            int first = tasks[0].Start;
            if (first > prompt.Length / 2) return result;
            // A free-standing instruction after the first item could apply to
            // the entire task. Keep it intact instead of guessing its scope.
            var sharedGuards = headings.Where(item => item.Guard && item.Start >= first &&
                (item.Kind == "guard" || item.Kind == "markdown" && (tasks[0].Kind != "markdown" || item.Level <= tasks[0].Level) ||
                item.Kind == tasks[0].Kind && item.Kind != "markdown")).ToList();
            if (guardLines.Any(position => position > first && !sharedGuards.Any(item => item.Start < position &&
                !headings.Any(next => next.Start > item.Start && next.Start < position && !next.Guard)))) return result;
            var selected = tasks.Concat(sharedGuards).OrderBy(item => item.Start).ToList();
            string introduction = prompt.Substring(0, first);
            int sharedCharacters = introduction.Length;
            for (int position = 0; position < selected.Count; position++)
                if (selected[position].Guard) sharedCharacters += (position + 1 < selected.Count ? selected[position + 1].Start : prompt.Length) - selected[position].Start;
            if ((long)sharedCharacters * (tasks.Count - 1) > prompt.Length + 2048L) return result;
            for (int index = 0; index < tasks.Count; index++)
            {
                var builder = new StringBuilder();
                builder.Append("Work item ").Append(index + 1).Append(" of ").Append(tasks.Count).Append(". ");
                builder.Append(index == tasks.Count - 1 ?
                    "Complete this item, then briefly summarize the combined result. Do not repeat completed actions.\n\n" :
                    "Complete and verify only this item. Do not start later items; briefly report the result and stop. Do not repeat completed actions.\n\n");
                builder.Append(introduction);
                for (int position = 0; position < selected.Count; position++)
                {
                    Heading item = selected[position];
                    int end = position + 1 < selected.Count ? selected[position + 1].Start : prompt.Length;
                    if (item == tasks[index] || item.Guard) builder.Append(prompt, item.Start, end - item.Start);
                }
                result.Add(new LocalRequestStep { Prompt = builder.ToString(), Label = ShortLabel(tasks[index].Label) });
            }
            return result;
        }

        public static string ForBoundedWork(string prompt)
        {
            if (String.IsNullOrWhiteSpace(prompt) || prompt.Length < LargeRequest || prompt.StartsWith(BoundedPrefix, StringComparison.Ordinal)) return prompt;
            return BoundedPrefix + prompt;
        }

        private static List<Heading> PickTasks(List<Heading> headings)
        {
            foreach (string kind in new[] { "number", "part" })
            {
                List<Heading> numbered = headings.Where(item => item.Kind == kind && !item.Guard).ToList();
                if (numbered.Count >= 2 && numbered[0].Number == 1 && numbered.Select((item, index) => item.Number == index + 1).All(value => value)) return numbered;
            }
            foreach (int level in headings.Where(item => item.Kind == "markdown" && !item.Guard).Select(item => item.Level).Distinct().OrderBy(value => value))
            {
                List<Heading> atLevel = headings.Where(item => item.Kind == "markdown" && item.Level == level && !item.Guard).ToList();
                if (atLevel.Count >= 2) return atLevel;
            }
            return new List<Heading>();
        }
        private static string ShortLabel(string value)
        {
            string label = value.Trim();
            if (label.Length <= 68) return label;
            int length = 65;
            if (Char.IsHighSurrogate(label[length - 1])) length--;
            return label.Substring(0, length) + "…";
        }
    }
}
