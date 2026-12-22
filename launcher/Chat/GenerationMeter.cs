using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal sealed class GenerationSample
    {
        public bool Available;
        public bool IsProcessing;
        public bool IsGenerating;
        public double? TokensPerSecond;
        public double? PromptTokensPerSecond;
        public int GeneratedTokens;
        public int PromptTokensProcessed;
        // The slots endpoint does not expose the full input size during prefill.
        public int PromptTokensTotal = -1;
        public string TaskId;
    }

    internal sealed class GenerationMeter : IDisposable
    {
        private sealed class PollingRun
        {
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            public HttpWebRequest Request;
        }

        private sealed class CounterPoint
        {
            public double Seconds;
            public int Generated;
            public int Processed;
        }

        private const int PollMilliseconds = 2000;
        private const int RequestTimeoutMilliseconds = 1500;
        private const int MaximumResponseCharacters = 1024 * 1024;
        private readonly string root;
        private readonly Action<GenerationSample> changed;
        private readonly Func<int> relayPort;
        private readonly int pollInterval;
        private readonly object gate = new object();
        private PollingRun run;
        private bool disposed;

        public GenerationMeter(string root, Action<GenerationSample> changed, Func<int> relayPort = null, int pollInterval = PollMilliseconds)
        {
            if (changed == null) throw new ArgumentNullException("changed");
            this.root = Path.GetFullPath(root);
            this.changed = changed;
            this.relayPort = relayPort;
            this.pollInterval = pollInterval;
        }

        public void Start()
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("GenerationMeter");
                if (run != null) return;
                run = new PollingRun();
                var started = run;
                Task.Run(() => Poll(started));
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                var stopped = run;
                run = null;
                if (stopped == null) return;
                stopped.Cancellation.Cancel();
                if (stopped.Request != null) stopped.Request.Abort();
            }
        }

        private void Poll(PollingRun polling)
        {
            var points = new List<CounterPoint>();
            string previousTask = null;
            double? lastGenerationRate = null;
            bool wasGenerating = false;
            try
            {
                while (!polling.Cancellation.IsCancellationRequested)
                {
                    GenerationSample sample;
                    try { sample = ReadCounters(polling); }
                    catch (WebException) { sample = new GenerationSample(); }
                    catch (IOException) { sample = new GenerationSample(); }
                    catch (UnauthorizedAccessException) { sample = new GenerationSample(); }
                    catch (ArgumentException) { sample = new GenerationSample(); }
                    catch (InvalidOperationException) { sample = new GenerationSample(); }
                    catch (FormatException) { sample = new GenerationSample(); }
                    catch (OverflowException) { sample = new GenerationSample(); }

                    bool reset = !sample.Available || sample.TaskId != previousTask;
                    if (points.Count > 0)
                    {
                        CounterPoint previous = points[points.Count - 1];
                        reset |= sample.GeneratedTokens < previous.Generated || sample.PromptTokensProcessed < previous.Processed;
                    }
                    if (reset)
                    {
                        points.Clear();
                        lastGenerationRate = null;
                        wasGenerating = false;
                    }
                    previousTask = sample.TaskId;
                    if (sample.Available && sample.IsProcessing)
                    {
                        if (sample.IsGenerating && !wasGenerating) points.Clear();
                        double now = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
                        points.Add(new CounterPoint { Seconds = now, Generated = sample.GeneratedTokens, Processed = sample.PromptTokensProcessed });
                        while (points.Count > 2 && now - points[1].Seconds >= 6) points.RemoveAt(0);
                        CounterPoint first = points[0];
                        double elapsed = now - first.Seconds;
                        if (points.Count > 1 && elapsed >= 0.25)
                        {
                            if (sample.IsGenerating)
                            {
                                sample.TokensPerSecond = (sample.GeneratedTokens - first.Generated) / elapsed;
                                lastGenerationRate = sample.TokensPerSecond;
                            }
                            else sample.PromptTokensPerSecond = (sample.PromptTokensProcessed - first.Processed) / elapsed;
                        }
                    }
                    else if (sample.Available) sample.TokensPerSecond = lastGenerationRate;
                    wasGenerating = sample.IsGenerating;
                    lock (gate)
                    {
                        if (run != polling || disposed || polling.Cancellation.IsCancellationRequested) break;
                        try { changed(sample); }
                        catch (ObjectDisposedException) { }
                        catch (InvalidOperationException) { }
                    }
                    if (polling.Cancellation.Token.WaitHandle.WaitOne(pollInterval)) break;
                }
            }
            finally
            {
                lock (gate)
                {
                    if (run == polling) run = null;
                    polling.Cancellation.Dispose();
                }
            }
        }

        private GenerationSample ReadCounters(PollingRun polling)
        {
            var parser = new JavaScriptSerializer { MaxJsonLength = MaximumResponseCharacters };
            int port = relayPort == null ? 0 : relayPort();
            bool remote = port > 0;
            if (port < 0) return new GenerationSample();
            if (port == 0)
                port = Number(parser.DeserializeObject(File.ReadAllText(Path.Combine(root, "config.json"))) as IDictionary<string, object>, "port", -1);
            if (port < 1 || port > 65535) return new GenerationSample();
            // This address is always loopback. It never comes from model text,
            // tool output, request headers, or a remote URL in configuration.
            string address = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/slots";
            var request = (HttpWebRequest)WebRequest.Create(address);
            request.Method = "GET";
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.Timeout = RequestTimeoutMilliseconds;
            request.ReadWriteTimeout = RequestTimeoutMilliseconds;
            lock (gate)
            {
                if (run != polling || polling.Cancellation.IsCancellationRequested) return new GenerationSample();
                polling.Request = request;
            }
            object[] slots;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var text = new StringBuilder();
                    var buffer = new char[2048];
                    int count;
                    while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (text.Length + count > MaximumResponseCharacters) throw new InvalidDataException("The local status response was too large.");
                        text.Append(buffer, 0, count);
                    }
                    slots = parser.DeserializeObject(text.ToString()) as object[];
                }
            }
            finally { lock (gate) if (polling.Request == request) polling.Request = null; }
            if (slots == null || slots.Length == 0) return new GenerationSample { Available = true };
            var records = slots.OfType<IDictionary<string, object>>().ToArray();
            var slot = records.FirstOrDefault(item => Flag(item, "is_processing")) ?? records.FirstOrDefault();
            if (slot == null) return new GenerationSample { Available = true };
            var tokenRecords = Value(slot, "next_token") as object[];
            var nextToken = tokenRecords == null ? null : tokenRecords.OfType<IDictionary<string, object>>().FirstOrDefault();
            int decoded = Number(nextToken, "n_decoded", 0);
            int processed = Number(slot, "n_prompt_tokens_processed", 0);
            int cached = Number(slot, "n_prompt_tokens_cache", 0);
            bool busy = Flag(slot, "is_processing");
            string serverIdentity = "paired";
            if (!remote)
            {
                var server = parser.DeserializeObject(File.ReadAllText(Path.Combine(root, "run", "server.json"))) as IDictionary<string, object>;
                serverIdentity = Convert.ToString(Value(server, "pid"), CultureInfo.InvariantCulture) + "\n" +
                    Convert.ToString(Value(server, "startTimeUtc"), CultureInfo.InvariantCulture);
            }
            return new GenerationSample
            {
                Available = true,
                IsProcessing = busy,
                IsGenerating = busy && decoded > 0,
                GeneratedTokens = decoded,
                PromptTokensProcessed = processed,
                PromptTokensTotal = decoded > 0 ? processed + cached : -1,
                TaskId = address + "\n" + serverIdentity + "\n" + Number(slot, "id", -1).ToString(CultureInfo.InvariantCulture) +
                    ":" + Number(slot, "id_task", -1).ToString(CultureInfo.InvariantCulture)
            };
        }

        private static object Value(IDictionary<string, object> fields, string name)
        {
            object result;
            return fields != null && fields.TryGetValue(name, out result) ? result : null;
        }

        private static int Number(IDictionary<string, object> fields, string name, int missing)
        {
            object value = Value(fields, name);
            return value == null ? missing : Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }

        private static bool Flag(IDictionary<string, object> fields, string name)
        {
            object value = Value(fields, name);
            return value is bool && (bool)value;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                Stop();
                disposed = true;
            }
        }
    }
}
