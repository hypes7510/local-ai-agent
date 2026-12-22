using System;
using System.Globalization;
using System.Speech.Recognition;
using System.Threading;

namespace LocalAIChat
{
    public interface IChatDictation : IDisposable
    {
        void Start();
        void Stop();
    }

    // Windows desktop speech recognition only. Constructing this object does not
    // open a microphone. UI callbacks must marshal with BeginInvoke, not Invoke.
    public sealed class SpeechDictation : IChatDictation
    {
        private readonly object stateLock = new object();
        private readonly object callbackLock = new object();
        private readonly Action<string> textCallback;
        private readonly Action<string> stoppedCallback;
        private Session current;
        private long generation;
        private bool disposed;

        private sealed class Session
        {
            internal long Generation;
            internal SpeechRecognitionEngine Engine;
            internal EventHandler<SpeechRecognizedEventArgs> Recognized;
            internal EventHandler<RecognizeCompletedEventArgs> Completed;
            internal bool Stopping;
        }

        public SpeechDictation(Action<string> text, Action<string> stopped)
        {
            if (text == null) throw new ArgumentNullException("text");
            if (stopped == null) throw new ArgumentNullException("stopped");
            textCallback = text;
            stoppedCallback = stopped;
        }

        public void Start()
        {
            Session session;
            string error = null;
            lock (stateLock)
            {
                if (disposed) throw new ObjectDisposedException("SpeechDictation");
                if (current != null) return;
                session = new Session { Generation = ++generation };
                current = session;
                try
                {
                    RecognizerInfo chosen = null;
                    foreach (RecognizerInfo info in SpeechRecognitionEngine.InstalledRecognizers())
                    {
                        if (chosen == null) chosen = info;
                        if (info.Culture.Equals(CultureInfo.CurrentUICulture))
                        {
                            chosen = info;
                            break;
                        }
                        if (info.Culture.Name == "en-US") chosen = info;
                    }
                    if (chosen == null)
                        throw new InvalidOperationException("No Windows desktop speech recognizer is installed.");

                    session.Engine = new SpeechRecognitionEngine(chosen);
                    session.Engine.LoadGrammar(new DictationGrammar());
                    session.Recognized = delegate(object sender, SpeechRecognizedEventArgs args)
                    {
                        if (args.Result != null && !String.IsNullOrWhiteSpace(args.Result.Text))
                            DeliverText(session, args.Result.Text);
                    };
                    session.Completed = delegate(object sender, RecognizeCompletedEventArgs args)
                    {
                        Finish(session, args.Error == null ? null : args.Error.Message);
                    };
                    session.Engine.SpeechRecognized += session.Recognized;
                    session.Engine.RecognizeCompleted += session.Completed;
                    // Only the explicit Start call reaches the microphone.
                    session.Engine.SetInputToDefaultAudioDevice();
                    session.Engine.RecognizeAsync(RecognizeMode.Multiple);
                }
                catch (Exception exception)
                {
                    error = exception.Message;
                    current = null;
                    Detach(session);
                }
            }
            if (error != null)
            {
                Release(session);
                DeliverStopped(session, error);
            }
        }

        public void Stop()
        {
            Session failed = null;
            string error = null;
            lock (stateLock)
            {
                if (disposed || current == null || current.Stopping) return;
                Session session = current;
                session.Stopping = true;
                try
                {
                    // Unlike Cancel, Stop allows the pending utterance to finish.
                    session.Engine.RecognizeAsyncStop();
                }
                catch (Exception exception)
                {
                    if (current == session)
                    {
                        failed = session;
                        current = null;
                        error = exception.Message;
                        Detach(failed);
                    }
                }
            }
            if (failed != null)
            {
                Release(failed);
                DeliverStopped(failed, error);
            }
        }

        private void DeliverText(Session session, string text)
        {
            lock (callbackLock)
            {
                lock (stateLock)
                {
                    if (disposed || current != session) return;
                }
                try { textCallback(text); }
                catch { /* A consumer callback must not crash the recognizer thread. */ }
            }
        }

        private void DeliverStopped(Session session, string error)
        {
            lock (callbackLock)
            {
                lock (stateLock)
                {
                    if (disposed || generation != session.Generation) return;
                }
                try { stoppedCallback(error); }
                catch { /* A closing UI can reject a queued notification. */ }
            }
        }

        private void Finish(Session session, string error)
        {
            lock (stateLock)
            {
                if (disposed || current != session) return;
                current = null;
                Detach(session);
            }
            // Dispose away from the engine's own completion/event dispatcher.
            ThreadPool.QueueUserWorkItem(delegate
            {
                Release(session);
                DeliverStopped(session, error);
            });
        }

        private static void Detach(Session session)
        {
            if (session.Engine == null) return;
            if (session.Recognized != null)
                session.Engine.SpeechRecognized -= session.Recognized;
            if (session.Completed != null)
                session.Engine.RecognizeCompleted -= session.Completed;
        }

        private static void Release(Session session)
        {
            if (session == null || session.Engine == null) return;
            try { session.Engine.RecognizeAsyncCancel(); } catch { }
            try { session.Engine.SetInputToNull(); } catch { }
            try { session.Engine.Dispose(); } catch { }
        }

        public void Dispose()
        {
            Session session;
            lock (callbackLock)
            {
                lock (stateLock)
                {
                    if (disposed) return;
                    disposed = true;
                    ++generation;
                    session = current;
                    current = null;
                    if (session != null) Detach(session);
                }
            }
            Release(session);
        }
    }
}
