using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace LocalAIChat
{
    internal sealed class ComputePair
    {
        internal IPAddress Address;
        internal int Port;
        internal byte[] Fingerprint, Token;
        internal const string Alias = "Qwen3 4B · Network PC";
        internal const string ApiAlias = "qwen3-4b-worker";
        internal const int ContextLength = 32768;

        internal static bool PrivateAddress(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var a = ip.GetAddressBytes();
            return a[0] == 10 || (a[0] == 192 && a[1] == 168) || (a[0] == 172 && a[1] >= 16 && a[1] <= 31);
        }

        internal static ComputePair Parse(string text)
        {
            Uri uri;
            if (String.IsNullOrWhiteSpace(text) || text.Length > 220 ||
                !Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) || uri.Scheme != "localai" ||
                uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port < 1 || uri.Port > 65535)
                throw new InvalidDataException("Paste the pairing code shown on the model PC.");
            IPAddress ip;
            var path = uri.AbsolutePath.Split('/');
            if (!IPAddress.TryParse(uri.Host, out ip) || !PrivateAddress(ip) || ip.ToString() != uri.Host || path.Length != 3)
                throw new InvalidDataException("Pairing requires the numeric private address printed on the model PC.");
            return new ComputePair { Address = ip, Port = uri.Port, Fingerprint = Decode(path[1]), Token = Decode(path[2]) };
        }

        internal static string Format(IPAddress address, int port, byte[] fingerprint, byte[] token)
        {
            return "localai://" + address + ":" + port + "/" + Encode(fingerprint) + "/" + Encode(token);
        }

        internal static byte[] CertHash(X509Certificate certificate)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(certificate.GetRawCertData());
        }

        internal static byte[] NewToken()
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }

        internal static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int different = 0;
            for (int i = 0; i < a.Length; i++) different |= a[i] ^ b[i];
            return different == 0;
        }

        internal static string Encode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static byte[] Decode(string text)
        {
            if (text.Length != 43) throw new InvalidDataException("The pairing code is incomplete.");
            byte[] bytes = Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + "=");
            if (bytes.Length != 32 || Encode(bytes) != text) throw new InvalidDataException("The pairing code is invalid.");
            return bytes;
        }

        internal string Code { get { return Format(Address, Port, Fingerprint, Token); } }
        internal string Identity { get { return "network-worker\n" + Encode(Fingerprint) + "\n" + ApiAlias; } }
    }

    // The desktop's native chat client sees only a loopback API. Model requests
    // cross the LAN inside pinned TLS; the pairing secret stays inside TLS.
    internal sealed class ComputeRelay : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<TcpClient, Task> handle;
        private readonly object gate = new object();
        private readonly HashSet<TcpClient> connections = new HashSet<TcpClient>();
        private bool disposed;
        internal int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }

        private ComputeRelay(IPAddress address, int port, Func<TcpClient, Task> handler)
        {
            handle = handler;
            listener = new TcpListener(address, port);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start(16);
            Task.Run((Func<Task>)AcceptAsync);
        }

        internal static ComputeRelay ForDesktop(ComputePair pair)
        {
            return new ComputeRelay(IPAddress.Loopback, 0, async local =>
            {
                using (var network = new TcpClient(AddressFamily.InterNetwork))
                {
                    await Deadline(network.ConnectAsync(pair.Address, pair.Port), 6000).ConfigureAwait(false);
                    network.NoDelay = true;
                    using (var tls = new SslStream(network.GetStream(), false, (sender, certificate, chain, errors) =>
                        certificate != null && ComputePair.Same(pair.Fingerprint, ComputePair.CertHash(certificate))))
                    {
                        await Deadline(tls.AuthenticateAsClientAsync(pair.Address.ToString(), new X509CertificateCollection(), SslProtocols.Tls12, false), 6000).ConfigureAwait(false);
                        await tls.WriteAsync(pair.Token, 0, pair.Token.Length).ConfigureAwait(false);
                        byte[] ok = await Deadline(ReadBytes(tls, 1), 6000).ConfigureAwait(false);
                        if (ok[0] == 1) await Bridge(local.GetStream(), tls).ConfigureAwait(false);
                    }
                }
            });
        }

        internal static ComputeRelay ForWorker(IPAddress address, int port, IPAddress allowedClient, int modelPort, X509Certificate2 certificate, byte[] token)
        {
            if (!ComputePair.PrivateAddress(address) || !ComputePair.PrivateAddress(allowedClient) ||
                certificate == null || !certificate.HasPrivateKey || token == null || token.Length != 32)
                throw new ArgumentException("The worker requires two private LAN addresses and a local certificate.");
            return new ComputeRelay(address, port, async incoming =>
            {
                if (!((IPEndPoint)incoming.Client.RemoteEndPoint).Address.Equals(allowedClient)) return;
                using (var tls = new SslStream(incoming.GetStream(), false))
                {
                    await Deadline(tls.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false), 6000).ConfigureAwait(false);
                    byte[] provided = await Deadline(ReadBytes(tls, 32), 6000).ConfigureAwait(false);
                    if (!ComputePair.Same(token, provided)) return;
                    using (var model = new TcpClient(AddressFamily.InterNetwork))
                    {
                        await Deadline(model.ConnectAsync(IPAddress.Loopback, modelPort), 4000).ConfigureAwait(false);
                        model.NoDelay = true;
                        await tls.WriteAsync(new byte[] { 1 }, 0, 1).ConfigureAwait(false);
                        await Bridge(tls, model.GetStream()).ConfigureAwait(false);
                    }
                }
            });
        }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient connection;
                try { connection = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                lock (gate)
                {
                    if (disposed || connections.Count >= 12) { connection.Close(); continue; }
                    connections.Add(connection);
                }
                Observe(HandleAsync(connection));
            }
        }

        private async Task HandleAsync(TcpClient connection)
        {
            try
            {
                connection.NoDelay = true;
                await handle(connection).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (AuthenticationException) { }
            catch (TimeoutException) { }
            catch (InvalidOperationException) { }
            finally
            {
                connection.Close();
                lock (gate) connections.Remove(connection);
            }
        }

        private static async Task Bridge(Stream first, Stream second)
        {
            Task read = first.CopyToAsync(second, 8192), write = second.CopyToAsync(first, 8192);
            Observe(read); Observe(write);
            await Task.WhenAny(read, write).ConfigureAwait(false);
        }

        private static void Observe(Task task)
        {
            task.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private static async Task<byte[]> ReadBytes(Stream stream, int count)
        {
            byte[] data = new byte[count];
            for (int read = 0; read < count;)
            {
                int received = await stream.ReadAsync(data, read, count - read).ConfigureAwait(false);
                if (received == 0) throw new EndOfStreamException();
                read += received;
            }
            return data;
        }

        private static async Task Deadline(Task pending, int milliseconds)
        {
            using (var done = new CancellationTokenSource())
            {
                if (await Task.WhenAny(pending, Task.Delay(milliseconds, done.Token)).ConfigureAwait(false) != pending)
                    throw new TimeoutException("The model PC did not respond.");
                done.Cancel();
                await pending.ConfigureAwait(false);
            }
        }

        private static async Task<T> Deadline<T>(Task<T> pending, int milliseconds)
        {
            await Deadline((Task)pending, milliseconds).ConfigureAwait(false);
            return await pending.ConfigureAwait(false);
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                listener.Stop();
                foreach (TcpClient client in connections) client.Close();
            }
        }
    }
}
