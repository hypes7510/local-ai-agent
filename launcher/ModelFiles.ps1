# Read-only GGUF inspection. Compatible with Windows PowerShell 5.1.
# NonExpertBytes includes the small GGUF headers and alignment padding so that
# TotalBytes equals NonExpertBytes plus the sum of ExpertBytesByLayer.

if (-not ('LocalAI.GgufReaderV1' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LocalAI {
    public sealed class GgufTensorV1 {
        public string Name;
        public long Offset;
        public long Bytes;
    }

    public sealed class GgufFileV1 {
        public string Path;
        public long Length;
        public string Architecture;
        public string DisplayName;
        public int BlockCount;
        public int ExpertCount;
        public int SplitNumber = -1;
        public int SplitCount = -1;
        public long SplitTensorCount = -1;
        public GgufTensorV1[] Tensors;
    }

    public sealed class GgufReaderV1 : IDisposable {
        private const long MaxHeaderBytes = 256L * 1024 * 1024;
        private const ulong MaxArrayElements = 10000000;
        private const ulong MaxStringBytes = 16UL * 1024 * 1024;
        private readonly FileStream stream;
        private readonly BinaryReader reader;
        private readonly long headerLimit;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        private GgufReaderV1(string path) {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                    65536, FileOptions.SequentialScan);
            reader = new BinaryReader(stream, Utf8);
            headerLimit = Math.Min(stream.Length, MaxHeaderBytes);
        }

        public void Dispose() { reader.Dispose(); }

        private void Require(long count) {
            if (count < 0 || stream.Position > headerLimit - count)
                throw new InvalidDataException("Truncated or oversized GGUF header.");
        }
        private uint U32() { Require(4); return reader.ReadUInt32(); }
        private ulong U64() { Require(8); return reader.ReadUInt64(); }

        private string Text(ulong maximum) {
            ulong count = U64();
            if (count > maximum) throw new InvalidDataException("A GGUF string exceeds the inspection limit.");
            Require((long)count);
            byte[] data = reader.ReadBytes((int)count);
            if (data.Length != (int)count) throw new EndOfStreamException("Truncated GGUF string.");
            return Utf8.GetString(data);
        }

        private int ScalarBytes(uint type) {
            switch (type) {
                case 0: case 1: case 7: return 1;
                case 2: case 3: return 2;
                case 4: case 5: case 6: return 4;
                case 10: case 11: case 12: return 8;
                default: throw new InvalidDataException("Unknown GGUF metadata type " + type + ".");
            }
        }

        private void Skip(uint type) {
            if (type == 8) {
                ulong count = U64();
                if (count > MaxStringBytes) throw new InvalidDataException("A GGUF string exceeds the inspection limit.");
                Require((long)count);
                stream.Seek((long)count, SeekOrigin.Current);
                return;
            }
            if (type == 9) {
                uint elementType = U32();
                ulong count = U64();
                if (count > MaxArrayElements) throw new InvalidDataException("A GGUF array exceeds the inspection limit.");
                if (elementType == 9) throw new InvalidDataException("Nested GGUF arrays are not supported.");
                if (elementType == 8) {
                    for (ulong i = 0; i < count; i++) Skip(8);
                } else {
                    long bytes = checked((long)count * ScalarBytes(elementType));
                    Require(bytes);
                    stream.Seek(bytes, SeekOrigin.Current);
                }
                return;
            }
            int size = ScalarBytes(type);
            Require(size);
            stream.Seek(size, SeekOrigin.Current);
        }

        private long Integer(uint type) {
            Require(ScalarBytes(type));
            switch (type) {
                case 0: return reader.ReadByte();
                case 1: return reader.ReadSByte();
                case 2: return reader.ReadUInt16();
                case 3: return reader.ReadInt16();
                case 4: return reader.ReadUInt32();
                case 5: return reader.ReadInt32();
                case 10:
                    ulong unsigned = reader.ReadUInt64();
                    if (unsigned > Int64.MaxValue) throw new InvalidDataException("GGUF integer is too large.");
                    return (long)unsigned;
                case 11: return reader.ReadInt64();
                default: throw new InvalidDataException("Expected an integer GGUF metadata value.");
            }
        }

        private static int Count(long value, string key) {
            if (value < 0 || value > 1000000) throw new InvalidDataException("Invalid GGUF count: " + key + ".");
            return (int)value;
        }

        private GgufFileV1 Parse(string path) {
            if (U32() != 0x46554747) throw new InvalidDataException("The selected file is not a GGUF model.");
            uint version = U32();
            if (version != 2 && version != 3)
                throw new InvalidDataException("Unsupported GGUF version " + version + "; expected version 2 or 3.");
            ulong tensorCount = U64();
            ulong metadataCount = U64();
            if (tensorCount > 200000 || metadataCount > 65536)
                throw new InvalidDataException("Invalid or oversized GGUF tensor/metadata count.");

            var values = new Dictionary<string, long>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var result = new GgufFileV1 { Path = path, Length = stream.Length };
            long alignment = 32;
            for (ulong i = 0; i < metadataCount; i++) {
                string key = Text(4096);
                if (key.Length == 0 || !keys.Add(key)) throw new InvalidDataException("Invalid or duplicate GGUF metadata key.");
                uint type = U32();
                if (key == "general.name" || key == "general.architecture") {
                    if (type != 8) throw new InvalidDataException("Expected text for " + key + ".");
                    string text = Text(1024 * 1024);
                    if (key == "general.name") result.DisplayName = text;
                    else result.Architecture = text;
                } else if (key == "general.alignment" || key == "split.no" || key == "split.count" ||
                           key == "split.tensors.count" || key.EndsWith(".block_count", StringComparison.Ordinal) ||
                           key.EndsWith(".expert_count", StringComparison.Ordinal)) {
                    values.Add(key, Integer(type));
                } else {
                    Skip(type);
                }
            }
            // Standard gguf-split output keeps model metadata in the first
            // shard only. The aggregate reader requires its architecture.
            if (result.Architecture != null &&
                (String.IsNullOrWhiteSpace(result.Architecture) || result.Architecture.Length > 256))
                throw new InvalidDataException("GGUF model architecture is invalid.");
            long numeric;
            if (values.TryGetValue("general.alignment", out numeric)) alignment = numeric;
            if (alignment < 1 || alignment > 1048576 || (alignment & (alignment - 1)) != 0)
                throw new InvalidDataException("Invalid GGUF tensor alignment.");
            if (values.TryGetValue(result.Architecture + ".block_count", out numeric)) result.BlockCount = Count(numeric, "block_count");
            if (values.TryGetValue(result.Architecture + ".expert_count", out numeric)) result.ExpertCount = Count(numeric, "expert_count");
            if (values.TryGetValue("split.no", out numeric)) result.SplitNumber = Count(numeric, "split.no");
            if (values.TryGetValue("split.count", out numeric)) result.SplitCount = Count(numeric, "split.count");
            if (values.TryGetValue("split.tensors.count", out numeric)) {
                if (numeric < 1 || numeric > 200000) throw new InvalidDataException("Invalid split GGUF tensor count.");
                result.SplitTensorCount = numeric;
            }
            // gguf-split --no-tensor-first-split creates a metadata-only first shard.
            if (tensorCount == 0 && !(result.SplitNumber == 0 && result.SplitCount > 1))
                throw new InvalidDataException("GGUF model has no tensors.");

            var tensors = new GgufTensorV1[(int)tensorCount];
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < tensors.Length; i++) {
                string name = Text(4096);
                if (name.Length == 0 || !names.Add(name)) throw new InvalidDataException("Invalid or duplicate GGUF tensor name.");
                uint dimensions = U32();
                if (dimensions < 1 || dimensions > 4) throw new InvalidDataException("Invalid GGUF tensor dimensions.");
                long elements = 1;
                for (uint j = 0; j < dimensions; j++) {
                    ulong dimension = U64();
                    if (dimension < 1 || dimension > Int64.MaxValue) throw new InvalidDataException("Invalid GGUF tensor dimension.");
                    elements = checked(elements * (long)dimension);
                }
                uint tensorType = U32();
                if (tensorType > 1024) throw new InvalidDataException("Invalid GGUF tensor type.");
                ulong offset = U64();
                if (offset > Int64.MaxValue || offset % (ulong)alignment != 0)
                    throw new InvalidDataException("Invalid GGUF tensor offset.");
                tensors[i] = new GgufTensorV1 { Name = name, Offset = (long)offset };
            }
            long dataStart = checked(((stream.Position + alignment - 1) / alignment) * alignment);
            if (dataStart > stream.Length || (tensors.Length > 0 && dataStart == stream.Length))
                throw new InvalidDataException("GGUF tensor data is missing or truncated.");
            long payloadBytes = stream.Length - dataStart;
            Array.Sort(tensors, delegate(GgufTensorV1 a, GgufTensorV1 b) { return a.Offset.CompareTo(b.Offset); });
            for (int i = 0; i < tensors.Length; i++) {
                long end = i + 1 < tensors.Length ? tensors[i + 1].Offset : payloadBytes;
                if (tensors[i].Offset < 0 || tensors[i].Offset >= payloadBytes || end <= tensors[i].Offset || end > payloadBytes)
                    throw new InvalidDataException("Overlapping or out-of-range GGUF tensor offsets.");
                tensors[i].Bytes = end - tensors[i].Offset;
            }
            result.Tensors = tensors;
            return result;
        }

        public static GgufFileV1 Read(string path) {
            using (var parser = new GgufReaderV1(path)) {
                return parser.Parse(path);
            }
        }
    }
}
'@
}

