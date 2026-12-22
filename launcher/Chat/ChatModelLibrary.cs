using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    public sealed class ChatModelInfo
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string ModelAlias { get; set; }
        public string Architecture { get; set; }
        public string ProfilePath { get; set; }
        public string ModelPath { get; set; }
        public long ModelBytes { get; set; }
        public double ParametersBillions { get; set; }
        public int ContextLength { get; set; }
        public bool IsCurrent { get; set; }
        public override string ToString() { return DisplayName; }
    }

    public sealed class ChatModelSnapshot
    {
        public string ProfileId { get; set; }
        public string ModelAlias { get; set; }
        public string ModelPath { get; set; }
        public int ContextLength { get; set; }
        public string ConfigurationHash { get; set; }
    }

    public sealed class ChatModelCatalog
    {
        public ChatModelInfo[] Models { get; set; }
        public ChatModelSnapshot Current { get; set; }
        public string[] Warnings { get; set; }
    }

    public sealed class ChatModelChange
    {
        public ChatModelSnapshot Previous { get; set; }
        public ChatModelSnapshot Current { get; set; }
        public bool Changed { get; set; }
        public bool CanRestore
        {
            get { return Changed && Previous != null && !String.IsNullOrEmpty(Previous.ProfileId); }
        }
    }

    // Selection commits model settings. The UI schedules it at an idle boundary
    // and then prepares/reconnects the agent using the normal launch workflow.
    public sealed class ChatModelLibrary
    {
        private const int MaxJsonBytes = 2 * 1024 * 1024;
        private static readonly Regex ValidId = new Regex("^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$");
        private static readonly Regex ShardName = new Regex("^(.*)-([0-9]{5})-of-([0-9]{5})\\.gguf$", RegexOptions.IgnoreCase);
        private readonly string root;

        public ChatModelLibrary(string rootDirectory)
        {
            if (String.IsNullOrWhiteSpace(rootDirectory)) throw new ArgumentException("Choose the Local AI installation.", "rootDirectory");
            root = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar);
            if (Regex.IsMatch(root, "^[A-Za-z]:$")) throw new ArgumentException("Choose the Local AI installation folder, not a drive root.", "rootDirectory");
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The Local AI installation is unavailable.");
            CheckOrdinaryPath(root);
        }

        public ChatModelSnapshot ReadCurrent()
        {
            byte[] bytes = ReadJsonBytes(Path.Combine(root, "config.json"));
            IDictionary<string, object> config = Parse(bytes);
            return new ChatModelSnapshot
            {
                ProfileId = Text(config, "profileId"),
                ModelAlias = Text(config, "modelName"),
                ModelPath = Text(config, "modelPath"),
                ContextLength = Number(config, "contextLength"),
                ConfigurationHash = Hash(bytes)
            };
        }

        public ChatModelCatalog ReadCatalog()
        {
            ChatModelSnapshot selected = ReadCurrent();
            var models = new List<ChatModelInfo>();
            var warnings = new List<string>();
            string profileRoot = Path.Combine(root, "Profiles");
            if (Directory.Exists(profileRoot))
            {
                CheckOrdinaryPath(profileRoot);
                foreach (string file in Directory.GetFiles(profileRoot, "*.json").OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                {
                    try { models.Add(ReadProfile(file, selected)); }
                    catch (Exception error)
                    {
                        if (!(error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
                            error is InvalidOperationException || error is FormatException || error is OverflowException)) throw;
                        warnings.Add(Path.GetFileName(file) + ": " + error.Message);
                    }
                }
            }
            if (String.IsNullOrEmpty(selected.ProfileId))
            {
                ChatModelInfo inferred = models.FirstOrDefault(value => String.Equals(value.ModelPath, selected.ModelPath, StringComparison.OrdinalIgnoreCase));
                if (inferred != null) selected.ProfileId = inferred.Id;
            }
            foreach (ChatModelInfo model in models)
                model.IsCurrent = String.Equals(model.Id, selected.ProfileId, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(model.ModelPath, selected.ModelPath, StringComparison.OrdinalIgnoreCase);
            return new ChatModelCatalog
            {
                Models = models.OrderByDescending(value => value.ParametersBillions).ThenByDescending(value => value.ModelBytes)
                    .ThenBy(value => value.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray(),
                Current = selected,
                Warnings = warnings.ToArray()
            };
        }

        public Task<ChatModelChange> SelectAsync(string profileId, string expectedConfigurationHash)
        {
            return Task.Run(() => Select(profileId, expectedConfigurationHash));
        }

        public ChatModelChange Select(string profileId, string expectedConfigurationHash)
        {
            if (String.IsNullOrEmpty(profileId) || !ValidId.IsMatch(profileId))
                throw new ArgumentException("The model profile ID is invalid.", "profileId");
            if (String.IsNullOrEmpty(expectedConfigurationHash) || !Regex.IsMatch(expectedConfigurationHash, "^[a-fA-F0-9]{64}$"))
                throw new ArgumentException("Refresh the model list before changing models.", "expectedConfigurationHash");
            string bridge = Path.Combine(root, "Select-ModelFromChat.ps1");
            CheckOrdinaryPath(bridge);
            if (!File.Exists(bridge)) throw new FileNotFoundException("The chat model selection helper is missing.");
            string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            string[] arguments = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", bridge,
                "-Root", root, "-ProfileId", profileId, "-ExpectedConfigurationHash", expectedConfigurationHash };
            var options = new ProcessStartInfo(shell, String.Join(" ", arguments.Select(Quote)))
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            using (var process = new Process { StartInfo = options })
            {
                process.Start();
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                Task.WaitAll(output, error);
                string line = output.Result.Split('\n').LastOrDefault(value => value.StartsWith("LOCALAI_MODEL_CHANGE ", StringComparison.Ordinal));
                if (process.ExitCode != 0 || line == null)
                    throw new InvalidOperationException(String.IsNullOrWhiteSpace(error.Result)
                        ? "The model selection did not complete. Refresh the model list and try again."
                        : error.Result.Trim());
                var result = new JavaScriptSerializer().DeserializeObject(line.Substring("LOCALAI_MODEL_CHANGE ".Length)) as IDictionary<string, object>;
                if (result == null) throw new InvalidOperationException("The model selection helper returned an invalid result.");
                return new ChatModelChange
                {
                    Previous = ReadSnapshot(Object(result, "Previous")),
                    Current = ReadSnapshot(Object(result, "Current")),
                    Changed = Convert.ToBoolean(result["Changed"], CultureInfo.InvariantCulture)
                };
            }
        }

        public Task<ChatModelChange> RestoreAsync(ChatModelChange failedChange)
        {
            return Task.Run(() => Restore(failedChange));
        }

        // Restores the prior registered profile using its current saved settings,
        // only while the failed selection's complete config hash is unchanged.
        public ChatModelChange Restore(ChatModelChange failedChange)
        {
            if (failedChange == null || !failedChange.CanRestore || failedChange.Current == null)
                throw new InvalidOperationException("There is no previous registered model to restore.");
            return Select(failedChange.Previous.ProfileId, failedChange.Current.ConfigurationHash);
        }

        private ChatModelInfo ReadProfile(string path, ChatModelSnapshot selected)
        {
            IDictionary<string, object> profile = Parse(ReadJsonBytes(path));
            if (Number(profile, "SchemaVersion") != 1) throw new InvalidOperationException("Unsupported profile version.");
            string id = Text(profile, "Id");
            if (!ValidId.IsMatch(id) || !String.Equals(Path.GetFileName(path), id + ".json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Profile ID does not match its registered filename.");
            IDictionary<string, object> settings = Object(profile, "Settings");
            string alias = Text(settings, "modelName");
            int context = Number(settings, "contextLength");
            if (String.IsNullOrWhiteSpace(alias) || context <= 0) throw new InvalidOperationException("Profile model settings are incomplete.");
            string modelPath = ModelFile(Text(profile, "ModelPath"));
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modelPath };
            object listed;
            if (profile.TryGetValue("ModelFiles", out listed) && listed != null)
            {
                IEnumerable sequence = listed as IEnumerable;
                if (sequence == null || listed is string) throw new InvalidOperationException("The profile file list is invalid.");
                foreach (object item in sequence)
                {
                    if (!(item is string) || files.Count > 4096) throw new InvalidOperationException("The profile file list is invalid.");
                    files.Add(ModelFile((string)item));
                }
            }
            Match shard = ShardName.Match(Path.GetFileName(modelPath));
            if (shard.Success)
            {
                int count = Int32.Parse(shard.Groups[3].Value, CultureInfo.InvariantCulture);
                int index = Int32.Parse(shard.Groups[2].Value, CultureInfo.InvariantCulture);
                if (count < 1 || count > 4096 || index < 1 || index > count) throw new InvalidOperationException("The GGUF shard numbering is invalid.");
                for (int part = 1; part <= count; part++)
                    files.Add(ModelFile(Path.Combine(Path.GetDirectoryName(modelPath), shard.Groups[1].Value + "-" + part.ToString("D5", CultureInfo.InvariantCulture) + "-of-" + count.ToString("D5", CultureInfo.InvariantCulture) + ".gguf")));
                if (files.Count != count) throw new InvalidOperationException("The profile includes unrelated GGUF files.");
            }
            else if (files.Count != 1) throw new InvalidOperationException("A single-file model has an invalid shard list.");
            long total = 0;
            foreach (string file in files)
            {
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    if (stream.Length < 24 || reader.ReadUInt32() != 0x46554747)
                        throw new InvalidOperationException("A model file does not contain a GGUF header.");
                    uint version = reader.ReadUInt32();
                    if (version != 2 && version != 3) throw new InvalidOperationException("A GGUF version is unsupported.");
                    total = checked(total + stream.Length);
                }
            }
            object recorded;
            if (profile.TryGetValue("ModelBytes", out recorded) && Convert.ToInt64(recorded, CultureInfo.InvariantCulture) != total)
                throw new InvalidOperationException("The installed model size differs from its imported profile.");
            string displayName = Text(profile, "DisplayName");
            Match parameterCount = Regex.Match(alias + " " + displayName, @"(?<![\d.])(\d+(?:\.\d+)?)\s*B\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            double billions = 0;
            if (parameterCount.Success) Double.TryParse(parameterCount.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out billions);
            return new ChatModelInfo
            {
                Id = id, DisplayName = FriendlyName(alias, String.IsNullOrWhiteSpace(displayName) ? alias : displayName), ParametersBillions = billions,
                ModelAlias = alias, Architecture = Text(profile, "Architecture"),
                ProfilePath = path, ModelPath = modelPath, ModelBytes = total, ContextLength = context,
                IsCurrent = String.Equals(id, selected.ProfileId, StringComparison.OrdinalIgnoreCase)
            };
        }

        internal static string FriendlyName(string alias, string fallback = null)
        {
            if (alias == null) return fallback ?? "Model";
            if (alias.StartsWith("Qwen3.5 9B DS9 USS Defiant", StringComparison.OrdinalIgnoreCase)) return "9B Defiant";
            if (alias.StartsWith("Qwen3.8 27B TURBO Fable", StringComparison.OrdinalIgnoreCase)) return "27B Turbo Fable";
            if (alias.StartsWith("Qwen3.6 Vl 40B Deckard", StringComparison.OrdinalIgnoreCase)) return "40B Deckard";
            if (alias.StartsWith("Qwen3-Coder-Next-80B", StringComparison.OrdinalIgnoreCase)) return "80B Coder";
            if (alias.StartsWith("Qwen3-Next-80B-A3B-Thinking", StringComparison.OrdinalIgnoreCase)) return "80B Thinking";
            return fallback ?? alias;
        }

        private string ModelFile(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) throw new InvalidOperationException("A model file path is invalid.");
            string file = Path.GetFullPath(path);
            string prefix = Path.Combine(root, "Models").TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !String.Equals(Path.GetExtension(file), ".gguf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A model file is outside this installation's model library.");
            CheckOrdinaryPath(file);
            if (!File.Exists(file)) throw new FileNotFoundException("An installed model file or shard is missing.");
            return file;
        }

        private static byte[] ReadJsonBytes(string path)
        {
            CheckOrdinaryPath(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > MaxJsonBytes) throw new InvalidOperationException("A model library settings file is too large.");
                var bytes = new byte[checked((int)stream.Length)];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int count = stream.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) throw new IOException("A settings file changed while it was being read.");
                    offset += count;
                }
                return bytes;
            }
        }

        private static IDictionary<string, object> Parse(byte[] bytes)
        {
            string text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\ufeff');
            var result = new JavaScriptSerializer { MaxJsonLength = MaxJsonBytes, RecursionLimit = 64 }.DeserializeObject(text) as IDictionary<string, object>;
            if (result == null) throw new InvalidOperationException("A model library settings file is invalid.");
            return result;
        }

        private static void CheckOrdinaryPath(string path)
        {
            string current = Path.GetFullPath(path);
            if (current.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidOperationException("Use a local model library.");
            while (!String.IsNullOrEmpty(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("A model library path is a link or reparse point.");
                string parent = Path.GetDirectoryName(current);
                if (String.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
                current = parent;
            }
        }

        private static string Hash(byte[] bytes)
        {
            using (SHA256 hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
        private static string Text(IDictionary<string, object> value, string key)
        {
            object item;
            return value.TryGetValue(key, out item) && item != null ? Convert.ToString(item, CultureInfo.InvariantCulture) : "";
        }
        private static int Number(IDictionary<string, object> value, string key)
        {
            object item;
            return value.TryGetValue(key, out item) && item != null ? Convert.ToInt32(item, CultureInfo.InvariantCulture) : 0;
        }
        private static IDictionary<string, object> Object(IDictionary<string, object> value, string key)
        {
            object item;
            IDictionary<string, object> result = value.TryGetValue(key, out item) ? item as IDictionary<string, object> : null;
            if (result == null) throw new InvalidOperationException("A model library settings object is missing.");
            return result;
        }
        private static ChatModelSnapshot ReadSnapshot(IDictionary<string, object> value)
        {
            return new ChatModelSnapshot { ProfileId = Text(value, "ProfileId"), ModelAlias = Text(value, "ModelAlias"),
                ModelPath = Text(value, "ModelPath"), ContextLength = Number(value, "ContextLength"), ConfigurationHash = Text(value, "ConfigurationHash") };
        }
        private static string Quote(string argument)
        {
            string quoted = Regex.Replace(argument, "(\\\\*)\"", "$1$1\\\"");
            return "\"" + Regex.Replace(quoted, "(\\\\+)$", "$1$1") + "\"";
        }
    }
}
