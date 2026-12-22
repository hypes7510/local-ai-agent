using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace LocalAIChat
{
    // This is a narrow approval convenience. The native client's restricted
    // working-directory scope and all other permission checks remain enabled.
    internal sealed class ChatFolderPermissions
    {
        private readonly string folder;
        private readonly bool allowReads, allowEdits;
        private static readonly Regex DeviceName = new Regex(
            @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$)(?:\..*)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly HashSet<string> NonTextReads = new HashSet<string>(new[]
            { ".pdf", ".ipynb", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" }, StringComparer.OrdinalIgnoreCase);

        public ChatFolderPermissions(string folder, bool allowReads = false, bool allowEdits = false)
        {
            this.folder = folder;
            this.allowReads = allowReads;
            this.allowEdits = allowEdits;
        }

        public bool TryPrepareAutomaticApproval(string tool, IDictionary<string, object> input, IEnumerable<string> attachments = null)
        {
            if (input == null) return false;
            if (tool == "Glob" || tool == "Grep") return allowReads && CanSearch(tool, input, attachments);
            bool reading = tool == "Read";
            if ((reading ? !allowReads : !allowEdits) ||
                (!reading && tool != "Write" && tool != "Edit")) return false;
            object value;
            if (!input.TryGetValue("file_path", out value) || !(value is string)) return false;
            string[] allowed = reading ? new[] { "file_path", "offset", "limit", "pages" } :
                tool == "Write" ? new[] { "file_path", "content" } :
                new[] { "file_path", "old_string", "new_string", "replace_all" };
            if (input.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal))) return false;
            if (reading)
            {
                if (!OptionalPositiveInteger(input, "offset") || !OptionalPositiveInteger(input, "limit")) return false;
                if (input.TryGetValue("pages", out value) && (!(value is string) ||
                    !Regex.IsMatch((string)value, @"\A[1-9][0-9]*(?:-[1-9][0-9]*)?\z"))) return false;
            }
            else if (tool == "Write")
            {
                if (!input.TryGetValue("content", out value) || !(value is string)) return false;
            }
            else
            {
                if (!input.TryGetValue("old_string", out value) || !(value is string) || ((string)value).Length == 0 ||
                    !input.TryGetValue("new_string", out value) || !(value is string)) return false;
                if (input.TryGetValue("replace_all", out value) && !(value is bool)) return false;
            }
            string requested = (string)input["file_path"];
            string target = reading ? SearchPath(requested, attachments, false) : ResolveProjectPath(requested);
            if (target == null || (!reading && !IsOrdinaryPathInside(folder, target, false, tool == "Write", true, false))) return false;
            input["file_path"] = target;
            if (reading && !input.ContainsKey("limit") && !input.ContainsKey("pages") && !NonTextReads.Contains(Path.GetExtension(target)))
                input["limit"] = 80;
            return true;
        }

        private bool CanSearch(string tool, IDictionary<string, object> input, IEnumerable<string> attachments)
        {
            bool glob = tool == "Glob";
            string[] fields = glob ? new[] { "path", "pattern" } : new[] { "path", "pattern", "glob", "type",
                "output_mode", "-i", "-o", "-n", "-A", "-B", "-C", "context", "head_limit", "offset", "multiline" };
            object value;
            if (input.Keys.Any(key => !fields.Contains(key, StringComparer.Ordinal)) ||
                !input.TryGetValue("pattern", out value) || !(value is string) || ((string)value).IndexOf('\0') >= 0) return false;
            if (glob && !IsRelativePattern((string)value)) return false;
            if (input.TryGetValue("glob", out value) && (!(value is string) || !IsRelativePattern((string)value))) return false;
            string path = folder;
            if (input.TryGetValue("path", out value))
            {
                path = value as string;
                if (String.IsNullOrWhiteSpace(path)) return false;
            }
            string target = SearchPath(path, attachments, true);
            if (target == null) return false;
            input["path"] = target;
            if (!glob && !input.ContainsKey("head_limit")) input["head_limit"] = 60;
            return true;
        }

        private static bool IsRelativePattern(string pattern)
        {
            return !String.IsNullOrEmpty(pattern) && !Path.IsPathRooted(pattern) && pattern.IndexOf(':') < 0 &&
                !pattern.Contains("..") && !pattern.Any(character => character < 32);
        }

        public string SearchPath(string requested, IEnumerable<string> attachments, bool allowDirectories = true)
        {
            if (!allowReads) return null;
            string value = ResolveProjectPath(requested, true);
            if (value == null) return null;
            try
            {
                bool directory = Directory.Exists(value);
                if (directory && !allowDirectories) return null;
                if (IsOrdinaryPathInside(folder, value, directory, false, false, true)) return value;
                foreach (string attachment in attachments ?? new string[0])
                {
                    if (Directory.Exists(attachment))
                    {
                        if (IsOrdinaryPathInside(attachment, value, directory, false, false, true)) return value;
                    }
                    else if (!directory && String.Equals(attachment, value, StringComparison.OrdinalIgnoreCase) &&
                        IsOrdinaryPathInside(Path.GetDirectoryName(value), value, false, false, false, true)) return value;
                }
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return null;
        }

        private string ResolveProjectPath(string requested, bool allowTrailingSeparator = false)
        {
            if (String.IsNullOrWhiteSpace(requested)) return null;
            try
            {
                // Preserve path components until OrdinaryPath can reject aliases and traversal.
                string value = requested.Replace('/', '\\');
                if (allowTrailingSeparator && value.Length > 3) value = value.TrimEnd('\\');
                if (value == ".") value = folder;
                else if (!Path.IsPathRooted(value))
                {
                    if (value.StartsWith(".\\", StringComparison.Ordinal)) value = value.Substring(2);
                    if (value.Length == 0 || Path.IsPathRooted(value)) return null;
                    value = Path.Combine(folder, value);
                }
                string normalized;
                if (OrdinaryPath(value, out normalized)) return normalized;
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            return null;
        }

        private static bool OptionalPositiveInteger(IDictionary<string, object> input, string key)
        {
            object value;
            if (!input.TryGetValue(key, out value)) return true;
            if (!(value is int) && !(value is long) && !(value is short) && !(value is byte)) return false;
            return Convert.ToInt64(value) > 0;
        }

        private static bool IsOrdinaryPathInside(string scope, string requested, bool directory, bool mayCreate, bool writing, bool includeScope)
        {
            try
            {
                string boundary, target;
                if (!OrdinaryPath(scope, out boundary) || boundary.Length <= 3 || !OrdinaryPath(requested, out target)) return false;
                string prefix = boundary.TrimEnd('\\') + "\\";
                if (!(includeScope && target.Equals(boundary, StringComparison.OrdinalIgnoreCase)) &&
                    (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || target.Length <= prefix.Length)) return false;
                string drive = Path.GetPathRoot(target);
                if (new DriveInfo(drive).DriveType != DriveType.Fixed || !Directory.Exists(boundary)) return false;
                string[] parts = target.Substring(drive.Length).Split('\\');
                string path = drive;
                for (int i = 0; i < parts.Length; i++)
                {
                    path = Path.Combine(path, parts[i]);
                    bool leaf = i == parts.Length - 1;
                    bool missing;
                    if (!InspectExisting(path, !leaf || directory, writing && leaf, out missing))
                        return leaf && mayCreate && missing && InspectExisting(Path.GetDirectoryName(path), true, false);
                }
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
            catch (System.Security.SecurityException) { return false; }
        }

        private static bool OrdinaryPath(string input, out string normalized)
        {
            normalized = null;
            if (String.IsNullOrEmpty(input) || input.Length > 240 || input.Length < 3 ||
                !Char.IsLetter(input[0]) || input[1] != ':' || (input[2] != '\\' && input[2] != '/')) return false;
            string path = input.Replace('/', '\\');
            // Reject aliases and alternate streams rather than guessing their target.
            if (path.IndexOf(':', 2) >= 0 || path.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|', '\0' }) >= 0 ||
                path.Any(character => character < 32)) return false;
            string remainder = path.Substring(3);
            if (remainder.Length > 0 && remainder.Split('\\').Any(part => part.Length == 0 || part == "." || part == ".." ||
                part.EndsWith(" ", StringComparison.Ordinal) || part.EndsWith(".", StringComparison.Ordinal) || DeviceName.IsMatch(part))) return false;
            normalized = Path.GetFullPath(path);
            return String.Equals(path, normalized, StringComparison.OrdinalIgnoreCase);
        }

        private static bool InspectExisting(string path, bool directory, bool writing)
        {
            bool missing;
            return InspectExisting(path, directory, writing, out missing);
        }

        private static bool InspectExisting(string path, bool directory, bool writing, out bool missing)
        {
            missing = false;
            using (SafeFileHandle handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    missing = Marshal.GetLastWin32Error() == 2;
                    return false;
                }
                FileInformation information;
                if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out information) ||
                    (information.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0 ||
                    ((information.Attributes & (uint)FileAttributes.Directory) != 0) != directory ||
                    (writing && (information.Attributes & (uint)FileAttributes.ReadOnly) != 0) ||
                    (!directory && information.Links != 1)) return false;
                var finalPath = new StringBuilder(512);
                uint size = GetFinalPathNameByHandle(handle, finalPath, finalPath.Capacity, 0);
                if (size == 0 || size >= finalPath.Capacity) return false;
                string actual = finalPath.ToString();
                if (!actual.StartsWith(@"\\?\", StringComparison.Ordinal)) return false;
                return String.Equals(actual.Substring(4).TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint sharing, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int size, uint flags);
    }
}
