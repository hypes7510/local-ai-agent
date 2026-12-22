using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LocalAIChat
{
    internal static class LocalNameSearch
    {
        internal const string Tool = "search_pc_names";
        internal const string Disabled = "Searching this PC is off. Turn on Search this PC by name in Permissions.";
        internal const int MaximumDepth = 3, MaximumResults = 30;
        private static readonly Regex PathStart = new Regex(@"\A[A-Za-z]:\\", RegexOptions.CultureInvariant);
        private static readonly Regex DeviceName = new Regex(@"\A(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$)(?:\..*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private sealed class MatchEntry
        {
            public string path;
            public bool folder;
        }

        internal static object Run(ChatFolderPermissionStore permission, string requested, string pattern, int depth, int limit)
        {
            string grant = permission.ReadNameSearchGrant();
            if (grant == null) throw new InvalidDataException(Disabled);
            if (String.IsNullOrWhiteSpace(pattern) || pattern.Length > 100 ||
                pattern.Any(c => Char.IsControl(c) || "\\/:<>|\"".Contains(c)))
                throw new InvalidDataException("Enter a file or folder name pattern, optionally using * or ?.");
            if (depth < 0 || depth > MaximumDepth || limit < 1 || limit > MaximumResults)
                throw new InvalidDataException("The search depth or result limit is out of range.");
            string start = ValidateDirectory(requested);
            var matches = new List<MatchEntry>();
            var expression = new Regex(@"\A" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + @"\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(40));
            var pending = new Queue<Tuple<string, int>>();
            pending.Enqueue(Tuple.Create(start, 0));
            var clock = Stopwatch.StartNew();
            int inspected = 0, totalCharacters = 0;
            bool truncated = false;
            while (pending.Count > 0 && !truncated)
            {
                if (clock.ElapsedMilliseconds >= 2000) { truncated = true; break; }
                var item = pending.Dequeue();
                CheckGrant(permission, grant);
                try
                {
                    using (var hold = new AssistantHandoffMcp.DirectoryLease(item.Item1, false, inspectCards: false))
                    {
                        foreach (string entry in Directory.EnumerateFileSystemEntries(item.Item1))
                        {
                            if (++inspected > 4096 || clock.ElapsedMilliseconds >= 2000 ||
                                matches.Count >= limit || totalCharacters + entry.Length > 4000)
                            { truncated = true; break; }
                            if (inspected % 16 == 0) CheckGrant(permission, grant);
                            FileAttributes attr;
                            try { attr = File.GetAttributes(entry); }
                            catch (IOException) { continue; }
                            catch (UnauthorizedAccessException) { continue; }
                            if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System |
                                FileAttributes.Device | FileAttributes.Offline)) != 0) continue;
                            string name = Path.GetFileName(entry);
                            if (name.Length == 0 || name.Any(Char.IsControl)) continue;
                            bool directory = (attr & FileAttributes.Directory) != 0;
                            if (expression.IsMatch(name))
                            {
                                matches.Add(new MatchEntry { path = entry, folder = directory });
                                totalCharacters += entry.Length;
                            }
                            if (directory && item.Item2 < depth && entry.Length <= 240)
                                pending.Enqueue(Tuple.Create(entry, item.Item2 + 1));
                        }
                    }
                }
                catch (InvalidDataException) { if (item.Item2 == 0) throw; }
                catch (IOException) { if (item.Item2 == 0) throw; }
                catch (UnauthorizedAccessException) { if (item.Item2 == 0) throw; }
                catch (RegexMatchTimeoutException) { truncated = true; }
            }
            CheckGrant(permission, grant);
            return new { matches, truncated };
        }

        private static void CheckGrant(ChatFolderPermissionStore permission, string grant)
        {
            if (!String.Equals(grant, permission.ReadNameSearchGrant(), StringComparison.Ordinal))
                throw new OperationCanceledException("Search this PC was turned off. No results were returned.");
        }

        private static string ValidateDirectory(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 240)
                throw new InvalidDataException("Use the full path of an ordinary folder on a local fixed drive.");
            string path = value.Replace('/', '\\');
            if (!PathStart.IsMatch(path) || path.Substring(2).IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|', '\0' }) >= 0 ||
                path.Any(Char.IsControl) || path.Substring(3).TrimEnd('\\').Split('\\').Any(part =>
                    part == "." || part == ".." || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) || DeviceName.IsMatch(part)))
                throw new InvalidDataException("Use the full path of an ordinary folder on a local fixed drive.");
            string drive = path.Substring(0, 3);
            if (new DriveInfo(drive).DriveType != DriveType.Fixed || !Directory.Exists(path))
                throw new InvalidDataException("The folder must exist on a local fixed drive.");
            return new DirectoryInfo(path).FullName;
        }
    }
}
