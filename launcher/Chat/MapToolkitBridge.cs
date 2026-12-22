using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAIChat
{
    internal sealed class MapToolkitResult
    {
        public int ExitCode;
        public string Output;
    }

    internal static class MapToolkitBridge
    {
        private const string ScriptHash = "0561867F94FC2A9ECFEE456E771A9C4B311347C46152F61A7E29977ECE437A8B";
        private static readonly Regex MapName = new Regex(@"\Azm_[a-z0-9_]{1,28}\z", RegexOptions.CultureInvariant);
        private static readonly string[] Commands = { "check", "info", "status", "prefabs" };

        public static string Resolve(string installRoot)
        {
            string toolkit = Path.Combine(Path.GetFullPath(installRoot), "Work", "MapToolkit");
            if (!Directory.Exists(toolkit) || !File.Exists(Path.Combine(toolkit, "bo3map.py")))
                throw new DirectoryNotFoundException("MapToolkit was not found in the Local AI Work folder.");
            for (var entry = new DirectoryInfo(toolkit); entry != null; entry = entry.Parent)
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("MapToolkit must be in an ordinary local folder.");
            ValidateFile(Path.Combine(toolkit, "bo3map.py"), 256 * 1024);
            return toolkit;
        }

        public static bool CoversProject(string installRoot, string project)
        {
            string work = Path.Combine(Path.GetFullPath(installRoot), "Work");
            string chosen = Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar);
            return chosen.Equals(work, StringComparison.OrdinalIgnoreCase) ||
                chosen.Equals(Path.Combine(work, "MapToolkit"), StringComparison.OrdinalIgnoreCase);
        }

        public static string[] ListMaps(string installRoot)
        {
            string maps = Path.Combine(Resolve(installRoot), "maps");
            if (!Directory.Exists(maps)) return new string[0];
            ValidateDirectory(maps);
            return Directory.EnumerateDirectories(maps).Take(500)
                .Where(path => MapName.IsMatch(Path.GetFileName(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        }

        public static bool ValidRequest(string command, string map)
        {
            return Commands.Contains(command, StringComparer.Ordinal) &&
                (command == "prefabs" ? String.IsNullOrEmpty(map) : map != null && MapName.IsMatch(map));
        }

        public static async Task<MapToolkitResult> RunAsync(string installRoot, string command, string map, CancellationToken cancellation)
        {
            if (!ValidRequest(command, map)) throw new ArgumentException("Choose a toolkit command and, except for prefabs, a lowercase zm_ map name.");
            cancellation.ThrowIfCancellationRequested();
            string toolkit = Resolve(installRoot);
            string script = Path.Combine(toolkit, "bo3map.py");
            // The toolkit sits in the editable project. Review each executable revision and
            // hold this copy open read-only during the command so an edit cannot replace it.
            using (var directories = new AssistantHandoffMcp.DirectoryLease(toolkit, false, inspectCards: false))
            using (var source = AssistantHandoffMcp.OpenOrdinaryFile(script, false))
            using (var sha = SHA256.Create())
            {
                if (source.Length > 256 * 1024 || BitConverter.ToString(sha.ComputeHash(source)).Replace("-", "") != ScriptHash)
                    throw new InvalidDataException("The toolkit script changed. Ask for its Local AI integration to be verified again.");
                string selected = command == "prefabs" ? null : Path.Combine(toolkit, "maps", map);
                if (command == "status" && !Directory.Exists(selected))
                    return new MapToolkitResult { Output = "NO BUILD yet for " + map };
                using (var mapDirectories = selected == null ? null : new AssistantHandoffMcp.DirectoryLease(selected, false, inspectCards: false))
                using (var layout = HoldLayout(selected, command))
                {
                    return await ExecuteAsync(toolkit, script, command, map, cancellation).ConfigureAwait(false);
                }
            }
        }

        private static async Task<MapToolkitResult> ExecuteAsync(string toolkit, string script, string command, string map, CancellationToken cancellation)
        {
            string builds = command == "status" ? Path.Combine(toolkit, "maps", map, "build") : null;
            using (var buildDirectory = builds != null && Directory.Exists(builds) ? new AssistantHandoffMcp.DirectoryLease(builds, false, inspectCards: false) : null)
            {
                // Inspect but do not hold status.json; the toolkit worker replaces it atomically.
                if (buildDirectory != null && File.Exists(Path.Combine(builds, "status.json")))
                    ValidateFile(Path.Combine(builds, "status.json"), 128 * 1024);
                var start = new ProcessStartInfo(PythonExecutable(), "-X utf8 -I -S -B \"" + script + "\" " + command + (map == null ? "" : " " + map))
                {
                    // The script finds its data relative to __file__. A trusted working folder
                    // also keeps the status command's tasklist lookup out of the project.
                    WorkingDirectory = Environment.SystemDirectory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                start.EnvironmentVariables.Remove("BO3_GAME");
                start.EnvironmentVariables["PATH"] = Environment.SystemDirectory;
                start.EnvironmentVariables["NoDefaultCurrentDirectoryInExePath"] = "1";
                using (var worker = Process.Start(start))
                {
                    if (worker == null) throw new InvalidOperationException("MapToolkit did not start.");
                    Task<string> output = BoundedOutput(worker.StandardOutput);
                    Task<string> errors = BoundedOutput(worker.StandardError);
                    var clock = Stopwatch.StartNew();
                    try
                    {
                        while (!worker.HasExited)
                        {
                            if (clock.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException("MapToolkit did not finish this check within 12 seconds.");
                            await Task.Delay(60, cancellation).ConfigureAwait(false);
                        }
                        await Task.WhenAny(Task.WhenAll(output, errors), Task.Delay(600)).ConfigureAwait(false);
                        string note = errors.Status == TaskStatus.RanToCompletion ? errors.Result : "";
                        string text = output.Status == TaskStatus.RanToCompletion ? output.Result : "";
                        return new MapToolkitResult { ExitCode = worker.ExitCode, Output = (text + (note.Length == 0 ? "" : "\n" + note)).Trim() };
                    }
                    finally
                    {
                        try { if (!worker.HasExited) worker.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (Win32Exception) { }
                    }
                }
            }
        }

        private static string PythonExecutable()
        {
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe");
            if (!File.Exists(installed)) throw new FileNotFoundException("Python 3.12 was not found in the current Windows account.");
            ValidateFile(installed, 5 * 1024 * 1024);
            return installed;
        }

        private static FileStream HoldLayout(string selected, string command)
        {
            if (command != "check" && command != "info") return null;
            string path = Path.Combine(selected, "layout.json");
            ValidateFile(path, 256 * 1024);
            var layout = AssistantHandoffMcp.OpenOrdinaryFile(path, false);
            if (layout.Length <= 256 * 1024) return layout;
            layout.Dispose();
            throw new InvalidDataException("The layout exceeds the supported size limit.");
        }

        private static void ValidateDirectory(string directory)
        {
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("The selected map folder does not exist.");
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Toolkit folders must be ordinary folders without links.");
        }

        private static void ValidateFile(string path, int maximumBytes)
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException("The toolkit input file does not exist.", file.Name);
            if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0 || file.Length > maximumBytes)
                throw new InvalidDataException("The toolkit input is a link, offline, or larger than the supported limit.");
        }

        private static async Task<string> BoundedOutput(StreamReader input)
        {
            const int limit = 3000;
            var result = new StringBuilder();
            var buffer = new char[1024];
            bool clipped = false;
            try
            {
                int read;
                while ((read = await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    int keep = Math.Min(read, limit - result.Length);
                    result.Append(buffer, 0, keep);
                    if (keep < read) clipped = true;
                }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            if (clipped) result.AppendLine().Append("[Output shortened]");
            return result.ToString();
        }
    }
}
