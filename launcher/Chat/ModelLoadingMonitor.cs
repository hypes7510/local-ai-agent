using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal enum ModelLoadingState { Unavailable, NoServer, Loading, Ready }

    internal sealed class ModelLoadingSample
    {
        public ModelLoadingState State;
        public string ModelName;
        public int? ProcessId;
        public long? ModelBytes, ReadBytes, ProcessWorkingSetBytes, SystemTotalBytes, SystemAvailableBytes;
        public double? EstimatedPercent;
        public bool IsEstimate { get { return State != ModelLoadingState.Ready && EstimatedPercent.HasValue; } }
    }

    // Call off the UI thread. There is no timer, worker lifetime, inference
    // request, or mutable state to transfer when the selected model changes.
    internal sealed class ModelLoadingMonitor
    {
        private readonly string root;
        private const int MaximumJsonCharacters = 2 * 1024 * 1024;
        private static readonly Regex ShardName = new Regex(@"\A(.*)-([0-9]{5})-of-([0-9]{5})\.gguf\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public ModelLoadingMonitor(string root)
        {
            this.root = Path.GetFullPath(root);
        }

        public Task<ModelLoadingSample> ReadAsync(CancellationToken token = default(CancellationToken))
        {
            return Task.Run(() => Read(token), token);
        }

        public ModelLoadingSample Read(CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            var sample = MemorySample();
            try
            {
                var config = ReadJson(Path.Combine(root, "config.json"));
                string model = LocalPath(Text(config, "modelPath"));
                string executable = LocalPath(Text(config, "serverPath"));
                int port = Number(config, "port");
                if (model == null || executable == null || port < 1 || port > 65535) return sample;
                sample.ModelName = Text(config, "modelName");
                sample.ModelBytes = ModelSize(model, token);
                sample.State = ModelLoadingState.NoServer;
                var state = ReadJson(Path.Combine(root, "run", "server.json"));
                if (!SamePath(model, Text(state, "modelPath")) || !SamePath(executable, Text(state, "serverPath"))) return sample;
                int id = Number(state, "pid");
                if (id <= 0) return sample;
                using (var process = Process.GetProcessById(id))
                {
                    if (process.HasExited || !SamePath(executable, process.MainModule.FileName) ||
                        !String.Equals(process.StartTime.ToUniversalTime().ToString("o"), Text(state, "startTimeUtc"), StringComparison.Ordinal)) return sample;
                    token.ThrowIfCancellationRequested();
                    long workingSet = process.WorkingSet64;
                    IoCounters counters;
                    long? readBytes = GetProcessIoCounters(process.Handle, out counters) ? AsLong(counters.ReadTransferCount) : null;
                    bool ready = HasOwnedListener(id, port) && HealthReady(port, token);
                    token.ThrowIfCancellationRequested();
                    // Discard a sample that crossed a selection or process handoff.
                    if (process.HasExited || ConfigurationKey(config) != ConfigurationKey(ReadJson(Path.Combine(root, "config.json"))) ||
                        ServerKey(state) != ServerKey(ReadJson(Path.Combine(root, "run", "server.json")))) return sample;
                    sample.ProcessId = id;
                    sample.ProcessWorkingSetBytes = workingSet;
                    sample.ReadBytes = readBytes;
                    sample.State = ready ? ModelLoadingState.Ready : ModelLoadingState.Loading;
                    if (ready) sample.EstimatedPercent = 100;
                    else if (sample.ModelBytes > 0 && readBytes > 0)
                    {
                        // Process I/O also includes non-model reads, and memory-mapped
                        // page faults need not appear here. This is never proof that
                        // the weights are resident or that a percentage is complete.
                        sample.EstimatedPercent = Math.Min(99, 100.0 * readBytes.Value / sample.ModelBytes.Value);
                    }
                }
            }
            catch (Exception error)
            {
                if (!ExpectedFailure(error)) throw;
            }
            token.ThrowIfCancellationRequested();
            return sample;
        }

        private static ModelLoadingSample MemorySample()
        {
            var sample = new ModelLoadingSample { State = ModelLoadingState.Unavailable };
            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf(typeof(MemoryStatus)) };
            if (GlobalMemoryStatusEx(ref memory))
            {
                sample.SystemTotalBytes = AsLong(memory.TotalPhysical);
                sample.SystemAvailableBytes = AsLong(memory.AvailablePhysical);
            }
            return sample;
        }

        private static long? ModelSize(string primary, CancellationToken token)
        {
            try
            {
                if (!String.Equals(Path.GetExtension(primary), ".gguf", StringComparison.OrdinalIgnoreCase)) return null;
                var shard = ShardName.Match(Path.GetFileName(primary));
                int count = shard.Success ? Int32.Parse(shard.Groups[3].Value, CultureInfo.InvariantCulture) : 1;
                if (count < 1 || count > 4096 || (shard.Success && (Int32.Parse(shard.Groups[2].Value, CultureInfo.InvariantCulture) < 1 ||
                    Int32.Parse(shard.Groups[2].Value, CultureInfo.InvariantCulture) > count))) return null;
                long total = 0;
                for (int index = 1; index <= count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    string file = shard.Success ? Path.Combine(Path.GetDirectoryName(primary), shard.Groups[1].Value + "-" +
                        index.ToString("D5", CultureInfo.InvariantCulture) + "-of-" + count.ToString("D5", CultureInfo.InvariantCulture) + ".gguf") : primary;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new BinaryReader(stream))
                    {
                        if (stream.Length < 24 || reader.ReadUInt32() != 0x46554747U) return null;
                        uint version = reader.ReadUInt32();
                        if (version != 2 && version != 3) return null;
                        total = checked(total + stream.Length);
                    }
                }
                return total;
            }
            catch (Exception error) { if (!ExpectedFailure(error)) throw; return null; }
        }

        private static bool HealthReady(int port, CancellationToken token)
        {
            var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/health");
            request.Method = "GET";
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.Timeout = 700;
            request.ReadWriteTimeout = 700;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (deadline.Token.Register(() => request.Abort()))
            {
                deadline.CancelAfter(700);
                try
                {
                    using (var response = (HttpWebResponse)request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        if (response.StatusCode != HttpStatusCode.OK) return false;
                        var text = new StringBuilder();
                        var buffer = new char[1024];
                        int count;
                        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if (text.Length + count > 8192) return false;
                            text.Append(buffer, 0, count);
                        }
                        return Text(new JavaScriptSerializer().DeserializeObject(text.ToString()) as IDictionary<string, object>, "status") == "ok";
                    }
                }
                catch (WebException error)
                {
                    if (error.Response != null) error.Response.Dispose();
                    token.ThrowIfCancellationRequested();
                    return false;
                }
                catch (Exception error) { if (!ExpectedFailure(error)) throw; return false; }
            }
        }

        private static bool HasOwnedListener(int pid, int port)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
            if (size < 4 || size > 8 * 1024 * 1024) return false;
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                int allocated = size;
                if (GetExtendedTcpTable(table, ref size, false, 2, 3, 0) != 0) return false;
                int rows = Marshal.ReadInt32(table);
                if (rows < 0 || rows > (allocated - 4) / 24) return false;
                for (int index = 0; index < rows; index++)
                {
                    int offset = 4 + index * 24;
                    uint address = unchecked((uint)Marshal.ReadInt32(table, offset + 4));
                    int packedPort = Marshal.ReadInt32(table, offset + 8);
                    int localPort = ((packedPort & 255) << 8) | ((packedPort >> 8) & 255);
                    if ((address == 0 || address == 0x0100007f) && localPort == port && Marshal.ReadInt32(table, offset + 20) == pid) return true;
                }
            }
            finally { Marshal.FreeHGlobal(table); }
            return false;
        }

        private static IDictionary<string, object> ReadJson(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                if (stream.Length > MaximumJsonCharacters) throw new InvalidDataException("Status metadata is too large.");
                return new JavaScriptSerializer { MaxJsonLength = MaximumJsonCharacters }.DeserializeObject(reader.ReadToEnd()) as IDictionary<string, object>;
            }
        }
        private static object Value(IDictionary<string, object> fields, string key) { object value; return fields != null && fields.TryGetValue(key, out value) ? value : null; }
        private static string Text(IDictionary<string, object> fields, string key) { return Value(fields, key) as string; }
        private static int Number(IDictionary<string, object> fields, string key) { object value = Value(fields, key); return value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture); }
        private static string LocalPath(string path) { return String.IsNullOrWhiteSpace(path) || !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]") ? null : Path.GetFullPath(path); }
        private static bool SamePath(string expected, string other) { return String.Equals(expected, LocalPath(other), StringComparison.OrdinalIgnoreCase); }
        private static string ConfigurationKey(IDictionary<string, object> value) { return String.Join("\n", Text(value, "modelName"), Text(value, "modelPath"), Text(value, "serverPath"), Number(value, "port").ToString(CultureInfo.InvariantCulture)); }
        private static string ServerKey(IDictionary<string, object> value) { return String.Join("\n", Text(value, "modelPath"), Text(value, "serverPath"), Text(value, "startTimeUtc"), Number(value, "pid").ToString(CultureInfo.InvariantCulture)); }
        private static long? AsLong(ulong value) { return value <= Int64.MaxValue ? (long?)value : null; }
        private static bool ExpectedFailure(Exception error)
        {
            return error is IOException || error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException ||
                error is Win32Exception || error is NotSupportedException || error is OverflowException || error is FormatException || error is System.Security.SecurityException;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadTransferCount, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool ordered, uint family, int tableClass, uint reserved);
    }
}
