using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LocalAIChat
{
    internal static class ComputePairStore
    {
        private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("Local AI network compute pairing v1");
        private static string PairPath(string root) { return Path.Combine(root, "Settings", "compute-pair.dat"); }

        internal static ComputePair Load(string root)
        {
            string path = PairPath(root);
            if (!File.Exists(path)) return null;
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            using (var reader = new BinaryReader(input))
            {
                if (input.Length > 2048) throw new InvalidDataException("The saved model PC pairing is invalid.");
                try
                {
                    byte[] plain = ProtectedData.Unprotect(reader.ReadBytes((int)input.Length), Purpose, DataProtectionScope.CurrentUser);
                    return ComputePair.Parse(Encoding.UTF8.GetString(plain));
                }
                catch (CryptographicException) { throw new InvalidDataException("This Windows account cannot open the saved model PC pairing."); }
            }
        }

        internal static void Save(string root, ComputePair pair)
        {
            string path = PairPath(root);
            if (pair == null) { File.Delete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(pending, ProtectedData.Protect(Encoding.UTF8.GetBytes(pair.Code), Purpose, DataProtectionScope.CurrentUser));
                if (File.Exists(path)) File.Replace(pending, path, null);
                else File.Move(pending, path);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
    }
}
