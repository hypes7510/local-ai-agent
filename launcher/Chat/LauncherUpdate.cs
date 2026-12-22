using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal sealed class UpdateQueuedPrompt
    {
        public string Folder, Prompt, Draft;
        public string[] Paths;
        public string Batch, Label;
        public bool Blocked;
    }

    internal sealed class UpdateSession
    {
        public string Id, ModelFingerprint;
        public string[] Directories;
    }

    internal sealed class UpdateHandoff
    {
        public int Schema = 1;
        public string Folder, Draft, TranscriptRtf, LatestReply;
        public string PausedBatch;
        public bool ApproveChatProjectActions;
        public bool ResumePausedAfterUpdate;
        public string PhoneChatId;
        public long PhoneChatRevision;
        public string[] Attachments;
        public UpdateQueuedPrompt[] Queue;
        public UpdateSession Session;
    }

    internal static class LauncherUpdate
    {
        private const string HandoffArgument = "--update-handoff";
        private const int MaxHandoffSize = 24 * 1024 * 1024;
        private static readonly Regex BuildName = new Regex(@"^Local AI Agent v([1-9][0-9]*)\.exe$", RegexOptions.IgnoreCase);

        public static string FindNewerBuild(string root)
        {
            int current = Assembly.GetExecutingAssembly().GetName().Version.Major;
            return Directory.EnumerateFiles(root, "Local AI Agent v*.exe", SearchOption.TopDirectoryOnly)
                .Select(path => new { Path = path, Version = VersionInName(path) })
                .Where(build => build.Version > current)
                .OrderByDescending(build => build.Version)
                .Where(build => IsBuild(build.Path, build.Version))
                .Select(build => build.Path)
                .FirstOrDefault();
        }

        private static int VersionInName(string path)
        {
            var match = BuildName.Match(Path.GetFileName(path));
            int version;
            return match.Success && Int32.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out version) ? version : 0;
        }

        private static bool IsBuild(string path, int version)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                var info = FileVersionInfo.GetVersionInfo(path);
                return info.ProductName == "Local AI Agent" && info.FileMajorPart == version && File.Exists(path + ".sha256");
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        public static async Task LaunchAsync(string root, string executable, UpdateHandoff state)
        {
            string build = FindNewerBuild(root);
            if (build == null || !build.Equals(executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The update has changed. Check for it again.");

            string id = Guid.NewGuid().ToString("N");
            string handoff = HandoffPath(root, new[] { HandoffArgument, id });
            Directory.CreateDirectory(Path.GetDirectoryName(handoff));
            byte[] bytes = Encoding.UTF8.GetBytes(Serializer().Serialize(state));
            if (bytes.Length > MaxHandoffSize) throw new InvalidOperationException("The chat is too large to transfer in one update.");
            try
            {
                using (var file = new FileStream(handoff, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                Process successor;
                using (var candidate = new FileStream(build, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var sha = SHA256.Create())
                {
                    string expected = File.ReadAllText(build + ".sha256").Trim();
                    string actual = BitConverter.ToString(sha.ComputeHash(candidate)).Replace("-", "");
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The staged update does not match its checksum.");
                    successor = Process.Start(new ProcessStartInfo(build, HandoffArgument + " " + id)
                        { WorkingDirectory = root, UseShellExecute = false });
                }
                using (var next = successor)
                {
                    if (next == null) throw new InvalidOperationException("Could not start the updated app.");
                    var wait = Stopwatch.StartNew();
                    string expectedPid = next.Id.ToString(CultureInfo.InvariantCulture);
                    while (true)
                    {
                        if (next.HasExited || wait.Elapsed > TimeSpan.FromSeconds(15))
                            throw new InvalidOperationException("The new window could not confirm the transfer. This chat is still open.");
                        if (File.Exists(handoff + ".ready") && File.ReadAllText(handoff + ".ready") == expectedPid) break;
                        await Task.Delay(150);
                    }
                }
            }
            finally { File.Delete(handoff); File.Delete(handoff + ".ready"); }
        }

        public static UpdateHandoff ReadHandoff(string root, string[] args)
        {
            string path = HandoffPath(root, args);
            if (path == null) return null;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxHandoffSize || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The previous chat could not be loaded.");
            var state = Serializer().Deserialize<UpdateHandoff>(File.ReadAllText(path, Encoding.UTF8));
            if (state == null || state.Schema != 1 || !Directory.Exists(state.Folder))
                throw new InvalidDataException("The previous chat's working folder is unavailable.");
            return state;
        }

        public static void ConfirmHandoff(string root, string[] args)
        {
            string path = HandoffPath(root, args);
            if (path == null) return;
            if (!File.Exists(path)) throw new InvalidOperationException("The previous chat cancelled the update.");
            string ready = path + ".ready";
            string temporary = ready + ".tmp";
            try
            {
                using (var process = Process.GetCurrentProcess())
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                    writer.Write(process.Id.ToString(CultureInfo.InvariantCulture));
                if (!File.Exists(path)) throw new InvalidOperationException("The previous chat cancelled the update.");
                File.Move(temporary, ready);
            }
            finally { File.Delete(temporary); }
        }

        private static string HandoffPath(string root, string[] args)
        {
            if (args == null || args.Length == 0) return null;
            Guid id;
            if (args.Length != 2 || args[0] != HandoffArgument || !Guid.TryParseExact(args[1], "N", out id))
                throw new ArgumentException("The app update request is invalid.");
            return Path.Combine(root, "ClaudeCode", "Updates", id.ToString("N") + ".json");
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxHandoffSize };
        }
    }
}
