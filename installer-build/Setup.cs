using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Local AI Agent Setup")]
[assembly: AssemblyProduct("Local AI Agent Setup")]
[assembly: AssemblyVersion("33.0.0.0")]
[assembly: AssemblyFileVersion("33.0.0.0")]

namespace LocalAISetup
{
    internal static class Program
    {
        internal const string AppName = "Local AI Agent";
        internal const string AppVersion = "33";
        internal const string AgentExe = "Local AI Agent v33.exe";
        internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LocalAIAgent";
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("LAIPKG01");

        [STAThread]
        private static int Main(string[] args)
        {
            bool silent = false;
            bool noShortcuts = false;
            bool noIntegration = false;
            string target = null;
            foreach (string a in args)
            {
                if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
                else if (a.Equals("/NOSHORTCUTS", StringComparison.OrdinalIgnoreCase)) noShortcuts = true;
                else if (a.Equals("/PORTABLE", StringComparison.OrdinalIgnoreCase)) noIntegration = true;
                else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase)) target = a.Substring(3).Trim('"');
            }
            if (string.IsNullOrWhiteSpace(target))
                target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Local AI");

            if (silent)
            {
                try
                {
                    Install(target, !noShortcuts && !noIntegration, !noIntegration, null);
                    return 0;
                }
                catch (Exception ex)
                {
                    try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "LocalAISetup-error.txt"), ex.ToString()); } catch { }
                    return 1;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm(target));
            return 0;
        }

        internal const string StartMenuFolder = "Local AI Agent";
        internal const string ManifestName = "installed-files.txt";
#if SMALL
        internal const string Intro = "This installs Local AI Agent v" + AppVersion + ". Ollama, Claude Code and an AI model are needed too and are not included. INSTALL NOTES.txt explains each step.";
#else
        internal const string Intro = "This installs Local AI Agent v" + AppVersion + ", the model runtime (NVIDIA) and offline dictation. Claude Code and an AI model are not included. INSTALL NOTES.txt explains each step.";
