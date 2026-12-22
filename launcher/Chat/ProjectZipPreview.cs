using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Web.Script.Serialization;

internal static class ProjectZipPreview
{
    private const long MaxArchiveBytes = 1024L * 1024 * 1024;
    private const int MaxDirectoryBytes = 8 * 1024 * 1024;
    private const int MaxEntries = 10000;
    private const int MaxEntryName = 512;
    private const int MaxInputBytes = 2 * 1024 * 1024;
    private const int MaxStartLine = 20000;
    private const int MaxTextCharacters = 3000;
    private const int MaxListBytes = 6000;

    internal static string List(Stream archive, string prefix, int offset, int limit)
    {
        prefix = prefix ?? "";
        if ((prefix.Length != 0 && !IsPath(prefix)) || offset < 0 || offset > MaxEntries || limit < 1 || limit > 50)
            throw new InvalidDataException("Use an ordinary ZIP path prefix, an offset from 0 to 10000, and a limit from 1 to 50.");

        var serializer = new JavaScriptSerializer();
        var page = new List<object>();
        int outputBytes = 0;
        int matches = 0;
        int? nextOffset = null;
        using (ZipArchive zip = Open(archive))
        {
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (!IsPath(entry.FullName) || !entry.FullName.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (matches++ < offset)
                    continue;

                var item = new { path = entry.FullName, length = entry.Length };
                outputBytes += Encoding.UTF8.GetByteCount(serializer.Serialize(item)) + 1;
                if (page.Count == limit || outputBytes > MaxListBytes)
                {
                    nextOffset = offset + page.Count;
                    break;
                }
                page.Add(item);
            }
        }
        return serializer.Serialize(new { entries = page, offset = offset, nextOffset = nextOffset, truncated = nextOffset.HasValue });
    }

