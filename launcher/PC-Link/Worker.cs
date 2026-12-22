using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using LocalAIChat;

internal static class Worker
{
    static int Main(string[] args)
    {
        try
        {
            if (args.Length != 4) throw new ArgumentException("Expected worker address, desktop address, model port and certificate thumbprint.");
            IPAddress bind, desktop;
            int modelPort;
            if (!IPAddress.TryParse(args[0], out bind) || !ComputePair.PrivateAddress(bind) ||
                !IPAddress.TryParse(args[1], out desktop) || !ComputePair.PrivateAddress(desktop) ||
                !Int32.TryParse(args[2], out modelPort) || modelPort < 1024 || modelPort > 65535)
                throw new ArgumentException("Choose two private IPv4 addresses and a valid local model port.");
            byte[] purpose = Encoding.UTF8.GetBytes("Local AI Compute Host token v1");
            string tokenPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pair-token.dat");
            byte[] token;
            if (File.Exists(tokenPath))
            {
                var file = new FileInfo(tokenPath);
                if (file.Length > 1024) throw new InvalidDataException("The pairing token file is invalid.");
                token = ProtectedData.Unprotect(File.ReadAllBytes(tokenPath), purpose, DataProtectionScope.CurrentUser);
            }
            else
            {
                token = ComputePair.NewToken();
                using (var file = new FileStream(tokenPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] encrypted = ProtectedData.Protect(token, purpose, DataProtectionScope.CurrentUser);
                    file.Write(encrypted, 0, encrypted.Length);
                }
            }
            using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadOnly);
                var certificates = store.Certificates.Find(X509FindType.FindByThumbprint, args[3], false);
                if (certificates.Count != 1) throw new InvalidOperationException("Compute Host certificate is missing.");
                using (var certificate = certificates[0])
                using (var relay = ComputeRelay.ForWorker(bind, 11438, desktop, modelPort, certificate, token))
                using (var quit = new ManualResetEventSlim())
                {
                    Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs change) { change.Cancel = true; quit.Set(); };
                    Console.WriteLine();
                    Console.WriteLine("Paste this private code into Local AI Chat > Connect on your main PC:");
                    Console.WriteLine(ComputePair.Format(bind, relay.Port, ComputePair.CertHash(certificate), token));
                    Console.WriteLine();
                    Console.WriteLine("Accepting only " + desktop + ". Leave this window open. Ctrl+C stops Compute Host.");
                    quit.Wait();
                }
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
    }
}