#endif

        // desktop: create desktop shortcuts. shortcuts: integrate with Windows (Start menu, uninstall entry).
        internal static void Install(string target, bool desktop, bool shortcuts, Action<int, string> progress)
        {
            if (progress == null) progress = delegate { };
            target = Path.GetFullPath(target);
            if (target.TrimEnd('\\').Length <= 2 || string.Equals(Path.GetPathRoot(target), target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a folder, not a whole drive. For example: " + Path.Combine(target, "Local AI"));
            string manifest = Path.Combine(target, ManifestName);
            if (Directory.Exists(target) && !File.Exists(manifest) && Directory.GetFileSystemEntries(target).Length > 0)
                throw new InvalidOperationException("That folder already has other files in it. Choose a new or empty folder.");
            Directory.CreateDirectory(target);
            var files = new List<string>();
            if (File.Exists(manifest)) files.AddRange(File.ReadAllLines(manifest, Encoding.UTF8));
            else File.WriteAllText(manifest, "", Encoding.UTF8);
            string exePath = Assembly.GetExecutingAssembly().Location;

            using (var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length < 16) throw new InvalidDataException("The installer is damaged (no package).");
                var trailer = new byte[16];
                fs.Seek(-16, SeekOrigin.End);
                ReadExactly(fs, trailer);
                for (int i = 0; i < 8; i++)
                    if (trailer[8 + i] != Magic[i]) throw new InvalidDataException("The installer is damaged (package marker missing). Download it again.");
                long offset = BitConverter.ToInt64(trailer, 0);
                long length = fs.Length - 16 - offset;
                if (offset <= 0 || length <= 0) throw new InvalidDataException("The installer is damaged (bad package offset).");

                using (var sub = new SubStream(fs, offset, length))
                using (var zip = new ZipArchive(sub, ZipArchiveMode.Read))
                {
                    long total = 0, done = 0;
                    foreach (var e in zip.Entries) total += e.Length;
                    string root = target.TrimEnd('\\') + "\\";
                    foreach (var e in zip.Entries)
                    {
                        string dest = Path.GetFullPath(Path.Combine(target, e.FullName));
                        if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Unsafe path in package: " + e.FullName);
                        if (e.FullName.EndsWith("/") || e.FullName.EndsWith("\\")) { Directory.CreateDirectory(dest); continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        progress(total == 0 ? 0 : (int)(done * 90 / total), "Installing " + e.FullName);
                        string tmp = dest + ".setup-tmp";
                        try
                        {
                            using (var input = e.Open())
                            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                                input.CopyTo(output, 1 << 20);
                            if (File.Exists(dest)) File.Delete(dest);
                            File.Move(tmp, dest);
                            string rel = dest.Substring(root.Length);
                            if (!files.Contains(rel)) { files.Add(rel); File.WriteAllLines(manifest, files.ToArray(), Encoding.UTF8); }
                        }
                        catch (IOException ex)
                        {
                            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                            throw new IOException("Could not write " + dest + ". Close Local AI (use Stop Local AI) and run Setup again.\n\n" + ex.Message, ex);
                        }
                        done += e.Length;
                    }
                }
            }

            progress(92, "Writing settings");
            foreach (string d in new[] { "Models", "Profiles", "logs", "Work" })
                Directory.CreateDirectory(Path.Combine(target, d));
            string config = Path.Combine(target, "config.json");
            string template = Path.Combine(target, "config.default.json");
            string server = FindServer(target);
            if (!File.Exists(config))
            {
                string json = File.ReadAllText(template, Encoding.UTF8);
                json = json.Replace("%SERVERPATH%", server.Replace("\\", "\\\\"));
                json = json.Replace("%INSTALLDIR%", target.TrimEnd('\\').Replace("\\", "\\\\"));
                File.WriteAllText(config, json, new UTF8Encoding(false));
            }
            else if (File.Exists(server))
            {
                // Running Setup again reconnects a missing runtime and leaves every other setting alone.
                string json = File.ReadAllText(config, Encoding.UTF8);
                var m = Regex.Match(json, "\"serverPath\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                if (m.Success && !File.Exists(m.Groups[1].Value.Replace("\\\\", "\\")))
                {
                    json = json.Substring(0, m.Groups[1].Index) + server.Replace("\\", "\\\\") + json.Substring(m.Groups[1].Index + m.Groups[1].Length);
                    File.WriteAllText(config, json, new UTF8Encoding(false));
                }
            }

            if (!shortcuts) { progress(100, "Done"); return; }

            progress(95, "Creating shortcuts");
            var created = new List<string>();
            string startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), StartMenuFolder);
            Directory.CreateDirectory(startMenu);
            CreateShortcuts(startMenu, target, created);
            if (desktop) CreateShortcuts(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), target, created);
            File.WriteAllLines(Path.Combine(target, "installed-shortcuts.txt"), created.ToArray(), Encoding.UTF8);

            progress(98, "Registering uninstaller");
            string uninstallScript = Path.Combine(target, "Uninstall Local AI.ps1");
            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", AppVersion);
                key.SetValue("Publisher", "Local AI");
                key.SetValue("InstallLocation", target);
                key.SetValue("DisplayIcon", Path.Combine(target, AgentExe));
                key.SetValue("UninstallString", "powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"" + uninstallScript + "\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            progress(100, "Done");
        }

        // The small installer uses the runtime that the official Ollama app installs.
        internal static string FindServer(string target)
        {
#if SMALL
            const string tail = @"lib\ollama\llama-server.exe";
            string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Ollama", tail);
            if (File.Exists(standard)) return standard;
            string paths = Environment.GetEnvironmentVariable("PATH") + ";" + Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
            foreach (string p in paths.Split(';'))
            {
                try
                {
                    string dir = p.Trim().Trim('"');
                    if (dir.Length == 0 || !File.Exists(Path.Combine(dir, "ollama.exe"))) continue;
                    string candidate = Path.GetFullPath(Path.Combine(dir, tail));
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
                catch (NotSupportedException) { }
            }
            return standard;
#else
            return Path.Combine(target, @"Runtime\llama\llama-server.exe");
#endif
        }

        private static void CreateShortcuts(string folder, string target, List<string> created)
        {
            string agent = Path.Combine(target, AgentExe);
            string ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            Shortcut(folder, "Local AI Agent", agent, "", target, agent, created);
            Shortcut(folder, "Choose AI Model", agent, "--models", target, agent, created);
            Shortcut(folder, "Import AI Model", agent, "--importer", target, agent, created);
            Shortcut(folder, "Start Local AI", ps, "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(target, "Start-LocalAI.ps1") + "\"", target, agent, created);
            Shortcut(folder, "Stop Local AI", ps, "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(target, "Stop-LocalAI.ps1") + "\"", target, agent, created);
        }

        private static void Shortcut(string folder, string name, string exe, string args, string workDir, string icon, List<string> created)
        {
            string path = Path.Combine(folder, name + ".lnk");
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(t);
            dynamic lnk = shell.CreateShortcut(path);
            lnk.TargetPath = exe;
            lnk.Arguments = args;
            lnk.WorkingDirectory = workDir;
            lnk.IconLocation = icon + ",0";
            lnk.Save();
            created.Add(path);
        }

        private static void ReadExactly(Stream s, byte[] buf)
        {
            int read = 0;
            while (read < buf.Length)
            {
                int n = s.Read(buf, read, buf.Length - read);
                if (n <= 0) throw new EndOfStreamException();
                read += n;
            }
        }
    }

    internal sealed class SubStream : Stream
    {
        private readonly Stream _base;
        private readonly long _start, _length;
        private long _pos;
        public SubStream(Stream b, long start, long length) { _base = b; _start = start; _length = length; }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return _length; } }
        public override long Position { get { return _pos; } set { _pos = value; } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            long remain = _length - _pos;
            if (remain <= 0) return 0;
            if (count > remain) count = (int)remain;
            _base.Seek(_start + _pos, SeekOrigin.Begin);
            int n = _base.Read(buffer, offset, count);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            if (origin == SeekOrigin.Begin) _pos = offset;
            else if (origin == SeekOrigin.Current) _pos += offset;
            else _pos = _length + offset;
            return _pos;
        }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

    internal sealed class SetupForm : Form
    {
        private readonly TextBox _path = new TextBox();
        private readonly CheckBox _desktop = new CheckBox();
        private readonly Button _install = new Button();
        private readonly Button _browse = new Button();
        private readonly ProgressBar _bar = new ProgressBar();
        private readonly Label _status = new Label();

        public SetupForm(string defaultPath)
        {
            Text = "Local AI Agent v" + Program.AppVersion + " Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(560, 250);
            Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            var intro = new Label
            {
                Text = Program.Intro,
                Location = new Point(16, 14), Size = new Size(530, 44)
            };
            var lbl = new Label { Text = "Install folder:", Location = new Point(16, 68), AutoSize = true };
            _path.Location = new Point(16, 90); _path.Size = new Size(430, 26); _path.Text = defaultPath;
            _browse.Text = "Browse..."; _browse.Location = new Point(454, 88); _browse.Size = new Size(90, 28);
            _browse.Click += delegate
            {
                using (var d = new FolderBrowserDialog { Description = "Choose where to install Local AI", SelectedPath = _path.Text })
                    if (d.ShowDialog(this) == DialogResult.OK) _path.Text = Path.Combine(d.SelectedPath, "Local AI");
            };
            _desktop.Text = "Create desktop shortcuts"; _desktop.Checked = true; _desktop.Location = new Point(16, 124); _desktop.AutoSize = true;
            _bar.Location = new Point(16, 158); _bar.Size = new Size(528, 18);
            _status.Location = new Point(16, 182); _status.Size = new Size(528, 22); _status.AutoEllipsis = true;
            _install.Text = "Install"; _install.Location = new Point(454, 210); _install.Size = new Size(90, 30);
            _install.Click += OnInstall;
            AcceptButton = _install;
            Controls.AddRange(new Control[] { intro, lbl, _path, _browse, _desktop, _bar, _status, _install });
        }

        private void OnInstall(object sender, EventArgs e)
        {
            string target = _path.Text.Trim();
            if (target.Length == 0) return;
            bool desktop = _desktop.Checked;
            _install.Enabled = _browse.Enabled = _path.Enabled = _desktop.Enabled = false;
            var th = new Thread(() =>
            {
                try
                {
                    Program.Install(target, desktop, true, (p, s) => BeginInvoke((Action)(() => { _bar.Value = Math.Max(0, Math.Min(100, p)); _status.Text = s; })));
                    BeginInvoke((Action)(() =>
                    {
                        MessageBox.Show(this,
                            "Local AI Agent v" + Program.AppVersion + " is installed in:\r\n" + target +
                            "\r\n\r\nModel runtime: " + (File.Exists(Program.FindServer(target)) ? "found." : "NOT FOUND. Install Ollama from ollama.com.") +
                            "\r\n\r\nThe install notes will open next. They list what is still needed.",
                            "Setup complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        try { System.Diagnostics.Process.Start("notepad.exe", "\"" + Path.Combine(target, "INSTALL NOTES.txt") + "\""); } catch { }
                        Close();
                    }));
                }
                catch (Exception ex)
                {
                    BeginInvoke((Action)(() =>
                    {
                        MessageBox.Show(this, ex.Message, "Setup failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        _install.Enabled = _browse.Enabled = _path.Enabled = _desktop.Enabled = true;
                    }));
                }
            });
            th.IsBackground = true;
            th.Start();
        }
    }
}
