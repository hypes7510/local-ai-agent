using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LocalAIChat
{
    internal sealed class LocalModelHostInfo
    {
        public string Endpoint;
        public string Service;
        public string[] Models;
        public DateTime CheckedUtc;
    }

    // Catalog discovery only. This helper never sends chat, files, credentials,
    // process commands, or requests to a DNS-resolved or public host.
    internal static class LocalModelHost
    {
        private const int ResponseLimit = 128 * 1024;

        internal static Uri ValidateEndpoint(string endpoint)
        {
            Uri parsed;
            if (String.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 2048 ||
                !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
                parsed.UserInfo.Length != 0 || parsed.Query.Length != 0 || parsed.Fragment.Length != 0)
                throw new ArgumentException("Use an HTTP or HTTPS address without credentials, query or fragment.", "endpoint");
            string path = parsed.AbsolutePath.TrimEnd('/');
            if (path != "" && path != "/v1" && path != "/api")
                throw new ArgumentException("Use the host address, optionally ending in /v1 or /api.", "endpoint");
            string host = parsed.Host.Trim('[', ']');
            if (String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) host = "127.0.0.1";
            IPAddress address;
            if (!IPAddress.TryParse(host, out address) || !IsPrivate(address))
                throw new ArgumentException("Use a numeric private LAN address or localhost. Public addresses and DNS hostnames are not allowed.", "endpoint");
            var clean = new UriBuilder(parsed.Scheme, address.ToString(), parsed.Port, "/");
            return clean.Uri;
        }

        private static bool IsPrivate(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            byte[] bytes = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                    (bytes[0] == 192 && bytes[1] == 168);
            // Unique-local IPv6. Link-local addresses are deliberately excluded
            // because their interface scopes and metadata endpoints are ambiguous.
            return address.AddressFamily == AddressFamily.InterNetworkV6 && (bytes[0] & 0xFE) == 0xFC;
        }

        internal static Task<LocalModelHostInfo> CheckAsync(string endpoint)
        {
            return CheckAsync(endpoint, CancellationToken.None);
        }

        internal static async Task<LocalModelHostInfo> CheckAsync(string endpoint, CancellationToken cancellation)
        {
            Uri root = ValidateEndpoint(endpoint);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    // Ollama also implements /v1/models, so check its native
                    // catalog first to distinguish it from a generic server.
                    var tags = await CatalogAsync(new Uri(root, "api/tags"), deadline.Token).ConfigureAwait(false);
                    string[] models = ReadModels(tags, "models", "name", "model");
                    if (models != null) return Info(root, "Ollama", models);
                    var openai = await CatalogAsync(new Uri(root, "v1/models"), deadline.Token).ConfigureAwait(false);
                    models = ReadModels(openai, "data", "id", null);
                    if (models != null) return Info(root, "OpenAI-compatible", models);
                    throw new InvalidOperationException("The host did not return an Ollama or OpenAI-compatible model catalog.");
                }
                catch (OperationCanceledException)
                {
                    if (cancellation.IsCancellationRequested) throw;
                    throw new TimeoutException("The private model host check timed out.");
                }
            }
        }

        private static LocalModelHostInfo Info(Uri endpoint, string service, string[] models)
        {
            return new LocalModelHostInfo { Endpoint = endpoint.AbsoluteUri, Service = service,
                Models = models, CheckedUtc = DateTime.UtcNow };
        }

        private static string[] ReadModels(Dictionary<string, object> catalog, string key, string name, string alternate)
        {
            object raw;
            if (catalog == null || !catalog.TryGetValue(key, out raw)) return null;
            var entries = raw as object[];
            if (entries == null || entries.Length > 256) return null;
            var models = new List<string>();
            foreach (object entry in entries)
            {
                var item = entry as Dictionary<string, object>;
                if (item == null) return null;
                if (!item.TryGetValue(name, out raw) && (alternate == null || !item.TryGetValue(alternate, out raw))) return null;
                string model = raw as string;
                if (String.IsNullOrWhiteSpace(model) || model.Length > 256 || HasControls(model)) return null;
                if (!models.Contains(model)) models.Add(model);
            }
            return models.ToArray();
        }

        private static bool HasControls(string text)
        {
            foreach (char value in text) if (Char.IsControl(value)) return true;
            return false;
        }

        private static async Task<Dictionary<string, object>> CatalogAsync(Uri address, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var request = (HttpWebRequest)WebRequest.Create(address);
            request.Method = "GET";
            request.Proxy = null;
            request.Credentials = null;
            request.UseDefaultCredentials = false;
            request.PreAuthenticate = false;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.Accept = "application/json";
            request.AutomaticDecompression = DecompressionMethods.None;
            request.Timeout = 3500;
            request.ReadWriteTimeout = 3500;
            request.MaximumResponseHeadersLength = 16;
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                attempt.CancelAfter(TimeSpan.FromMilliseconds(3500));
                using (attempt.Token.Register(request.Abort))
                {
                    try
                    {
                        using (var response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false))
                        {
                            int status = (int)response.StatusCode;
                            if (status >= 300 && status < 400) throw new InvalidOperationException("Model catalog redirects are disabled.");
                            if (status != 200) return null;
                            if (response.ContentLength > ResponseLimit) throw new InvalidOperationException("The model catalog exceeds 128 KiB.");
                            if (!String.IsNullOrEmpty(response.ContentEncoding)) return null;
                            using (var stream = response.GetResponseStream())
                            using (var bytes = new MemoryStream())
                            {
                                byte[] buffer = new byte[4096];
                                int count;
                                while ((count = await stream.ReadAsync(buffer, 0, buffer.Length, attempt.Token).ConfigureAwait(false)) != 0)
                                {
                                    if (bytes.Length + count > ResponseLimit) throw new InvalidOperationException("The model catalog exceeds 128 KiB.");
                                    bytes.Write(buffer, 0, count);
                                }
                                try
                                {
                                    string text = new UTF8Encoding(false, true).GetString(bytes.ToArray()).TrimStart('\uFEFF');
                                    return new JavaScriptSerializer { MaxJsonLength = ResponseLimit, RecursionLimit = 16 }.DeserializeObject(text) as Dictionary<string, object>;
                                }
                                catch (ArgumentException) { return null; }
                                catch (InvalidOperationException) { return null; }
                            }
                        }
                    }
                    catch (WebException error)
                    {
                        var response = error.Response as HttpWebResponse;
                        try
                        {
                            if (cancellation.IsCancellationRequested) throw new OperationCanceledException(cancellation);
                            if (response != null && (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden))
                                throw new InvalidOperationException("The model host requires authentication; this check sends no credentials.");
                            if (error.Status == WebExceptionStatus.TrustFailure || error.Status == WebExceptionStatus.SecureChannelFailure)
                                throw new InvalidOperationException("The model host TLS connection could not be verified.");
                            return null;
                        }
                        finally { if (response != null) response.Dispose(); }
                    }
                    catch (IOException)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        return null;
                    }
                    catch (OperationCanceledException)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        return null;
                    }
                }
            }
        }
    }
}
