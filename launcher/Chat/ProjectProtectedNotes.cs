using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalAIChat
{
    internal static class ProjectProtectedNotes
    {
        internal const string ProtectTool = "protect_note";
        internal const string UnprotectTool = "unprotect_note";
        internal const int TextLimit = 2000;
        private const int MaximumCipherBytes = 16384;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex IdPattern = new Regex(@"\A[a-f0-9]{32}\z", RegexOptions.CultureInvariant);

        internal static string Protect(string project, string text)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > TextLimit)
                throw new InvalidDataException("Enter a note of 1 to 2,000 characters.");
            string id = Guid.NewGuid().ToString("N");
            byte[] plain = Utf8.GetBytes(text);
            try
            {
                using (var root = new AssistantHandoffMcp.DirectoryLease(project, false, inspectCards: false))
                {
                    byte[] cipher = ProtectedData.Protect(plain, Entropy(root.Root, id), DataProtectionScope.CurrentUser);
                    string directory = Path.Combine(root.Root, ".ai-private");
                    Directory.CreateDirectory(directory);
                    using (var notes = new AssistantHandoffMcp.DirectoryLease(directory, false, inspectCards: false))
                    using (var output = AssistantHandoffMcp.OpenOrdinaryFile(NotePath(notes.Root, id), true))
                    {
                        output.Write(cipher, 0, cipher.Length);
                        output.Flush(true);
                    }
                }
                return id;
            }
            catch (CryptographicException)
            {
                throw new InvalidDataException("Windows could not encrypt the note for this account.");
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal static string Unprotect(string project, string id)
        {
            if (id == null || !IdPattern.IsMatch(id))
                throw new InvalidDataException("Use the note ID returned by protect_note.");
            using (var root = new AssistantHandoffMcp.DirectoryLease(project, false, inspectCards: false))
            {
                string directory = Path.Combine(root.Root, ".ai-private");
                if (!Directory.Exists(directory)) throw new InvalidDataException("This project has no protected notes.");
                using (var notes = new AssistantHandoffMcp.DirectoryLease(directory, false, inspectCards: false))
                using (var input = AssistantHandoffMcp.OpenOrdinaryFile(NotePath(notes.Root, id), false))
                using (var reader = new BinaryReader(input))
                {
                    if (input.Length < 1 || input.Length > MaximumCipherBytes)
                        throw new InvalidDataException("This protected note is invalid.");
                    byte[] cipher = reader.ReadBytes((int)input.Length);
                    try
                    {
                        byte[] plain = ProtectedData.Unprotect(cipher, Entropy(root.Root, id), DataProtectionScope.CurrentUser);
                        try
                        {
                            string text = Utf8.GetString(plain);
                            if (String.IsNullOrWhiteSpace(text) || text.Length > TextLimit)
                                throw new InvalidDataException("This protected note is invalid.");
                            return text;
                        }
                        finally { Array.Clear(plain, 0, plain.Length); }
                    }
                    catch (CryptographicException)
                    {
                        throw new InvalidDataException("Windows could not unlock this note in this project and account.");
                    }
                }
            }
        }

        private static string NotePath(string directory, string id)
        {
            return Path.Combine(directory, id + ".protected");
        }

        private static byte[] Entropy(string project, string id)
        {
            return Utf8.GetBytes("Local AI protected note v1\n" + project.ToUpperInvariant() + "\n" + id);
        }
    }
}
