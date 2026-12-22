using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAIChat
{
    internal sealed class LocalWhisperDictation : IChatDictation
    {
        private const string ExecutableName = "whisper-cli.exe";
        private const string ModelName = "ggml-small.en-q5_1.bin";
        private const int SamplesPerSecond = 16000;
        private const int BytesPerSecond = SamplesPerSecond * sizeof(short);
        private const int MaximumSeconds = 180;
        private const int BufferBytes = 4096;
        private const int HeaderBytes = 44;
        private const uint HeaderDone = 1;
        private const uint StillPlaying = 33;

        private readonly object gate = new object();
        private readonly string root;
        private readonly Action<string> deliverText, deliverStopped;
        private Recording current;
        private bool disposed;

        private sealed class Recording : IDisposable
        {
            public readonly ManualResetEvent Stop = new ManualResetEvent(false);
            public readonly CancellationTokenSource Cancel = new CancellationTokenSource();
            public void Dispose() { Stop.Dispose(); Cancel.Dispose(); }
        }

        public LocalWhisperDictation(string root, Action<string> text, Action<string> stopped)
        {
            if (root == null) throw new ArgumentNullException("root");
            if (text == null) throw new ArgumentNullException("text");
            if (stopped == null) throw new ArgumentNullException("stopped");
            this.root = root;
            deliverText = text;
            deliverStopped = stopped;
        }

        public static bool IsAvailable(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) return false;
            string directory = Path.Combine(root, "Speech");
            return File.Exists(Path.Combine(directory, ExecutableName)) && File.Exists(Path.Combine(directory, ModelName));
        }

        public void Start()
        {
            Recording recording;
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("LocalWhisperDictation");
                if (current != null) return;
                if (!IsAvailable(root)) throw new InvalidOperationException("Local Whisper dictation is unavailable.");
                current = recording = new Recording();
            }
            Task.Run(() => RecordAsync(recording));
        }

        public void Stop()
        {
            lock (gate) { if (current != null) current.Stop.Set(); }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (current != null) current.Cancel.Cancel();
            }
        }

        private async Task RecordAsync(Recording recording)
        {
            string scratch = null;
            string text = null, error = null;
            try
            {
                var token = recording.Cancel.Token;
                token.ThrowIfCancellationRequested();
                scratch = CreateScratch();
                string audio = Path.Combine(scratch, "recording.wav");
                if (Capture(audio, recording)) text = await TranscribeFileAsync(root, audio, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception failure) { error = failure.Message; }
            finally
            {
                ClearScratch(scratch, "recording.wav");
                lock (gate)
                {
                    bool notify = !disposed && current == recording;
                    if (current == recording) current = null;
                    recording.Dispose();
                    if (notify)
                    {
                        if (!String.IsNullOrWhiteSpace(text)) Notify(deliverText, text);
                        Notify(deliverStopped, error);
                    }
                }
            }
        }

        public static async Task<string> TranscribeFileAsync(string root, string waveFile, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!IsAvailable(root)) throw new InvalidOperationException("Local Whisper dictation is unavailable.");
            string audio = Path.GetFullPath(waveFile);
            var input = new FileInfo(audio);
            if (!input.Exists || input.Length < HeaderBytes || input.Length > MaximumSeconds * BytesPerSecond + 4096 ||
                !String.Equals(input.Extension, ".wav", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose a PCM WAV recording of up to three minutes.");
            string speech = Path.GetFullPath(Path.Combine(root, "Speech"));
            string scratch = CreateScratch();
            string output = Path.Combine(scratch, "transcript");
            try
            {
                int threads = Math.Max(1, Math.Min(4, Environment.ProcessorCount / 2));
                var start = new ProcessStartInfo(Path.Combine(speech, ExecutableName),
                    "-ng -nt -np -sns -otxt -l en -t " + threads.ToString(CultureInfo.InvariantCulture) +
                    " -m " + Quote(Path.Combine(speech, ModelName)) + " -f " + Quote(audio) + " -of " + Quote(output))
                {
                    WorkingDirectory = speech, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true
                };
                using (var process = Process.Start(start))
                {
                    if (process == null) throw new InvalidOperationException("Could not start local Whisper.");
                    try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    using (cancellation.Register(() => Terminate(process)))
                    {
                        if (!await Task.Run(() => process.WaitForExit(180000)).ConfigureAwait(false))
                        {
                            Terminate(process);
                            await Task.Run(() => process.WaitForExit(2000)).ConfigureAwait(false);
                            throw new TimeoutException("Local Whisper took too long. Try a shorter recording.");
                        }
                        cancellation.ThrowIfCancellationRequested();
                        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                        if (process.ExitCode != 0)
                            throw new InvalidOperationException("Local Whisper could not transcribe the recording (exit code " + process.ExitCode + ").");
                    }
                }
                string result = output + ".txt";
                if (!File.Exists(result)) return "";
                using (var reader = new StreamReader(result, Encoding.UTF8))
                {
                    char[] buffer = new char[16000];
                    int count = reader.ReadBlock(buffer, 0, buffer.Length);
                    return new string(buffer, 0, count).Trim();
                }
            }
            finally { ClearScratch(scratch, "transcript.txt"); }
        }

        private static bool Capture(string path, Recording recording)
        {
            var cancellation = recording.Cancel.Token;
            if (recording.Stop.WaitOne(0)) return false;
            var format = new WaveFormat
            {
                FormatTag = 1, Channels = 1, Samples = SamplesPerSecond, Bytes = BytesPerSecond,
                BlockAlign = sizeof(short), BitsPerSample = 16
            };
            IntPtr device;
            CheckAudio(waveInOpen(out device, new UIntPtr(UInt32.MaxValue), ref format, IntPtr.Zero, IntPtr.Zero, 0));
            var buffers = new List<AudioBuffer>();
            var queue = new Queue<AudioBuffer>();
            var signal = new WaitHandle[] { recording.Stop, cancellation.WaitHandle };
            int length = 0;
            bool audible = false;
            try
            {
                using (var writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                {
                    WriteWaveHeader(writer, 0);
                    for (int index = 0; index < 4; index++)
                    {
                        var buffer = new AudioBuffer();
                        buffers.Add(buffer);
                        buffer.Prepare(device);
                        buffer.Enqueue(device);
                        queue.Enqueue(buffer);
                    }
                    cancellation.ThrowIfCancellationRequested();
                    CheckAudio(waveInStart(device));
                    var clock = Stopwatch.StartNew();
                    while (WaitHandle.WaitAny(signal, 35) == WaitHandle.WaitTimeout && clock.Elapsed.TotalSeconds < MaximumSeconds)
                        Drain(device, queue, writer, true, ref length, ref audible);
                    CheckAudio(waveInReset(device));
                    cancellation.ThrowIfCancellationRequested();
                    Drain(device, queue, writer, false, ref length, ref audible);
                    writer.BaseStream.Position = 0;
                    WriteWaveHeader(writer, length);
                }
                return audible && length >= BytesPerSecond / 4;
            }
            finally
            {
                waveInReset(device);
                foreach (AudioBuffer buffer in buffers) buffer.Release(device);
                waveInClose(device);
            }
        }

        private static void Drain(IntPtr device, Queue<AudioBuffer> queue, BinaryWriter writer, bool refill, ref int length, ref bool audible)
        {
            int available = queue.Count;
            while (available-- > 0 && queue.Count > 0)
            {
                var buffer = queue.Peek();
                var header = (WaveHeader)Marshal.PtrToStructure(buffer.Header, typeof(WaveHeader));
                if ((header.Flags & HeaderDone) == 0) break;
                queue.Dequeue();
                int bytes = (int)Math.Min(header.BytesRecorded, (uint)Math.Min(BufferBytes, MaximumSeconds * BytesPerSecond - length));
                bytes -= bytes % sizeof(short);
                if (bytes > 0)
                {
                    writer.Write(buffer.Samples, 0, bytes);
                    length += bytes;
                    for (int offset = 0; !audible && offset < bytes; offset += sizeof(short))
                    {
                        int sample = (short)(buffer.Samples[offset] | (buffer.Samples[offset + 1] << 8));
                        audible = Math.Abs(sample) >= 128;
                    }
                }
                if (refill)
                {
                    buffer.Enqueue(device);
                    queue.Enqueue(buffer);
                }
            }
        }

        private static void WriteWaveHeader(BinaryWriter writer, int length)
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(length + HeaderBytes - 8);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((ushort)1);
            writer.Write((ushort)1);
            writer.Write(SamplesPerSecond);
            writer.Write(BytesPerSecond);
            writer.Write((ushort)sizeof(short));
            writer.Write((ushort)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(length);
        }

        private sealed class AudioBuffer
        {
            private static readonly uint Size = (uint)Marshal.SizeOf(typeof(WaveHeader));
            public readonly byte[] Samples = new byte[BufferBytes];
            public readonly IntPtr Header;
            private GCHandle pinned;
            private bool prepared;

            public AudioBuffer()
            {
                Header = Marshal.AllocHGlobal((int)Size);
                try
                {
                    pinned = GCHandle.Alloc(Samples, GCHandleType.Pinned);
                    Marshal.StructureToPtr(new WaveHeader { Data = pinned.AddrOfPinnedObject(), BufferLength = BufferBytes }, Header, false);
                }
                catch
                {
                    if (pinned.IsAllocated) pinned.Free();
                    Marshal.FreeHGlobal(Header);
                    throw;
                }
            }

            public void Prepare(IntPtr device)
            {
                CheckAudio(waveInPrepareHeader(device, Header, Size));
                prepared = true;
            }

            public void Enqueue(IntPtr device) { CheckAudio(waveInAddBuffer(device, Header, Size)); }

            public void Release(IntPtr device)
            {
                if (prepared)
                {
                    uint result;
                    int tries = 0;
                    do
                    {
                        result = waveInUnprepareHeader(device, Header, Size);
                        if (result == StillPlaying) Thread.Sleep(10);
                    } while (result == StillPlaying && ++tries < 20);
                    // If a broken driver still owns the header, freeing it risks native use-after-free.
                    if (result != 0) return;
                }
                pinned.Free();
                Marshal.FreeHGlobal(Header);
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormat
        {
            public ushort FormatTag, Channels;
            public uint Samples, Bytes;
            public ushort BlockAlign, BitsPerSample, ExtraSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            public IntPtr Data;
            public uint BufferLength, BytesRecorded;
            public IntPtr User;
            public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }

        private static void CheckAudio(uint result)
        {
            if (result == 0) return;
            var message = new StringBuilder(256);
            if (waveInGetErrorText(result, message, (uint)message.Capacity) != 0 || message.Length == 0)
                message.Append("Windows audio error ").Append(result).Append('.');
            throw new InvalidOperationException("Could not record from the default microphone. " + message);
        }

        private static string CreateScratch()
        {
            return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LocalAI-Speech-" + Guid.NewGuid().ToString("N"))).FullName;
        }

        private static void ClearScratch(string directory, string file)
        {
            if (directory == null) return;
            try
            {
                File.Delete(Path.Combine(directory, file));
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Quote(string value) { return "\"" + value + "\""; }

        private static void Terminate(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private static void Notify(Action<string> callback, string value)
        {
            try { callback(value); }
            catch { }
        }

        [DllImport("winmm.dll")] private static extern uint waveInOpen(out IntPtr device, UIntPtr id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
        [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, uint size);
        [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, uint size);
        [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, uint size);
        [DllImport("winmm.dll")] private static extern uint waveInStart(IntPtr device);
        [DllImport("winmm.dll")] private static extern uint waveInReset(IntPtr device);
        [DllImport("winmm.dll")] private static extern uint waveInClose(IntPtr device);
        [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern uint waveInGetErrorText(uint code, StringBuilder text, uint chars);
    }
}
