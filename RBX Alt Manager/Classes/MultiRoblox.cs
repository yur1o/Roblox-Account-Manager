using System;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    // Multi Roblox: owns the named mutex (and event) Roblox looks for, so more than one client can run.
    // Everything happens on one dedicated thread: a mutex must be released by the thread that owns it, and a busy mutex
    // (a Roblox client already holds it) is simply waited for with 100 ms polls until that client closes, then taken over.
    // Only this process's own handles are ever created, waited on or closed; nothing in a Roblox process is opened or touched.
    public static class MultiRoblox
    {
        public const string Off = "off", Waiting = "waiting", Active = "active";

        private const string MutexName = "ROBLOX_singletonMutex", EventName = "ROBLOX_singletonEvent";

        // Raised from the holder thread whenever the state changes.
        public static event Action<string> Changed;

        private static readonly object Gate = new object();
        private static Thread Holder;
        private static ManualResetEvent StopSignal;
        private static volatile string CurrentState = Off;

        public static string State => CurrentState;

        // Starts holding (true) or releases everything (false). Returns once the state is decided (or released), so callers can read State.
        public static void Set(bool On)
        {
            lock (Gate)
            {
                if (On)
                {
                    if (Holder != null) return;

                    StopSignal = new ManualResetEvent(false);

                    using (ManualResetEvent Decided = new ManualResetEvent(false))
                    {
                        ManualResetEvent Stop = StopSignal;

                        Holder = new Thread(() => Hold(Stop, Decided)) { IsBackground = true, Name = "MultiRoblox" };
                        Holder.Start();
                        Decided.WaitOne(1500); // first answer: Active at once, or Waiting because Roblox holds the mutex
                    }
                }
                else if (Holder != null)
                {
                    StopSignal.Set();
                    Holder.Join(3000);
                    Holder = null;
                    StopSignal.Dispose();
                    StopSignal = null;
                }
            }
        }

        // For app exit: release and close both objects on their owning thread.
        public static void Shutdown() => Set(false);

        private static void Hold(ManualResetEvent Stop, ManualResetEvent Decided)
        {
            Mutex M = null;
            EventWaitHandle E = null;
            bool Owned = false;

            try
            {
                try { E = new EventWaitHandle(false, EventResetMode.ManualReset, EventName); }
                catch (Exception x) { Program.Logger?.Warn($"Multi Roblox: couldn't create the Roblox event: {x.GetType().Name}"); }

                M = new Mutex(true, MutexName, out bool CreatedNew);
                Owned = CreatedNew;

                if (Owned) { Publish(Active); Decide(Decided); }
                else
                {
                    Publish(Waiting);
                    Decide(Decided);

                    while (!Owned)
                    {
                        if (Stop.WaitOne(0)) return;

                        try { Owned = M.WaitOne(100); }
                        catch (AbandonedMutexException) { Owned = true; } // the old owner died without releasing it: we own it now
                    }

                    Publish(Active);
                }

                Stop.WaitOne();
            }
            catch (Exception x) { Program.Logger?.Warn($"Multi Roblox: couldn't claim the Roblox mutex: {x.GetType().Name}"); }
            finally
            {
                try { if (Owned) M.ReleaseMutex(); } catch (ApplicationException) { }

                M?.Close();
                E?.Close();
                CurrentState = Off;

                Decide(Decided);

                Changed?.Invoke(Off);
            }
        }

        private static void Decide(ManualResetEvent Decided)
        {
            try { Decided.Set(); } catch (ObjectDisposedException) { } // the caller stopped waiting
        }

        private static void Publish(string S)
        {
            CurrentState = S;
            Changed?.Invoke(S);
        }
    }
}
