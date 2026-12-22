using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAIChat
{
    internal static class ChatReadOnlySearch
    {
        private const string Management = "Microsoft.PowerShell.Management\\";
        private const string Utility = "Microsoft.PowerShell.Utility\\";
        private const string FileSystem = "Microsoft.PowerShell.Core\\FileSystem::";
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex SearchFilter = new Regex(@"\A[A-Za-z0-9_ .*?\-]{1,120}\z", RegexOptions.CultureInvariant);
        private static readonly Regex DeviceName = new Regex(@"\A(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$)(?:\..*)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly string[] ResultProperties = { "FullName", "Name", "Length", "LastWriteTime" };

        private sealed class Rule
        {
            public readonly string Name, QualifiedName;
            public readonly string[] Switches;

            public Rule(string module, string name, params string[] switches)
            {
                Name = name;
                QualifiedName = module + name;
                Switches = switches;
            }
        }

        private struct Token
        {
            public string Text;
            public bool Quoted;
        }

        private static readonly Rule ChildItems = new Rule(Management, "Get-ChildItem", "-File", "-Directory", "-Name", "-Force", "-Recurse");
        private static readonly Rule FileItem = new Rule(Management, "Get-Item", "-Force");
        private static readonly Rule PathTest = new Rule(Management, "Test-Path");
        private static readonly Rule TextSearch = new Rule(Utility, "Select-String", "-SimpleMatch", "-CaseSensitive", "-List", "-Quiet");
        private static readonly Rule[] Rules = { ChildItems, FileItem, PathTest, TextSearch };

        public static bool CanAllow(IDictionary<string, object> input, Func<string, string> normalizeAllowedPath)
        {
            string canonicalCommand;
            return TryGetAllowedCommand(input, normalizeAllowedPath, out canonicalCommand);
        }

        public static bool TryGetAllowedCommand(IDictionary<string, object> input, Func<string, string> normalizeAllowedPath, out string canonicalCommand)
        {
            canonicalCommand = null;
            object command;
            if (input == null || normalizeAllowedPath == null || !input.TryGetValue("command", out command) || !(command is string) ||
                !ValidToolParameters(input)) return false;
            List<Token> tokens = Tokenize((string)command);
            if (tokens == null || tokens.Count < 3 || tokens[0].Quoted) return false;
            Rule rule = Rules.FirstOrDefault(item => Names.Equals(item.Name, tokens[0].Text) || Names.Equals(item.QualifiedName, tokens[0].Text));
            if (rule == null) return false;
            int pipeline = tokens.FindIndex(item => !item.Quoted && item.Text == "|");
            int firstResults = 0;
            string property = null;
            if (pipeline >= 0 && (rule != ChildItems || !ReadResultLimit(tokens, pipeline, out firstResults, out property))) return false;
            int commandEnd = pipeline >= 0 ? pipeline : tokens.Count;

            var flags = new HashSet<string>(Names);
            var arguments = new StringBuilder();
            string requestedPath = null;
            for (int index = 1; index < commandEnd; index++)
            {
                Token flag = tokens[index];
                if (rule == ChildItems && index == 1 && (flag.Quoted || !flag.Text.StartsWith("-", StringComparison.Ordinal)))
                {
                    if (!PathSyntax(flag.Text, false)) return false;
                    requestedPath = flag.Text;
                    continue;
                }
                if (flag.Quoted || !flags.Add(flag.Text)) return false;
                string name = flag.Text;
                if (rule.Switches.Contains(name, Names))
                {
                    arguments.Append(' ').Append(name);
                    continue;
                }
                if (++index >= commandEnd) return false;
                Token literal = tokens[index];
                if (!literal.Quoted && literal.Text.StartsWith("-", StringComparison.Ordinal)) return false;
                if (Names.Equals(name, "-LiteralPath") || (rule == ChildItems && Names.Equals(name, "-Path")))
                {
                    if (requestedPath != null || !PathSyntax(literal.Text, false)) return false;
                    requestedPath = literal.Text;
                    continue;
                }
                if (!ValidArgument(rule, name, literal.Text)) return false;
                arguments.Append(' ').Append(name).Append(' ').Append(Literal(literal.Text));
            }
            bool recursive = flags.Contains("-Recurse") || flags.Contains("-Depth");
            if (requestedPath == null || (rule == ChildItems && flags.Contains("-File") && flags.Contains("-Directory")) ||
                (recursive && (firstResults == 0 || (!flags.Contains("-Filter") && !flags.Contains("-Depth")))) ||
                (rule == TextSearch && (!flags.Contains("-Pattern") || !flags.Contains("-SimpleMatch") ||
                    (flags.Contains("-List") && flags.Contains("-Quiet"))))) return false;

            string fullPath;
            try { fullPath = normalizeAllowedPath(requestedPath); }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (System.Security.SecurityException) { return false; }
            if (!PathSyntax(fullPath, true)) return false;
            canonicalCommand = rule.QualifiedName + " -LiteralPath " + Literal(FileSystem + fullPath.Replace('/', '\\')) + arguments;
            if (recursive) canonicalCommand += " -Attributes '!ReparsePoint'";
            if (firstResults > 0)
                canonicalCommand += " | " + Utility + "Select-Object -First " + firstResults.ToString(CultureInfo.InvariantCulture);
            if (property != null) canonicalCommand += " -Property " + Literal(property);
            return true;
        }

        private static bool ReadResultLimit(List<Token> tokens, int pipeline, out int limit, out string property)
        {
            limit = 0;
            property = null;
            int length = tokens.Count - pipeline;
            if (length < 4 || length > 6) return false;
            Token command = tokens[pipeline + 1];
            Token flag = tokens[pipeline + 2];
            Token value = tokens[pipeline + 3];
            bool validLimit = !command.Quoted && !flag.Quoted && !value.Quoted &&
                (Names.Equals(command.Text, "Select-Object") || Names.Equals(command.Text, Utility + "Select-Object")) &&
                Names.Equals(flag.Text, "-First") && Int32.TryParse(value.Text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) &&
                limit > 0 && limit <= 100;
            if (!validLimit || length == 4) return validLimit;
            if (length == 6 && (tokens[pipeline + 4].Quoted || !Names.Equals(tokens[pipeline + 4].Text, "-Property"))) return false;
            property = ResultProperties.FirstOrDefault(item => Names.Equals(item, tokens[tokens.Count - 1].Text));
            return property != null;
        }

        private static bool ValidToolParameters(IDictionary<string, object> input)
        {
            foreach (var pair in input)
            {
                if (pair.Key == "command") continue;
                if (pair.Key == "description" && pair.Value is string && ((string)pair.Value).Length <= 1024) continue;
                if (pair.Key == "timeout" && (pair.Value is int || pair.Value is long))
                {
                    long timeout = Convert.ToInt64(pair.Value, CultureInfo.InvariantCulture);
                    if (timeout > 0 && timeout <= 120000) continue;
                }
                return false;
            }
            return true;
        }

        private static bool ValidArgument(Rule rule, string flag, string value)
        {
            if (Names.Equals(flag, "-ErrorAction"))
                return Names.Equals(value, "Stop") || Names.Equals(value, "SilentlyContinue") || Names.Equals(value, "Continue") || Names.Equals(value, "Ignore");
            if (rule == ChildItems && Names.Equals(flag, "-Filter")) return SearchFilter.IsMatch(value);
            if (rule == ChildItems && Names.Equals(flag, "-Depth"))
            {
                int depth;
                return Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out depth) && depth >= 0 && depth <= 5;
            }
            if (rule == PathTest && Names.Equals(flag, "-PathType"))
                return Names.Equals(value, "Any") || Names.Equals(value, "Container") || Names.Equals(value, "Leaf");
            return rule == TextSearch && Names.Equals(flag, "-Pattern") && value.Length > 0 && value.Length <= 512;
        }

        private static bool PathSyntax(string path, bool requireAbsolute)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length > 240 || path.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|', '\0' }) >= 0 ||
                path.Any(character => Char.IsControl(character) || IsSmartQuote(character))) return false;
            bool absolute = path.Length >= 3 && AsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2]);
            if (requireAbsolute && !absolute) return false;
            if (path.IndexOf(':', absolute ? 2 : 0) >= 0 || (!absolute && IsSeparator(path[0]))) return false;
            string remainder = (absolute ? path.Substring(3) : path).Replace('/', '\\').TrimEnd('\\');
            if (!absolute && remainder == ".") return true;
            if (!absolute && remainder.StartsWith(".\\", StringComparison.Ordinal)) remainder = remainder.Substring(2);
            return (absolute && remainder.Length == 0) || remainder.Split('\\').All(part => part.Length > 0 &&
                part != "." && part != ".." && !part.EndsWith(" ", StringComparison.Ordinal) &&
                !part.EndsWith(".", StringComparison.Ordinal) && !DeviceName.IsMatch(part));
        }

        private static List<Token> Tokenize(string command)
        {
            if (command.Length == 0 || command.Length > 4096) return null;
            var tokens = new List<Token>();
            int offset = 0;
            while (offset < command.Length)
            {
                while (offset < command.Length && IsSpace(command[offset])) offset++;
                if (offset >= command.Length) break;
                char first = command[offset];
                if (first == '\'' || first == '"')
                {
                    string text;
                    if (!ReadQuoted(command, ref offset, first, out text)) return null;
                    tokens.Add(new Token { Text = text, Quoted = true });
                }
                else if (first == '|')
                {
                    tokens.Add(new Token { Text = "|" });
                    offset++;
                }
                else
                {
                    int start = offset;
                    while (offset < command.Length && IsBareCharacter(command[offset])) offset++;
                    if (offset == start) return null;
                    tokens.Add(new Token { Text = command.Substring(start, offset - start) });
                }
                if (offset < command.Length && !IsSpace(command[offset])) return null;
            }
            return tokens;
        }

        private static bool ReadQuoted(string command, ref int offset, char quote, out string text)
        {
            text = null;
            var value = new StringBuilder();
            while (++offset < command.Length)
            {
                char character = command[offset];
                if (Char.IsControl(character) || IsSmartQuote(character) ||
                    (quote == '"' && (character == '$' || character == '`'))) return false;
                if (character == quote)
                {
                    if (quote == '\'' && offset + 1 < command.Length && command[offset + 1] == quote)
                        offset++;
                    else
                    {
                        offset++;
                        text = value.ToString();
                        return true;
                    }
                }
                value.Append(character);
            }
            return false;
        }

        private static string Literal(string text) { return "'" + text.Replace("'", "''") + "'"; }
        private static bool IsSmartQuote(char character) { return character >= '\u2018' && character <= '\u201f'; }
        private static bool IsSpace(char character) { return character == ' ' || character == '\t'; }
        private static bool IsSeparator(char character) { return character == '\\' || character == '/'; }
        private static bool AsciiLetter(char character) { return (character >= 'A' && character <= 'Z') || (character >= 'a' && character <= 'z'); }
        private static bool IsBareCharacter(char character)
        {
            return AsciiLetter(character) || (character >= '0' && character <= '9') ||
                character == '-' || character == '_' || character == ':' || character == '.' || IsSeparator(character) || character == '*' || character == '?';
        }
    }
}
