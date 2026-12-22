using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LocalAIChat
{
    internal sealed class ChatFolderPermissionStore
    {
        private readonly string path;
        private string NameSearchPath { get { return path + ".names"; } }

        public ChatFolderPermissionStore(string root, string project)
        {
            string normalized = Path.GetFullPath(project).TrimEnd('\\', '/').ToUpperInvariant();
            using (var hash = SHA256.Create())
            {
                string id = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(normalized))).Replace("-", "");
                path = Path.Combine(root, "Settings", "permissions", id + ".txt");
            }
        }

        public void Load(out bool reads, out bool edits)
        {
            reads = edits = false;
            try
            {
                using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (input.Length != 4 || input.ReadByte() != '1' || input.ReadByte() != ':')
                        throw new InvalidDataException("The saved file permissions are invalid.");
                    int readFlag = input.ReadByte();
                    int editFlag = input.ReadByte();
                    if ((readFlag != '0' && readFlag != '1') || (editFlag != '0' && editFlag != '1'))
                        throw new InvalidDataException("The saved file permissions are invalid.");
                    reads = readFlag == '1';
                    edits = editFlag == '1';
                }
            }
            catch (FileNotFoundException) { reads = true; }
            catch (DirectoryNotFoundException) { reads = true; }
        }

        internal string ReadNameSearchGrant()
        {
            try
            {
                using (var input = new FileStream(NameSearchPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(input, Encoding.ASCII, false))
                {
                    Guid grant;
                    string value = input.Length == 32 ? reader.ReadToEnd() : null;
                    return Guid.TryParseExact(value, "N", out grant) ? value : null;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        internal void SetNameSearch(bool enabled)
        {
            if (!enabled)
            {
                try { File.Delete(NameSearchPath); }
                catch (DirectoryNotFoundException) { }
                return;
            }
            if (ReadNameSearchGrant() != null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, Guid.NewGuid().ToString("N"), Encoding.ASCII);
                if (File.Exists(NameSearchPath)) File.Replace(temporary, NameSearchPath, null);
                else File.Move(temporary, NameSearchPath);
            }
            finally { File.Delete(temporary); }
        }

        public void Save(bool reads, bool edits)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.WriteByte((byte)'1');
                    output.WriteByte((byte)':');
                    output.WriteByte((byte)(reads ? '1' : '0'));
                    output.WriteByte((byte)(edits ? '1' : '0'));
                    output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
