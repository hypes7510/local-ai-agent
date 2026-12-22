using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LocalAIChat
{
    internal sealed partial class LocalChatForm
    {
        private const int MaximumSavedHosts = 24;

        private TabPage BuildConnectionsPage()
        {
            var page = new TabPage("Connect") { BackColor = Background, AutoScroll = true, Padding = new Padding(24, 15, 24, 15) };
            var rows = new TableLayoutPanel { Dock = DockStyle.Top, Height = 650, ColumnCount = 1, RowCount = 10 };
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 44, 34, 175, 34, 36, 36, 45, 66, 31, 149 })
                rows.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            page.Controls.Add(rows);

            var title = MakeLabel("Local AI connections", TextColor);
            var heading = LocalBrand.HeadingFont(20f);
            title.Font = heading;
            title.Disposed += delegate { heading.Dispose(); };
            rows.Controls.Add(title, 0, 0);
            rows.Controls.Add(MakeLabel("Save and check model servers on your private network.", MutedColor), 0, 1);

            rows.Controls.Add(BuildComputeControls(), 0, 2);
            var saved = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = InputColor, ForeColor = TextColor, AccessibleName = "Saved model hosts" };
            rows.Controls.Add(saved, 0, 3);
            var name = ConnectionInput(rows, 4, "Host name", "Example: Upstairs PC");
            var endpoint = ConnectionInput(rows, 5, "Server URL", "Example: http://192.168.1.25:11434");
            var actions = MakeActions();
            var check = MakeButton("Check server", 114, true);
            var save = MakeButton("Save host", 99, false);
            var remove = MakeButton("Remove host", 108, false);
            var copy = MakeButton("Copy URL", 91, false);
            actions.Controls.AddRange(new Control[] { check, save, remove, copy });
            rows.Controls.Add(actions, 0, 6);
            var status = MakeLabel("Enter a private IP address and port for a PC already serving a model.", MutedColor);
            status.TextAlign = ContentAlignment.TopLeft;
            status.AccessibleName = "Model connection status";
            rows.Controls.Add(status, 0, 7);

            rows.Controls.Add(MakeLabel("Use this chat on your phone", TextColor), 0, 8);
            rows.Controls.Add(BuildPhoneControls(), 0, 9);

            var hosts = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try { hosts = LoadConnectionHosts(); }
            catch (Exception error) { status.Text = "Could not load saved hosts. " + error.Message; }
            Action<string> reload = selected =>
            {
                saved.Items.Clear();
                foreach (string host in hosts.Keys) saved.Items.Add(host);
                if (selected != null) saved.SelectedItem = selected;
                remove.Enabled = saved.SelectedItem != null;
            };
            saved.SelectedIndexChanged += delegate
            {
                string selected = saved.SelectedItem as string;
                remove.Enabled = selected != null;
                if (selected == null) return;
                name.Text = selected;
                endpoint.Text = hosts[selected];
            };
            reload(hosts.Keys.FirstOrDefault());
            if (hosts.Count == 0)
            {
                try
                {
                    var config = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(root, "config.json")));
                    object port;
                    if (config != null && config.TryGetValue("port", out port) && port is int && (int)port > 0 && (int)port < 65536)
                    {
                        name.Text = "This PC";
                        endpoint.Text = "http://127.0.0.1:" + port;
                    }
                }
                catch (Exception) { }
            }
            var lifetime = new CancellationTokenSource();
            page.Disposed += delegate { lifetime.Cancel(); lifetime.Dispose(); };
            LocalModelHostInfo lastCheck = null;

            check.Click += async delegate
            {
                check.Enabled = false;
                status.Text = "Checking the model server…";
                try
                {
                    var result = await LocalModelHost.CheckAsync(endpoint.Text, lifetime.Token);
                    if (page.IsDisposed) return;
                    lastCheck = result;
                    status.Text = result.Service + " · " + (result.Models.Length == 0 ? "No models listed" :
                        String.Join(", ", result.Models.Take(4)) + (result.Models.Length > 4 ? " and " + (result.Models.Length - 4) + " more" : ""));
                }
                catch (Exception error) { if (!page.IsDisposed) status.Text = error.Message; }
                finally { if (!page.IsDisposed) check.Enabled = true; }
            };
            save.Click += delegate
            {
                try
                {
                    string key = name.Text.Trim();
                    if (key.Length == 0 || key.Any(Char.IsControl)) throw new ArgumentException("Enter a name for the host.");
                    var changed = new SortedDictionary<string, string>(hosts, StringComparer.OrdinalIgnoreCase);
                    if (!changed.ContainsKey(key) && changed.Count >= MaximumSavedHosts) throw new ArgumentException("Remove a saved host before adding another.");
                    changed[key] = LocalModelHost.ValidateEndpoint(endpoint.Text).AbsoluteUri;
                    SaveConnectionHosts(changed);
                    hosts = changed;
                    reload(hosts.Keys.First(host => host.Equals(key, StringComparison.OrdinalIgnoreCase)));
                    status.Text = "Host saved.";
                }
                catch (Exception error) { status.Text = error.Message; }
            };
            remove.Click += delegate
            {
                string selected = saved.SelectedItem as string;
                if (selected == null) return;
                try
                {
                    var changed = new SortedDictionary<string, string>(hosts, StringComparer.OrdinalIgnoreCase);
                    changed.Remove(selected);
                    SaveConnectionHosts(changed);
                    hosts = changed;
                    reload(hosts.Keys.FirstOrDefault());
                    if (hosts.Count == 0) { name.Clear(); endpoint.Clear(); }
                    status.Text = "Host removed.";
                }
                catch (Exception error) { status.Text = error.Message; }
            };
            copy.Click += delegate
            {
                try
                {
                    Uri host = LocalModelHost.ValidateEndpoint(endpoint.Text);
                    Uri address = lastCheck != null && lastCheck.Endpoint == host.AbsoluteUri && lastCheck.Service == "OpenAI-compatible"
                        ? new Uri(host, "v1") : host;
                    Clipboard.SetText(address.AbsoluteUri);
                    status.Text = "Server URL copied.";
                }
                catch (Exception error) { status.Text = error.Message; }
            };
            return page;
        }

        private TextBox ConnectionInput(TableLayoutPanel rows, int index, string label, string example)
        {
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.Controls.Add(MakeLabel(label, TextColor), 0, 0);
            var input = new TextBox { Dock = DockStyle.Top, BackColor = InputColor, ForeColor = TextColor,
                BorderStyle = BorderStyle.FixedSingle, AccessibleName = label, MaxLength = label == "Host name" ? 60 : 240 };
            hints.SetToolTip(input, example);
            row.Controls.Add(input, 1, 0);
            rows.Controls.Add(row, 0, index);
            return input;
        }

        private string ConnectionFile { get { return Path.Combine(root, "Settings", "model-hosts.json"); } }

        private SortedDictionary<string, string> LoadConnectionHosts()
        {
            var hosts = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(ConnectionFile)) return hosts;
            using (var stream = new FileStream(ConnectionFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var input = new StreamReader(stream, Encoding.UTF8))
            {
                if (stream.Length > 32768) throw new InvalidDataException("The host list exceeds its size limit.");
                var stored = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(input.ReadToEnd());
                if (stored == null || stored.Count > MaximumSavedHosts) throw new InvalidDataException("The saved host list is invalid.");
                foreach (var host in stored) hosts[host.Key] = LocalModelHost.ValidateEndpoint(host.Value).AbsoluteUri;
            }
            return hosts;
        }

        private void SaveConnectionHosts(IDictionary<string, string> hosts)
        {
            string path = ConnectionFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(hosts), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void OpenConnectionLink(string url, Label status)
        {
            try { using (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { } }
            catch (Exception error) { status.Text = error.Message; }
        }
    }
}
