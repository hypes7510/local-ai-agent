using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAIChat
{
    public sealed class ChatProcessResult
    {
        public string Line;
        public string Error;
        public int ExitCode;
    }

    public static class ChatProcessOutput
    {
        private sealed class Capture
        {
            internal readonly object Gate = new object();
            internal readonly StringBuilder Errors = new StringBuilder();
            internal string Line;
            internal volatile bool Closing;
        }

        public static Task<ChatProcessResult> ReadAsync(Process worker, string prefix)
        {
            return ReadCoreAsync(worker, prefix, TimeSpan.FromMinutes(25), CancellationToken.None);
        }

        public static Task<ChatProcessResult> ReadAsync(Process worker, string prefix, CancellationToken cancellation)
        {
            return ReadCoreAsync(worker, prefix, TimeSpan.FromMinutes(25), cancellation);
        }

        // A shorter deadline is used only by isolated fixture tests.
        internal static async Task<ChatProcessResult> ReadCoreAsync(Process worker, string prefix,
            TimeSpan deadline, CancellationToken cancellation)
        {
            if (worker == null) throw new ArgumentNullException("worker");
            if (String.IsNullOrEmpty(prefix)) throw new ArgumentException("An output prefix is required.", "prefix");
            if (deadline <= TimeSpan.Zero) throw new ArgumentOutOfRangeException("deadline");
            var stdout = worker.StandardOutput;
            var stderr = worker.StandardError;
            var capture = new Capture();
            var outputTask = PumpAsync(stdout, prefix, false, capture);
            var errorTask = PumpAsync(stderr, prefix, true, capture);
            var clock = Stopwatch.StartNew();
            try
            {
                // Wait for the owned helper, not EOF: its descendants can keep
                // inherited pipe handles open after that helper has exited.
                while (!worker.HasExited)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (clock.Elapsed >= deadline)
                        throw new TimeoutException("The local model helper did not finish within 25 minutes.");
                    await Task.Delay(75, cancellation).ConfigureAwait(false);
                }
                cancellation.ThrowIfCancellationRequested();
                int exitCode = worker.ExitCode;
                // Give already-written final lines time to reach the capture.
                // Neither stream is required to close for this wait to finish.
                await Task.WhenAny(Task.WhenAll(outputTask, errorTask), Task.Delay(1000)).ConfigureAwait(false);
                lock (capture.Gate)
                {
                    return new ChatProcessResult { Line = capture.Line, Error = capture.Errors.ToString(), ExitCode = exitCode };
                }
            }
            catch (OperationCanceledException)
            {
                KillHelper(worker);
                throw;
            }
            catch (TimeoutException)
            {
                KillHelper(worker);
                throw;
            }
            finally
            {
                capture.Closing = true;
                // Closing our read ends releases pending readers; no descendant
                // process is stopped and no output-drain wait is performed.
                try { stdout.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
                try { stderr.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
            }
        }

        private static async Task PumpAsync(StreamReader reader, string prefix, bool isError, Capture capture)
        {
            char[] buffer = new char[2048];
            var line = new StringBuilder();
            bool overflow = false;
            try
            {
                while (!capture.Closing)
                {
                    int count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (count == 0) break;
                    for (int i = 0; i < count; i++)
                    {
                        char value = buffer[i];
                        if (isError)
                        {
                            lock (capture.Gate)
                            {
                                if (capture.Errors.Length < 32768) capture.Errors.Append(value);
                            }
                            continue;
                        }
                        if (value == '\n')
                        {
                            CaptureLine(line, overflow, prefix, capture);
                            line.Length = 0;
                            overflow = false;
                        }
                        else if (!overflow)
                        {
                            if (line.Length < 262144) line.Append(value);
                            else { overflow = true; line.Length = 0; }
                        }
                    }
                }
                if (!isError && line.Length != 0) CaptureLine(line, overflow, prefix, capture);
            }
            catch (ObjectDisposedException) { }
            catch (IOException error)
            {
                if (!capture.Closing)
                {
                    lock (capture.Gate)
                    {
                        if (capture.Errors.Length < 32000) capture.Errors.AppendLine("Could not read helper output: " + error.Message);
                    }
                }
            }
        }

        private static void CaptureLine(StringBuilder line, bool overflow, string prefix, Capture capture)
        {
            if (overflow) return;
            string value = line.ToString().TrimEnd('\r');
            if (value.StartsWith(prefix, StringComparison.Ordinal))
                lock (capture.Gate) capture.Line = value;
        }

        private static void KillHelper(Process worker)
        {
            try { if (!worker.HasExited) worker.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }
}
