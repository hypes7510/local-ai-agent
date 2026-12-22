using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal sealed class PausedTask
    {
        public int Version = 1;
        public string Folder;
        public string Prompt;
        public string[] Attachments;
        public string[] SteeringNotes;
        public string[] Directories;
        public string Output;
        public string SessionId;
        public string ModelFingerprint;
        public bool ActionsUncertain;
        public bool ContextRecoveryNeeded, ContextRecoveryAttempted;
        public int? SavedSessionRecoveryAttempts;
        public bool? HadActionRequests;
        public string[] VerifiedReads;
        public bool? ApproveChatProjectActions;
    }

    internal sealed class PausedTaskStore
    {
        private readonly string directory;
        private readonly string path;
        private readonly string folder;

        public PausedTaskStore(string root, string folder)
        {
            directory = Path.Combine(root, "ClaudeCode", "Paused");
            this.folder = folder;
            using (var sha = SHA256.Create())
            {
                var key = sha.ComputeHash(Encoding.UTF8.GetBytes(folder.ToUpperInvariant()));
                path = Path.Combine(directory, BitConverter.ToString(key).Replace("-", "") + ".json");
            }
        }

        public PausedTask Load()
        {
            if (!File.Exists(path)) return null;
            var saved = Read(path);
            if (!folder.Equals(saved.Folder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The paused request belongs to another folder.");
            return saved;
        }

        public FileStream Acquire()
        {
            Directory.CreateDirectory(directory);
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new InvalidOperationException("This paused request is already in use in another chat window."); }
        }

        public void Save(PausedTask task)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(Serializer().Serialize(task));
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        public void Discard() { File.Delete(path); }

        public static string FindFolder(string root)
        {
            string directory = Path.Combine(root, "ClaudeCode", "Paused");
            if (!Directory.Exists(directory)) return null;
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.json").OrderByDescending(item => item.LastWriteTimeUtc))
            {
                try
                {
                    var saved = Read(file.FullName);
                    if (Directory.Exists(saved.Folder)) return saved.Folder;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return null;
        }

        private static PausedTask Read(string file)
        {
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new StreamReader(input, Encoding.UTF8))
            {
                var saved = Serializer().Deserialize<PausedTask>(reader.ReadToEnd());
                Guid sessionId;
                if (saved == null || saved.Version != 1 || String.IsNullOrWhiteSpace(saved.Folder) ||
                    String.IsNullOrWhiteSpace(saved.Prompt) || String.IsNullOrWhiteSpace(saved.ModelFingerprint) ||
                    (!String.IsNullOrEmpty(saved.SessionId) && !Guid.TryParseExact(saved.SessionId, "D", out sessionId)))
                    throw new InvalidDataException("Could not read the saved paused request.");
                return saved;
            }
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        }
    }
}