function Get-LocalAIModelInfo {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true, Position = 0)]
        [ValidateNotNullOrEmpty()]
        [string]$Path
    )

    $selected = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($selected.PSIsContainer -or $selected.PSProvider.Name -ne 'FileSystem' -or $selected.Extension -ine '.gguf') {
        throw 'Select a GGUF model file (.gguf).'
    }
    $filePaths = New-Object 'System.Collections.Generic.List[string]'
    $isSplitName = $selected.Name -match '^(?<stem>.+)-(?<part>\d{5})-of-(?<count>\d{5})\.gguf$'
    $shardCount = 1
    if ($isSplitName) {
        $stem = $Matches['stem']
        $part = [int]$Matches['part']
        $shardCount = [int]$Matches['count']
        if ($shardCount -lt 1 -or $shardCount -gt 1024 -or $part -lt 1 -or $part -gt $shardCount) {
            throw 'The split GGUF filename has an invalid part number or part count.'
        }
        for ($index = 1; $index -le $shardCount; $index++) {
            $shardName = '{0}-{1:D5}-of-{2:D5}.gguf' -f $stem, $index, $shardCount
            $shardPath = Join-Path $selected.DirectoryName $shardName
            if (-not (Test-Path -LiteralPath $shardPath -PathType Leaf)) {
                throw "This model is split across $shardCount files. Put every part in the same folder. Missing: $shardName"
            }
            $filePaths.Add((Get-Item -LiteralPath $shardPath -ErrorAction Stop).FullName)
        }
    } else {
        $filePaths.Add($selected.FullName)
    }

    $parts = New-Object 'System.Collections.Generic.List[object]'
    $allTensorNames = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    [long]$totalBytes = 0
    [long]$totalTensors = 0
    $expertBytes = @{}
    $architecture = $null
    $displayName = $null
    $blockCount = 0
    $expertCount = 0

    for ($index = 0; $index -lt $filePaths.Count; $index++) {
        $filePath = $filePaths[$index]
        try { $info = [LocalAI.GgufReaderV1]::Read($filePath) }
        catch { throw "Could not inspect GGUF '$filePath': $($_.Exception.GetBaseException().Message)" }
        # A merged, single-file GGUF may retain split.count = 0.
        $countMismatch = $info.SplitCount -ge 0 -and $info.SplitCount -ne $shardCount
        if ($shardCount -eq 1 -and $info.SplitCount -eq 0) { $countMismatch = $false }
        if ($countMismatch -or
            ($info.SplitNumber -ge 0 -and $info.SplitNumber -ne $index)) {
            throw "The split metadata does not match the model filenames: $filePath"
        }
        if ($index -eq 0) {
            if ([string]::IsNullOrWhiteSpace($info.Architecture)) {
                throw 'The first GGUF file is missing its model architecture.'
            }
            $architecture = $info.Architecture
            $displayName = $info.DisplayName
            $blockCount = $info.BlockCount
            $expertCount = $info.ExpertCount
        } else {
            if ((-not [string]::IsNullOrWhiteSpace($info.Architecture) -and $info.Architecture -cne $architecture) -or
                ($info.BlockCount -gt 0 -and $blockCount -gt 0 -and $info.BlockCount -ne $blockCount) -or
                ($info.ExpertCount -gt 0 -and $expertCount -gt 0 -and $info.ExpertCount -ne $expertCount)) {
                throw 'The selected GGUF parts do not belong to the same model.'
            }
            if ($blockCount -eq 0) { $blockCount = $info.BlockCount }
            if ($expertCount -eq 0) { $expertCount = $info.ExpertCount }
        }
        if ($totalBytes -gt ([long]::MaxValue - $info.Length)) { throw 'The model file sizes are too large.' }
        $totalBytes += $info.Length
        $totalTensors += $info.Tensors.Length
        if ($totalTensors -gt 200000) { throw 'The combined model tensor count exceeds the inspection limit.' }
        foreach ($tensor in $info.Tensors) {
            if (-not $allTensorNames.Add($tensor.Name)) { throw "Duplicate tensor across GGUF parts: $($tensor.Name)" }
            if ($tensor.Name -cmatch '^blk\.(\d+)\.ffn_(?:gate|down|up)_exps(?:\..*)?$') {
                [long]$layerNumber = 0
                if (-not [long]::TryParse($Matches[1], [ref]$layerNumber) -or
                    $layerNumber -gt [int]::MaxValue -or ($blockCount -gt 0 -and $layerNumber -ge $blockCount)) {
                    throw "Invalid expert layer number in tensor $($tensor.Name)."
                }
                $layerKey = [string]$layerNumber
                if (-not $expertBytes.ContainsKey($layerKey)) { $expertBytes[$layerKey] = [long]0 }
                $expertBytes[$layerKey] = [long]($expertBytes[$layerKey] + $tensor.Bytes)
            }
        }
        $parts.Add($info)
    }

    foreach ($info in $parts) {
        if ($info.SplitTensorCount -ge 0 -and $info.SplitTensorCount -ne $totalTensors) {
            throw 'The split GGUF tensor count does not match the available parts.'
        }
    }
    $orderedExperts = [ordered]@{}
    [long]$totalExpertBytes = 0
    foreach ($layerKey in @($expertBytes.Keys | Sort-Object { [long]$_ })) {
        if ($blockCount -gt 0 -and [long]$layerKey -ge $blockCount) {
            throw "Expert layer $layerKey is outside the model's layer count."
        }
        $orderedExperts[[string]$layerKey] = [long]$expertBytes[$layerKey]
        $totalExpertBytes += [long]$expertBytes[$layerKey]
    }
    if ([string]::IsNullOrWhiteSpace($displayName)) {
        $displayName = [IO.Path]::GetFileNameWithoutExtension($filePaths[0]) -replace '-\d{5}-of-\d{5}$', ''
    }
    [pscustomobject]@{
        PrimaryPath = $filePaths[0]
        Files = [string[]]$filePaths.ToArray()
        DisplayName = $displayName
        Architecture = $architecture
        BlockCount = [int]$blockCount
        ExpertCount = [int]$expertCount
        TotalBytes = [long]$totalBytes
        ExpertBytesByLayer = $orderedExperts
        NonExpertBytes = [long]($totalBytes - $totalExpertBytes)
    }
}