    internal static string Read(Stream archive, string exactEntry, int startLine, int lineCount)
    {
        if (!IsPath(exactEntry) || exactEntry.EndsWith("/", StringComparison.Ordinal))
            throw new InvalidDataException("Provide an exact ZIP file entry from the archive listing.");
        if (startLine < 1 || startLine > MaxStartLine || lineCount < 1 || lineCount > 80)
            throw new InvalidDataException("Use a starting line from 1 to 20000 and a line count from 1 to 80.");

        using (ZipArchive zip = Open(archive))
        {
            ZipArchiveEntry target = null;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                if (!string.Equals(entry.FullName, exactEntry, StringComparison.Ordinal))
                    continue;
                if (target != null)
                    throw new InvalidDataException("More than one ZIP entry has this exact path.");
                target = entry;
            }
            if (target == null)
                throw new InvalidDataException("That exact ZIP file entry was not found.");

            bool complete = target.Length <= MaxInputBytes;
            int byteCount = (int)Math.Min(target.Length, MaxInputBytes);
            byte[] bytes;
            using (var reader = new BinaryReader(target.Open()))
            {
                bytes = reader.ReadBytes(byteCount);
                if (bytes.Length != byteCount || (complete && reader.BaseStream.ReadByte() != -1))
                    throw new InvalidDataException("The ZIP entry did not match its declared size.");
            }
            return ReadPage(exactEntry, Decode(bytes, complete), complete, startLine, lineCount);
        }
    }

    private static string ReadPage(string entry, string contents, bool complete, int startLine, int requestedLines)
    {
        int position = 0;
        int line = 1;
        int included = 0;
        int? nextLine = null;
        bool clipped = !complete;
        var preview = new StringBuilder();
        while (position < contents.Length && line <= MaxStartLine)
        {
            int lineStart = position;
            while (position < contents.Length && contents[position] != '\r' && contents[position] != '\n')
                position++;
            int length = position - lineStart;
            bool partialLine = !complete && position == contents.Length;
            if (position < contents.Length && contents[position++] == '\r' && position < contents.Length && contents[position] == '\n')
                position++;
            if (line >= startLine)
            {
                string suffix = length > MaxTextCharacters || partialLine ? " [line clipped]" : "";
                int take = Math.Min(length, MaxTextCharacters - suffix.Length);
                if (take > 0 && char.IsHighSurrogate(contents[lineStart + take - 1]))
                    take--;
                int required = take + suffix.Length + (included == 0 ? 0 : 1);
                if (included == requestedLines || preview.Length + required > MaxTextCharacters)
                {
                    nextLine = line;
                    break;
                }
                if (included != 0)
                    preview.Append('\n');
                preview.Append(contents, lineStart, take).Append(suffix);
                clipped |= suffix.Length != 0;
                included++;
            }
            line++;
        }

        return new JavaScriptSerializer().Serialize(new {
            entry = entry, startLine = startLine, lineCount = included, text = preview.ToString(),
            nextLine = nextLine, truncated = clipped || nextLine.HasValue || position < contents.Length
        });
    }

    private static string Decode(byte[] bytes, bool complete)
    {
        Encoding encoding = new UTF8Encoding(false, true);
        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191)
            offset = 3;
        else if (bytes.Length >= 2 && (bytes[0] == 255 && bytes[1] == 254 || bytes[0] == 254 && bytes[1] == 255))
        {
            encoding = new UnicodeEncoding(bytes[0] == 254, false, true);
            offset = 2;
        }

        try
        {
            var characters = new char[encoding.GetMaxCharCount(bytes.Length - offset)];
            int count = encoding.GetDecoder().GetChars(bytes, offset, bytes.Length - offset, characters, 0, complete);
            for (int index = 0; index < count; index++)
            {
                char value = characters[index];
                if (char.IsControl(value) && value != '\t' && value != '\r' && value != '\n')
                    throw new InvalidDataException("The ZIP entry contains binary or unsupported text data.");
            }
            return new string(characters, 0, count);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("The ZIP entry isn't valid UTF-8 or BOM-marked UTF-16 text.");
        }
    }

    private static bool IsPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxEntryName || path[0] == '/')
            return false;
        foreach (char character in path)
        {
            if (character == '\\' || character == ':' || char.IsControl(character) || char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format)
                return false;
        }
        string[] parts = path.Split('/');
        for (int index = 0; index < parts.Length; index++)
        {
            if (parts[index] == "." || parts[index] == ".." || (parts[index].Length == 0 && index != parts.Length - 1))
                return false;
        }
        return true;
    }

    private static ZipArchive Open(Stream archive)
    {
        if (archive == null || !archive.CanRead || !archive.CanSeek || archive.Length < 22 || archive.Length > MaxArchiveBytes)
            throw new InvalidDataException("Use a readable local ZIP up to 1 GiB.");

        // Bound the central directory before ZipArchive loads its entries into memory.
        int tailLength = (int)Math.Min(archive.Length, 65557L);
        archive.Position = archive.Length - tailLength;
        using (var reader = new BinaryReader(archive, Encoding.UTF8, true))
        {
            byte[] tail = reader.ReadBytes(tailLength);
            int end = tail.Length - 4;
            while (end >= 0 && UInt32At(tail, end) != 0x06054b50)
                end--;
            if (end < 0 || end + 22 > tail.Length || UInt16At(tail, end + 20) != tail.Length - end - 22)
                throw new InvalidDataException("The ZIP end record is missing or invalid.");

            int entries = UInt16At(tail, end + 10);
            long directorySize = UInt32At(tail, end + 12);
            long directoryStart = UInt32At(tail, end + 16);
            long directoryEnd = archive.Length - tailLength + end;
            if (UInt16At(tail, end + 4) != 0 || UInt16At(tail, end + 6) != 0 || UInt16At(tail, end + 8) != entries ||
                entries > MaxEntries || directorySize > MaxDirectoryBytes || directoryStart + directorySize != directoryEnd)
                throw new InvalidDataException("Use a single-part ZIP with up to 10000 entries and an 8 MiB directory.");

            archive.Position = directoryStart;
            byte[] header = new byte[46];
            for (int index = 0; index < entries; index++)
            {
                if (directoryEnd - archive.Position < header.Length || reader.Read(header, 0, header.Length) != header.Length || UInt32At(header, 0) != 0x02014b50)
                    throw new InvalidDataException("The ZIP directory is invalid.");
                archive.Position += UInt16At(header, 28) + UInt16At(header, 30) + UInt16At(header, 32);
            }
            if (archive.Position != directoryEnd)
                throw new InvalidDataException("The ZIP directory size or entry count is invalid.");
        }

        archive.Position = 0;
        return new ZipArchive(archive, ZipArchiveMode.Read, true);
    }

    private static int UInt16At(byte[] bytes, int index)
    {
        return bytes[index] | bytes[index + 1] << 8;
    }

    private static uint UInt32At(byte[] bytes, int index)
    {
        return (uint)UInt16At(bytes, index) | (uint)UInt16At(bytes, index + 2) << 16;
    }
}
