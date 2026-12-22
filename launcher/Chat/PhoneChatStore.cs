using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal sealed class PhoneChatSaved
    {
        public string Id;
        public long Revision;
        public bool WasBusy;
        public UpdateHandoff Chat;
    }

    internal sealed class PhoneChatStore
    {
        private const int Maximum = 24 * 1024 * 1024;
        private const int CipherMaximum = Maximum + 65536;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("LocalAIPhoneChat1\n");
        private readonly string root, directory, current;
        private readonly object gate = new object();

        private sealed class Envelope
        {
            public int Schema = 1;
            public PhoneChatSaved Value;
        }

        public PhoneChatStore(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) throw new ArgumentException("A local application folder is required.", "root");
            this.root = Path.GetFullPath(root);
            if (this.root.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(this.root))
                throw new ArgumentException("The application folder must be an existing local folder.", "root");
            Ordinary(this.root);
            directory = Path.Combine(this.root, "ClaudeCode", "PhoneChats");
            current = Path.Combine(directory, "current.bin");
        }

        public PhoneChatSaved LoadCurrent()
        {
            lock (gate)
            {
                if (!Directory.Exists(directory)) return null;
                Ordinary(directory);
                if (!File.Exists(current)) return null;
                string id = Encoding.UTF8.GetString(ReadProtected(current, "current", 128));
                return LoadCore(Id(id));
            }
        }

        public PhoneChatSaved Load(string id)
        {
            string key = Id(id);
            lock (gate)
            {
                if (!Directory.Exists(directory)) return null;
                Ordinary(directory);
                return LoadCore(key);
            }
        }

        public string[] ListIds()
        {
            lock (gate)
            {
                if (!Directory.Exists(directory)) return new string[0];
                Ordinary(directory);
                return new DirectoryInfo(directory).EnumerateFiles("*.chat", SearchOption.TopDirectoryOnly)
                    .Where(file => IsId(file.Name.Substring(0, file.Name.Length - 5)) &&
                        (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length <= CipherMaximum + Magic.Length)
                    .OrderByDescending(file => file.LastWriteTimeUtc).Take(30)
                    .Select(file => file.Name.Substring(0, file.Name.Length - 5)).ToArray();
            }
        }

        public void Save(PhoneChatSaved saved)
        {
            Validate(saved);
            string key = Id(saved.Id);
            byte[] plain = new UTF8Encoding(false, true).GetBytes(Serializer().Serialize(new Envelope { Value = saved }));
            if (plain.Length > Maximum) throw new InvalidDataException("The saved chat exceeds 24 MiB.");
            try
            {
                lock (gate)
                {
                    EnsureDirectory();
                    string lockPath = Path.Combine(directory, "store.lock");
                    if (File.Exists(lockPath)) Ordinary(lockPath);
                    using (var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        var previous = LoadCore(key);
                        if (previous != null && previous.Revision > saved.Revision)
                            throw new InvalidOperationException("A newer version of this chat has already been saved.");
                        AtomicProtected(Path.Combine(directory, key + ".chat"), plain, "chat");
                        // Only point at a complete encrypted chat. Saving a new
                        // GUID never removes or overwrites a previous chat ID.
                        AtomicProtected(current, Encoding.UTF8.GetBytes(key), "current");
                    }
                }
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        private PhoneChatSaved LoadCore(string key)
        {
            string path = Path.Combine(directory, key + ".chat");
            if (!File.Exists(path)) return null;
            byte[] plain = ReadProtected(path, "chat", Maximum);
            try
            {
                Envelope envelope;
                try { envelope = Serializer().Deserialize<Envelope>(new UTF8Encoding(false, true).GetString(plain)); }
                catch (ArgumentException error) { throw new InvalidDataException("The saved chat format is invalid.", error); }
                catch (InvalidOperationException error) { throw new InvalidDataException("The saved chat format is invalid.", error); }
                if (envelope == null || envelope.Schema != 1) throw new InvalidDataException("The saved chat version is unsupported.");
                Validate(envelope.Value);
                if (Id(envelope.Value.Id) != key) throw new InvalidDataException("The saved chat ID does not match its file.");
                return envelope.Value;
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        private void EnsureDirectory()
        {
            Ordinary(root);
            foreach (string path in new[] { Path.Combine(root, "ClaudeCode"), directory })
            {
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                Ordinary(path);
            }
        }

        private static void Ordinary(string path)
        {
            FileSystemInfo item = Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path);
            while (item != null)
            {
                if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Saved chats must use ordinary local paths without links.");
                var file = item as FileInfo;
                item = file != null ? file.Directory : ((DirectoryInfo)item).Parent;
            }
        }

        private static string Id(string value)
        {
            Guid id;
            if (String.IsNullOrEmpty(value) || (!Guid.TryParseExact(value, "N", out id) && !Guid.TryParseExact(value, "D", out id)) || id == Guid.Empty)
                throw new InvalidDataException("The saved chat ID must be a nonempty GUID.");
            return id.ToString("N");
        }
        private static bool IsId(string value) { try { return Id(value) == value; } catch (InvalidDataException) { return false; } }

        private static void Validate(PhoneChatSaved saved)
        {
            if (saved == null || saved.Chat == null || saved.Chat.Schema != 1 || saved.Revision < 0)
                throw new InvalidDataException("The saved chat structure is invalid.");
            Id(saved.Id);
            long budget = 0;
            Folder(saved.Chat.Folder, ref budget);
            Text(saved.Chat.Draft, ref budget); Text(saved.Chat.TranscriptRtf, ref budget); Text(saved.Chat.LatestReply, ref budget);
            Text(saved.Chat.PausedBatch, ref budget); Paths(saved.Chat.Attachments, ref budget);
            if (saved.Chat.Queue != null)
            {
                if (saved.Chat.Queue.Length > 256) throw new InvalidDataException("The saved chat has too many queued tasks.");
                foreach (var item in saved.Chat.Queue)
                {
                    if (item == null) throw new InvalidDataException("A saved queued task is invalid.");
                    Folder(item.Folder, ref budget); Text(item.Prompt, ref budget); Text(item.Draft, ref budget);
                    Text(item.Batch, ref budget); Text(item.Label, ref budget); Paths(item.Paths, ref budget);
                }
            }
            if (saved.Chat.Session != null)
            {
                Guid session;
                if (String.IsNullOrEmpty(saved.Chat.Session.Id) ||
                    (!Guid.TryParseExact(saved.Chat.Session.Id,"D",out session) && !Guid.TryParseExact(saved.Chat.Session.Id,"N",out session)))
                    throw new InvalidDataException("The saved native chat session is invalid.");
                Text(saved.Chat.Session.Id, ref budget); Text(saved.Chat.Session.ModelFingerprint, ref budget);
                Paths(saved.Chat.Session.Directories, ref budget);
            }
        }
        private static void Folder(string value, ref long budget)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 32768 || value.IndexOf('\0') >= 0 || !Path.IsPathRooted(value))
                throw new InvalidDataException("A saved chat folder is invalid.");
            Text(value, ref budget);
        }
        private static void Paths(string[] paths, ref long budget)
        {
            if (paths == null) return;
            if (paths.Length > 256) throw new InvalidDataException("The saved chat has too many file references.");
            foreach (string value in paths)
            {
                if (String.IsNullOrWhiteSpace(value) || value.Length > 32768 || value.IndexOf('\0') >= 0)
                    throw new InvalidDataException("A saved file reference is invalid.");
                Text(value, ref budget);
            }
        }
        private static void Text(string value, ref long budget)
        {
            if (value == null) return;
            if (value.Length > Maximum) throw new InvalidDataException("The saved chat exceeds 24 MiB.");
            budget += Encoding.UTF8.GetByteCount(value);
            if (budget > Maximum) throw new InvalidDataException("The saved chat exceeds 24 MiB.");
        }

        private static byte[] ReadProtected(string path, string purpose, int maximum)
        {
            Ordinary(path);
            byte[] encoded;
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (input.Length <= Magic.Length || input.Length > Math.Min(CipherMaximum, maximum + 65536) + Magic.Length)
                    throw new InvalidDataException("The encrypted saved chat has an invalid size.");
                encoded = new byte[(int)input.Length];
                int offset = 0;
                while (offset < encoded.Length)
                {
                    int count = input.Read(encoded, offset, encoded.Length - offset);
                    if (count == 0) throw new InvalidDataException("The encrypted saved chat is truncated.");
                    offset += count;
                }
            }
            if (!Magic.SequenceEqual(encoded.Take(Magic.Length))) throw new InvalidDataException("The encrypted saved chat header is invalid.");
            byte[] cipher = new byte[encoded.Length - Magic.Length];
            Buffer.BlockCopy(encoded, Magic.Length, cipher, 0, cipher.Length);
            byte[] plain;
            try { plain = ProtectedData.Unprotect(cipher, Entropy(purpose), DataProtectionScope.CurrentUser); }
            catch (CryptographicException error) { throw new InvalidDataException("The saved chat cannot be decrypted by this Windows account or has been damaged.", error); }
            if (plain.Length > maximum) { Array.Clear(plain, 0, plain.Length); throw new InvalidDataException("The saved chat exceeds its size limit."); }
            return plain;
        }

        private static void AtomicProtected(string path, byte[] plain, string purpose)
        {
            byte[] cipher = ProtectedData.Protect(plain, Entropy(purpose), DataProtectionScope.CurrentUser);
            if (cipher.Length > CipherMaximum) throw new InvalidDataException("The encrypted saved chat exceeds its size limit.");
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (File.Exists(path)) Ordinary(path);
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(Magic, 0, Magic.Length); output.Write(cipher, 0, cipher.Length); output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        private static byte[] Entropy(string purpose) { return Encoding.UTF8.GetBytes("LocalAI.PhoneChatStore.v1:" + purpose); }
        private static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = Maximum, RecursionLimit = 32 }; }
    }
}
