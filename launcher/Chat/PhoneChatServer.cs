using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    public sealed class PhoneChatState
    {
        public string transcript, status, model, conversation, activity, activityHelper;
        public bool canSend, canPause, canResume, busy, approvalPending, truncated;
        public int queueCount;
        public long revision;
    }

    public sealed class PhoneChatAction
    {
        public string action, text, conversation, requestId;
    }

    public sealed class PhoneChatReply
    {
        public bool ok;
        public string message;
    }

    // This listener never binds a LAN address. A separately configured private HTTPS
    // reverse proxy may forward to it, preserving its explicitly allowed Host.
    public sealed class PhoneChatServer : IDisposable
    {
        public const int MaximumTranscriptChars = 240000;
        public const int MaximumTextChars = 16000;
        private const int MaximumHeaderBytes = 16384;
        private const int MaximumBodyBytes = 65536;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly object gate = new object();
        private readonly TcpListener listener;
        private readonly byte[] page;
        private readonly string contentSecurityPolicy;
        private readonly string key;
        private readonly Func<Task<PhoneChatState>> snapshot;
        private readonly Func<PhoneChatAction, Task<PhoneChatReply>> action;
        private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        private readonly Dictionary<string, Replay> replays = new Dictionary<string, Replay>(StringComparer.Ordinal);
        private readonly Queue<long> requests = new Queue<long>();
        private readonly Queue<long> actions = new Queue<long>();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private Task<PhoneChatState> snapshotTask;
        private string publicOrigin, publicAuthority;
        private bool disposed;
        private readonly Task acceptTask;

        private sealed class Replay
        {
            public string Hash;
            public long Created;
            public TaskCompletionSource<PhoneChatReply> Completion;
        }

        private sealed class Request
        {
            public string Method, Path;
            public Dictionary<string, string> Headers;
            public byte[] Body;
        }

        private sealed class HttpError : Exception
        {
            public readonly int Code;
            public HttpError(int code, string message) : base(message) { Code = code; }
        }

        public PhoneChatServer(int port, string page, Func<Task<PhoneChatState>> snapshot,
            Func<PhoneChatAction, Task<PhoneChatReply>> action)
        {
            if (port < 0 || port > 65535) throw new ArgumentOutOfRangeException("port");
            if (page == null || page.Length > 256000) throw new ArgumentException("A bounded static phone page is required.", "page");
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            if (action == null) throw new ArgumentNullException("action");
            page = page.Replace("\r\n", "\n").Replace("\r", "\n");
            this.page = Utf8.GetBytes(page);
            contentSecurityPolicy = PagePolicy(page);
            this.snapshot = snapshot;
            this.action = action;
            var random = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
            key = Convert.ToBase64String(random).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(12);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptTask = Task.Run((Func<Task>)AcceptAsync);
        }

        public int Port { get; private set; }
        public string PairingKey { get { return key; } }
        public string PublicOrigin { get { lock (gate) return publicOrigin; } }

        public void SetPublicOrigin(string origin)
        {
            string authority = null;
            if (origin != null)
            {
                Uri parsed;
                if (origin.Length > 512 || !Uri.TryCreate(origin, UriKind.Absolute, out parsed) ||
                    parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length != 0 ||
                    parsed.AbsolutePath != "/" || parsed.Query.Length != 0 || parsed.Fragment.Length != 0 ||
                    parsed.HostNameType == UriHostNameType.Unknown || parsed.HostNameType == UriHostNameType.IPv6)
                    throw new ArgumentException("Choose one explicit HTTPS origin without a path, credentials, query, or fragment.", "origin");
                authority = parsed.Authority;
                origin = parsed.GetLeftPart(UriPartial.Authority);
            }
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("PhoneChatServer");
                publicOrigin = origin;
                publicAuthority = authority;
            }
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { return; }
                bool accepted;
                lock (gate)
                {
                    accepted = !disposed && clients.Count < 12;
                    if (accepted) clients.Add(client);
                }
                if (!accepted) { client.Close(); continue; }
                client.NoDelay = true;
                // All failures are handled inside ServeAsync; no request or credentials are logged.
                Task worker = ServeAsync(client);
                Observe(worker);
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (var deadline = new Timer(delegate { try { client.Close(); } catch (ObjectDisposedException) { } }, null, 12000, Timeout.Infinite))
            {
                int errorCode = 0;
                string errorMessage = null;
                try
                {
                    try
                    {
                        NetworkStream stream = client.GetStream();
                        Request request = await ReadRequestAsync(stream).ConfigureAwait(false);
                        lock (gate)
                        {
                            if (disposed) return;
                            if (!Permit(requests, 180)) throw new HttpError(429, "Too many requests. Try again shortly.");
                        }
                        string origin = RequestOrigin(request);
                        if (request.Path == "/" && request.Method == "GET")
                        {
                            await WriteAsync(stream, 200, "text/html; charset=utf-8", page, contentSecurityPolicy).ConfigureAwait(false);
                            return;
                        }
                        if (request.Path != "/api/state" && request.Path != "/api/action") throw new HttpError(404, "Not found.");
                        string authorization;
                        if (!request.Headers.TryGetValue("Authorization", out authorization) || !SecureEquals(authorization, "Bearer " + key))
                            throw new HttpError(401, "Pair this browser before using phone chat.");
                        string fetchSite;
                        if (request.Headers.TryGetValue("Sec-Fetch-Site", out fetchSite) && fetchSite != "same-origin" && fetchSite != "none")
                            throw new HttpError(403, "Use phone chat from its own page.");
                        string suppliedOrigin;
                        if (request.Headers.TryGetValue("Origin", out suppliedOrigin) && !String.Equals(suppliedOrigin, origin, StringComparison.OrdinalIgnoreCase))
                            throw new HttpError(403, "The request origin does not match phone chat.");
                        if (request.Path == "/api/state")
                        {
                            if (request.Method != "GET") throw new HttpError(405, "Use GET for chat state.");
                            Task<PhoneChatState> pending;
                            lock (gate)
                            {
                                if (snapshotTask == null || snapshotTask.IsCompleted) snapshotTask = Task.Run(snapshot);
                                pending = snapshotTask;
                            }
                            PhoneChatState state = await WithinAsync(pending).ConfigureAwait(false);
                            if (state == null) throw new HttpError(503, "Chat state is temporarily unavailable.");
                            await JsonAsync(stream, 200, BoundState(state)).ConfigureAwait(false);
                            return;
                        }
                        if (request.Method != "POST") throw new HttpError(405, "Use POST for chat actions.");
                        if (!request.Headers.ContainsKey("Origin")) throw new HttpError(403, "Chat actions require a matching origin.");
                        string contentType;
                        if (!request.Headers.TryGetValue("Content-Type", out contentType) ||
                            (!String.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase) &&
                            !String.Equals(contentType, "application/json; charset=utf-8", StringComparison.OrdinalIgnoreCase)))
                            throw new HttpError(415, "Chat actions require UTF-8 JSON.");
                        PhoneChatAction command = ParseAction(Utf8.GetString(request.Body));
                        Task<PhoneChatReply> reply = QueueAction(command);
                        await JsonAsync(stream, 200, await WithinAsync(reply).ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    catch (HttpError error) { errorCode = error.Code; errorMessage = error.Message; }
                    catch (DecoderFallbackException) { errorCode = 400; errorMessage = "The request is not valid UTF-8."; }
                    catch (IOException) { }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                    catch (Exception) { errorCode = 503; errorMessage = "Phone chat is temporarily unavailable."; }
                    if (errorCode != 0) await TryErrorAsync(client, errorCode, errorMessage).ConfigureAwait(false);
                }
                finally { lock (gate) clients.Remove(client); }
            }
        }

        private string RequestOrigin(Request request)
        {
            string host;
            if (!request.Headers.TryGetValue("Host", out host)) throw new HttpError(400, "A Host header is required.");
            string suffix = ":" + Port.ToString(CultureInfo.InvariantCulture);
            if (String.Equals(host, "127.0.0.1" + suffix, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(host, "localhost" + suffix, StringComparison.OrdinalIgnoreCase)) return "http://" + host;
            lock (gate)
            {
                if (publicAuthority != null && String.Equals(host, publicAuthority, StringComparison.OrdinalIgnoreCase)) return publicOrigin;
            }
            throw new HttpError(403, "This host is not configured for phone chat.");
        }

        private bool Permit(Queue<long> history, int limit)
        {
            long now = clock.ElapsedMilliseconds;
            while (history.Count != 0 && now - history.Peek() >= 60000) history.Dequeue();
            if (history.Count >= limit) return false;
            history.Enqueue(now);
            return true;
        }

        private Task<PhoneChatReply> QueueAction(PhoneChatAction command)
        {
            string hash;
            using (var sha = SHA256.Create())
                hash = Convert.ToBase64String(sha.ComputeHash(Utf8.GetBytes(command.action + "\0" + command.conversation + "\0" + command.text)));
            Replay entry;
            lock (gate)
            {
                if (disposed) throw new HttpError(503, "Phone chat has stopped.");
                if (replays.TryGetValue(command.requestId, out entry))
                {
                    if (!SecureEquals(entry.Hash, hash)) throw new HttpError(409, "This request ID was already used for a different action.");
                    return entry.Completion.Task;
                }
                var expired = new List<string>();
                int pending = 0;
                foreach (var item in replays)
                {
                    if (!item.Value.Completion.Task.IsCompleted) pending++;
                    else if (clock.ElapsedMilliseconds - item.Value.Created >= 15 * 60000) expired.Add(item.Key);
                }
                foreach (string id in expired) replays.Remove(id);
                if (replays.Count >= 512 || pending >= 24 || !Permit(actions, 30))
                    throw new HttpError(429, "Too many chat actions. Try again shortly.");
                entry = new Replay { Hash = hash, Created = clock.ElapsedMilliseconds, Completion = new TaskCompletionSource<PhoneChatReply>() };
                replays.Add(command.requestId, entry);
            }
            Observe(CompleteActionAsync(command, entry));
            return entry.Completion.Task;
        }

        private async Task CompleteActionAsync(PhoneChatAction command, Replay entry)
        {
            PhoneChatReply reply;
            try
            {
                PhoneChatReply result = await Task.Run(delegate { return action(command); }).ConfigureAwait(false);
                reply = result == null ? new PhoneChatReply { ok = false, message = "The chat action did not return a result." } :
                    new PhoneChatReply { ok = result.ok, message = Clip(result.message, 1000, false) };
            }
            catch (Exception) { reply = new PhoneChatReply { ok = false, message = "The chat action could not be completed. Check the desktop chat before retrying." }; }
            entry.Completion.TrySetResult(reply);
        }

        private static async Task<T> WithinAsync<T>(Task<T> pending)
        {
            if (await Task.WhenAny(pending, Task.Delay(8500)).ConfigureAwait(false) != pending)
            {
                Observe(pending);
                throw new HttpError(503, "Chat is still processing. Retry with the same request ID for an action.");
            }
            return await pending.ConfigureAwait(false);
        }

        private static void Observe(Task task)
        {
            task.ContinueWith(delegate(Task failed) { var observed = failed.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        private static PhoneChatState BoundState(PhoneChatState state)
        {
            bool clipped = state.transcript != null && state.transcript.Length > MaximumTranscriptChars;
            return new PhoneChatState
            {
                transcript = Clip(state.transcript, MaximumTranscriptChars, true), status = Clip(state.status, 1000, false),
                model = Clip(state.model, 240, false), conversation = Clip(state.conversation, 128, false),
                activity = Clip(state.activity, 240, false), activityHelper = Clip(state.activityHelper, 150, false),
                canSend = state.canSend, canPause = state.canPause, canResume = state.canResume, busy = state.busy,
                queueCount = Math.Max(0, Math.Min(10000, state.queueCount)), revision = state.revision,
                approvalPending = state.approvalPending, truncated = state.truncated || clipped
            };
        }

        private static string Clip(string value, int maximum, bool tail)
        {
            if (value == null) return "";
            if (value.Length <= maximum) return value;
            int start = tail ? value.Length - maximum : 0;
            int count = maximum;
            if (tail && Char.IsLowSurrogate(value[start])) { start++; count--; }
            if (!tail && Char.IsHighSurrogate(value[count - 1])) count--;
            return value.Substring(start, count);
        }

        private static bool SecureEquals(string left, string right)
        {
            if (left == null || right == null) return false;
            int mismatch = left.Length ^ right.Length;
            int length = Math.Max(left.Length, right.Length);
            for (int i = 0; i < length; i++) mismatch |= (i < left.Length ? left[i] : 0) ^ (i < right.Length ? right[i] : 0);
            return mismatch == 0;
        }

        private static async Task<Request> ReadRequestAsync(NetworkStream stream)
        {
            var buffered = new MemoryStream();
            var buffer = new byte[4096];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read == 0) throw new IOException("The request closed.");
                buffered.Write(buffer, 0, read);
                byte[] bytes = buffered.GetBuffer();
                int length = (int)buffered.Length;
                for (int i = Math.Max(0, length - read - 3); i + 3 < length; i++)
                    if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10) { headerEnd = i + 4; break; }
                if ((headerEnd < 0 && length > MaximumHeaderBytes) || headerEnd > MaximumHeaderBytes)
                    throw new HttpError(431, "Request headers are too large.");
            }
            byte[] all = buffered.GetBuffer();
            for (int i = 0; i < headerEnd; i++)
                if (all[i] != 13 && all[i] != 10 && all[i] != 9 && (all[i] < 32 || all[i] > 126))
                    throw new HttpError(400, "Request headers must use ordinary HTTP text.");
            string[] lines = Encoding.ASCII.GetString(all, 0, headerEnd - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length != 3 || first[2] != "HTTP/1.1" || first[1].Length > 128 || !first[1].StartsWith("/", StringComparison.Ordinal) || first[1].IndexOfAny(new[] { '\r', '\n', '\t', '#' }) >= 0)
                throw new HttpError(400, "Use an ordinary HTTP/1.1 request path.");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (lines.Length > 65) throw new HttpError(431, "Too many headers.");
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) throw new HttpError(400, "Invalid request headers.");
                string name = lines[i].Substring(0, colon), value = lines[i].Substring(colon + 1).Trim(' ', '\t');
                for (int n = 0; n < name.Length; n++)
                    if (!(name[n] >= 'A' && name[n] <= 'Z') && !(name[n] >= 'a' && name[n] <= 'z') && !(name[n] >= '0' && name[n] <= '9') && name[n] != '-')
                        throw new HttpError(400, "Invalid header name.");
                if (value.IndexOfAny(new[] { '\r', '\n' }) >= 0 || headers.ContainsKey(name)) throw new HttpError(400, "Duplicate or folded headers are not accepted.");
                headers.Add(name, value);
            }
            if (headers.ContainsKey("Transfer-Encoding") || headers.ContainsKey("Expect")) throw new HttpError(400, "Streaming request bodies are not accepted.");
            string rawLength;
            int bodyLength = 0;
            if (headers.TryGetValue("Content-Length", out rawLength))
            {
                if (rawLength.Length == 0 || rawLength.Length > 8) throw new HttpError(400, "Invalid content length.");
                for (int i = 0; i < rawLength.Length; i++) if (rawLength[i] < '0' || rawLength[i] > '9') throw new HttpError(400, "Invalid content length.");
                if (!Int32.TryParse(rawLength, NumberStyles.None, CultureInfo.InvariantCulture, out bodyLength) || bodyLength > MaximumBodyBytes) throw new HttpError(413, "The chat request is too large.");
            }
            else if (first[0] == "POST") throw new HttpError(411, "A content length is required.");
            if (first[0] != "POST" && bodyLength != 0) throw new HttpError(400, "This request must not have a body.");
            int already = (int)buffered.Length - headerEnd;
            if (already > bodyLength) throw new HttpError(400, "Pipelined requests are not accepted.");
            var body = new byte[bodyLength];
            Buffer.BlockCopy(all, headerEnd, body, 0, already);
            int position = already;
            while (position < bodyLength)
            {
                int read = await stream.ReadAsync(body, position, bodyLength - position).ConfigureAwait(false);
                if (read == 0) throw new IOException("The request body closed.");
                position += read;
            }
            return new Request { Method = first[0], Path = first[1], Headers = headers, Body = body };
        }

        private static PhoneChatAction ParseAction(string json)
        {
            // Only four string fields are accepted. A small strict parser also rejects
            // duplicate keys, unlike JavaScriptSerializer's general object parser.
            int position = 0;
            Skip(json, ref position);
            Expect(json, ref position, '{');
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            Skip(json, ref position);
            if (position < json.Length && json[position] != '}')
            {
                while (true)
                {
                    string name = JsonString(json, ref position);
                    if (name != "action" && name != "text" && name != "conversation" && name != "requestId") throw new HttpError(400, "Unknown chat action field.");
                    Skip(json, ref position); Expect(json, ref position, ':'); Skip(json, ref position);
                    string value = JsonString(json, ref position);
                    if (fields.ContainsKey(name)) throw new HttpError(400, "Duplicate JSON fields are not accepted.");
                    fields.Add(name, value);
                    Skip(json, ref position);
                    if (position < json.Length && json[position] == ',') { position++; Skip(json, ref position); continue; }
                    break;
                }
            }
            Expect(json, ref position, '}'); Skip(json, ref position);
            if (position != json.Length || !fields.ContainsKey("action") || !fields.ContainsKey("conversation") || !fields.ContainsKey("requestId"))
                throw new HttpError(400, "Provide action, conversation, requestId, and text for a send action.");
            var request = new PhoneChatAction { action = fields["action"], text = fields.ContainsKey("text") ? fields["text"] : "", conversation = fields["conversation"], requestId = fields["requestId"] };
            if (request.action != "send" && request.action != "pause" && request.action != "resume") throw new HttpError(400, "This chat action is not supported.");
            if (request.text.Length > MaximumTextChars || (request.action == "send" ? String.IsNullOrWhiteSpace(request.text) : request.text.Length != 0)) throw new HttpError(400, "Send a bounded message; pause and resume do not take text.");
            if (request.conversation.Length == 0 || request.conversation.Length > 128) throw new HttpError(400, "A conversation ID is required.");
            foreach (char c in request.conversation) if (Char.IsControl(c)) throw new HttpError(400, "Invalid conversation ID.");
            if (request.requestId.Length < 8 || request.requestId.Length > 80) throw new HttpError(400, "A unique request ID is required.");
            foreach (char c in request.requestId)
                if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9') && c != '-' && c != '_') throw new HttpError(400, "Invalid request ID.");
            return request;
        }

        private static void Skip(string text, ref int position)
        {
            while (position < text.Length && (text[position] == ' ' || text[position] == '\t' || text[position] == '\r' || text[position] == '\n')) position++;
        }

        private static void Expect(string text, ref int position, char expected)
        {
            if (position >= text.Length || text[position++] != expected) throw new HttpError(400, "Invalid chat JSON.");
        }

        private static string JsonString(string text, ref int position)
        {
            Expect(text, ref position, '"');
            var result = new StringBuilder();
            bool ended = false;
            while (position < text.Length)
            {
                char c = text[position++];
                if (c == '"') { ended = true; break; }
                if (c < 32) throw new HttpError(400, "Invalid JSON string.");
                if (c == '\\')
                {
                    if (position >= text.Length) throw new HttpError(400, "Invalid JSON escape.");
                    c = text[position++];
                    switch (c)
                    {
                        case '"': case '\\': case '/': break;
                        case 'b': c = '\b'; break;
                        case 'f': c = '\f'; break;
                        case 'n': c = '\n'; break;
                        case 'r': c = '\r'; break;
                        case 't': c = '\t'; break;
                        case 'u':
                            if (position + 4 > text.Length) throw new HttpError(400, "Invalid JSON Unicode escape.");
                            int code = 0;
                            for (int n = 0; n < 4; n++)
                            {
                                char h = text[position++];
                                int value = h >= '0' && h <= '9' ? h - '0' : h >= 'A' && h <= 'F' ? h - 'A' + 10 : h >= 'a' && h <= 'f' ? h - 'a' + 10 : -1;
                                if (value < 0) throw new HttpError(400, "Invalid JSON Unicode escape.");
                                code = code * 16 + value;
                            }
                            c = (char)code;
                            break;
                        default: throw new HttpError(400, "Invalid JSON escape.");
                    }
                }
                result.Append(c);
            }
            if (!ended) throw new HttpError(400, "Unterminated JSON string.");
            string valueText = result.ToString();
            for (int i = 0; i < valueText.Length; i++)
            {
                if (Char.IsHighSurrogate(valueText[i])) { if (++i >= valueText.Length || !Char.IsLowSurrogate(valueText[i])) throw new HttpError(400, "Invalid Unicode text."); }
                else if (Char.IsLowSurrogate(valueText[i])) throw new HttpError(400, "Invalid Unicode text.");
            }
            return valueText;
        }

        private static Task JsonAsync(NetworkStream stream, int code, object value)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 2000000, RecursionLimit = 8 };
            return WriteAsync(stream, code, "application/json; charset=utf-8", Utf8.GetBytes(serializer.Serialize(value)));
        }

        private static async Task TryErrorAsync(TcpClient client, int code, string message)
        {
            try { await JsonAsync(client.GetStream(), code, new PhoneChatReply { ok = false, message = message }).ConfigureAwait(false); }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private static string PagePolicy(string html)
        {
            var policy = new StringBuilder("default-src 'none'; ");
            foreach (string tag in new[] { "script", "style" })
            {
                policy.Append(tag).Append("-src");
                MatchCollection blocks = Regex.Matches(html, "<" + tag + "\\b[^>]*>([\\s\\S]*?)</" + tag + "\\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (blocks.Count > 16) throw new ArgumentException("The phone page has too many inline resource blocks.", "page");
                if (blocks.Count == 0) policy.Append(" 'none'");
                using (var sha = SHA256.Create())
                    foreach (Match block in blocks)
                        policy.Append(" 'sha256-").Append(Convert.ToBase64String(sha.ComputeHash(Utf8.GetBytes(block.Groups[1].Value)))).Append("'");
                policy.Append("; ");
            }
            return policy.Append("connect-src 'self'; img-src 'self' data:; base-uri 'none'; object-src 'none'; frame-ancestors 'none'; form-action 'none'").ToString();
        }

        private static async Task WriteAsync(NetworkStream stream, int code, string type, byte[] body, string policy = null)
        {
            string reason = code == 200 ? "OK" : code == 400 ? "Bad Request" : code == 401 ? "Unauthorized" : code == 403 ? "Forbidden" :
                code == 404 ? "Not Found" : code == 405 ? "Method Not Allowed" : code == 409 ? "Conflict" : code == 411 ? "Length Required" :
                code == 413 ? "Content Too Large" : code == 415 ? "Unsupported Media Type" : code == 429 ? "Too Many Requests" :
                code == 431 ? "Request Header Fields Too Large" : "Service Unavailable";
            string headers = "HTTP/1.1 " + code.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\nContent-Type: " + type +
                "\r\nContent-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\nConnection: close\r\nCache-Control: no-store, max-age=0\r\nPragma: no-cache\r\n" +
                "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: no-referrer\r\nPermissions-Policy: camera=(), microphone=(), geolocation=()\r\n" +
                "Content-Security-Policy: " + (policy ?? "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'") + "\r\n" +
                (code == 401 ? "WWW-Authenticate: Bearer\r\n" : "") + (code == 429 ? "Retry-After: 10\r\n" : "") + "\r\n";
            byte[] encoded = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(encoded, 0, encoded.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
        }

        public void Dispose()
        {
            TcpClient[] active;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                active = new TcpClient[clients.Count];
                clients.CopyTo(active);
                clients.Clear();
            }
            listener.Stop();
            foreach (TcpClient client in active) try { client.Close(); } catch (ObjectDisposedException) { }
            Observe(acceptTask);
        }
    }
}
