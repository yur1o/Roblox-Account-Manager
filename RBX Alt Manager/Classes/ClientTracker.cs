using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // Knows which Roblox clients are running and which account each one belongs to, what they cost, what the logs say about them, and (only when the user turned it on)
    // brings a client back after a crash or a disconnect. All rules are in ClientLogic; this class gathers facts and carries out what ClientLogic decides.
    //
    // Read-only by design: processes are opened with PROCESS_QUERY_LIMITED_INFORMATION only (times, memory, exit state). Nothing is injected, no memory or handle of
    // another process is read or changed, and the Roblox logs are only read. The one action on a client is closing it, and only for an enabled auto-rejoin (same
    // way "close the last process" already works). Polling runs every 2 s and only while a client exists, a launch just happened, or a recovery is waiting.
    public static class ClientTracker
    {
        public const string ProcessName = "RobloxPlayerBeta";
        public const int PollMs = 2000, ActiveAfterLaunchSeconds = 180, MaxLogBytesPerRead = 256 * 1024;

        public enum LogState { None, Joined, Disconnected, Clean }

        public class Client
        {
            public int Pid;
            public DateTime StartUtc;
            public long UserId;                        // 0 = unknown (orphan)
            public ClientLogic.BindKind Bind;
            public bool Manual, Closing, Hung;
            public double Cpu;
            public long WorkingSet;
            public long LastCpu100ns;
            public DateTime LastSampleUtc;
            public string Window = "none";             // none | visible | hidden | minimized
            public string LogPath;
            public long LogOffset;
            public bool LogSkipPartial;
            public int LogReads;

            public long PlaceId;
            public string JobId;
            public int Code;
            public LogState State;
            public DateTime DisconnectedAt, HandledAt;
            public string Key => Pid + ":" + StartUtc.Ticks;
        }

        public class Target { public long Place; public string Job; public bool Follow, Vip; }
        public class Exit { public long UserId; public ClientLogic.ExitKind Kind; public DateTime AtUtc; public double Lifetime; public int Code; public string Note; public long Place; public string Job; } // Place/Job: where the log said it was
        public class Pending { public long UserId; public string Kind; public DateTime DueUtc; public int Code; public bool SameServer, Running, ClientGone, Manual; } // Manual: the user asked (RejoinByUser)

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Client> Clients = new Dictionary<string, Client>();
        private static readonly HashSet<string> Ignored = new HashSet<string>();
        private static readonly List<ClientLogic.Intent> Intents = new List<ClientLogic.Intent>();
        private static readonly Dictionary<long, Target> Targets = new Dictionary<long, Target>();
        private static readonly Dictionary<long, DateTime> LaunchAt = new Dictionary<long, DateTime>();
        private static readonly Dictionary<long, Exit> LastExit = new Dictionary<long, Exit>();
        private static readonly Dictionary<long, Pending> PendingActs = new Dictionary<long, Pending>();
        private static readonly Dictionary<long, List<DateTime>> RelaunchTimes = new Dictionary<long, List<DateTime>>(), RejoinTimes = new Dictionary<long, List<DateTime>>();

        private static Timer Poller;
        private static DateTime ActiveUntilUtc, LastTickUtc, LastLogListUtc;
        private static int Busy;
        private static bool Started;
        private static string LastJson = "";

        // The Roblox player logs. Settable so a test can point it at fake logs.
        public static string LogDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");

        // Every tracked client and its main window (zero while it has none), as of the last poll. Replaced whole, never edited: readable without the lock.
        public static IReadOnlyDictionary<int, IntPtr> Windows => Handles;
        private static volatile Dictionary<int, IntPtr> Handles = new Dictionary<int, IntPtr>();

        // Raised with a snapshot (the same object Snapshot() returns) when something visible changed. Called on a pool thread, never while holding the lock.
        public static event Action<object> Updated;

        // ---------- lifecycle ----------

        public static void Start()
        {
            lock (Gate)
            {
                if (Started) return;

                Started = true;
                LaunchRunner.ExtraRunningCheck = RunningReason;
            }

            Kick();
        }

        // Make sure the poller runs for a while (a launch just happened, or the user asked for a refresh).
        public static void Kick()
        {
            lock (Gate)
            {
                if (!Started) return;

                ActiveUntilUtc = DateTime.UtcNow.AddSeconds(ActiveAfterLaunchSeconds);
                if (Poller == null) Poller = new Timer(_ => Tick(), null, 0, PollMs);
            }
        }

        private static bool Wanted() => Clients.Count > 0 || PendingActs.Count > 0 || DateTime.UtcNow < ActiveUntilUtc;

        public static void Stop()
        {
            lock (Gate)
            {
                Poller?.Dispose();
                Poller = null;
                Started = false;
            }
        }

        // ---------- launch intent ----------

        // Called by Account.JoinServer right before the client is started. JobId may be a private-server link: it stays in memory and is never sent to the page or the log.
        public static void NoteLaunch(Account A, long PlaceId, string JobId, bool Follow, bool Vip)
        {
            if (A == null) return;

            lock (Gate)
            {
                if (!Started) return;

                DateTime Now = DateTime.UtcNow;

                Intents.RemoveAll(I => (Now - I.At).TotalSeconds > ClientLogic.IntentTtlSeconds);
                Intents.Add(new ClientLogic.Intent { UserId = A.UserID, At = Now, Tracker = A.BrowserTrackerID });
                Targets[A.UserID] = new Target { Place = PlaceId, Job = JobId ?? string.Empty, Follow = Follow, Vip = Vip };
                LaunchAt[A.UserID] = Now;
            }

            Kick();
        }

        // For the launch planner: "already running" means a live client is bound to this account.
        public static string RunningReason(Account A)
        {
            try { EnsureFresh(); } catch { }

            lock (Gate)
            {
                Client C = Clients.Values.FirstOrDefault(X => X.UserId == A.UserID && !X.Closing);

                return C == null ? null : $"running (client {C.Pid})"; // the planner shows it as "Already running (client N)"
            }
        }

        private static void EnsureFresh()
        {
            if ((DateTime.UtcNow - LastTickUtc).TotalSeconds >= 2) Tick();
        }

        // ---------- the poll ----------

        private static void Tick()
        {
            if (Interlocked.Exchange(ref Busy, 1) == 1) return;

            object Snap = null;

            try
            {
                lock (Gate)
                {
                    LastTickUtc = DateTime.UtcNow;
                    TickLocked();

                    if (Poller != null && !Wanted()) { Poller.Dispose(); Poller = null; }

                    Snap = BuildSnapshot();
                }
            }
            catch (Exception x) { WarnOnce($"Client tracker poll failed: {x.GetType().Name}: {x.Message}"); }
            finally { Volatile.Write(ref Busy, 0); }

            if (Snap != null)
            {
                string Json = Newtonsoft.Json.JsonConvert.SerializeObject(Snap);

                if (Json != LastJson) { LastJson = Json; try { Updated?.Invoke(Snap); } catch (Exception x) { Program.Logger?.Warn($"Client tracker update failed: {x.Message}"); } }
            }
        }

        private static string LastWarning;

        private static void WarnOnce(string Text)
        {
            if (Text == LastWarning) return; // the poll repeats every 2 s: do not flood the log with the same problem

            LastWarning = Text;
            Program.Logger?.Warn(Text);
        }

        private static void TickLocked()
        {
            DateTime Now = DateTime.UtcNow;

            // 1. what is running
            Dictionary<int, DateTime> Alive = new Dictionary<int, DateTime>();
            List<int> Pids = new List<int>();

            foreach (Process P in Process.GetProcessesByName(ProcessName)) { Pids.Add(P.Id); P.Dispose(); }

            foreach (int Pid in Pids)
            {
                if (Native.TryTimes(Pid, out DateTime Start, out _)) Alive[Pid] = Start;
            }

            // 2. new processes
            Dictionary<string, long> Owners = null;

            foreach (var KV in Alive)
            {
                string Key = KV.Key + ":" + KV.Value.Ticks;

                if (Clients.ContainsKey(Key) || Ignored.Contains(Key)) continue;

                string Cmd = null;

                try { using (Process P = Process.GetProcessById(KV.Key)) Cmd = P.GetCommandLine(); } catch { }

                // the second Roblox process (crash handler / elevated helper) has no usable command line: it is not a client
                string Tracker = Utilities.ClientTrackerId(Cmd);

                if (!Utilities.IsLaunchedClient(Cmd) && Tracker.Length == 0) { Ignored.Add(Key); continue; }

                Owners = Owners ?? AccountManager.AccountsList.Where(A => !string.IsNullOrEmpty(A.BrowserTrackerID)).GroupBy(A => A.BrowserTrackerID).ToDictionary(G => G.Key, G => G.First().UserID);

                var Bound = ClientLogic.BindProcess(KV.Value, Tracker.Length > 0 ? Tracker : null, Owners, Intents, Now);

                if (Bound.Used != null) Intents.Remove(Bound.Used);
                else if (Bound.Kind == ClientLogic.BindKind.Tracker) Intents.RemoveAll(I => I.UserId == Bound.UserId && (KV.Value - I.At).TotalSeconds >= -ClientLogic.StartBeforeSeconds); // the launch this intent announced has arrived: it must not claim another client

                Client C = new Client { Pid = KV.Key, StartUtc = KV.Value, UserId = Bound.Kind == ClientLogic.BindKind.Orphan ? 0 : Bound.UserId, Bind = Bound.Kind };

                Clients[C.Key] = C;
                if (C.UserId != 0) LastExit.Remove(C.UserId);
            }

            Ignored.RemoveWhere(K => !Alive.Any(A => A.Key + ":" + A.Value.Ticks == K));
            Intents.RemoveAll(I => (Now - I.At).TotalSeconds > ClientLogic.IntentTtlSeconds);

            // 3. stats, windows, logs, exits
            HashSet<int> WatchPids = new HashSet<int>(Clients.Values.Select(C => C.Pid));
            Dictionary<int, Native.Win> Wins = WatchPids.Count > 0 ? Native.MainWindows(WatchPids) : new Dictionary<int, Native.Win>();

            AttachLogs(Now);

            foreach (Client C in Clients.Values.ToList())
            {
                bool Gone = !Alive.TryGetValue(C.Pid, out DateTime Start) || Start != C.StartUtc;

                if (!Gone)
                {
                    if (Native.TryTimes(C.Pid, out _, out long Cpu100ns)) SampleCpu(C, Cpu100ns, Now);
                    if (Native.TryWorkingSet(C.Pid, out long Ws)) C.WorkingSet = Ws;

                    bool Has = Wins.TryGetValue(C.Pid, out Native.Win W);

                    C.Window = Has ? Native.StateName(W) : "none";
                    C.Hung = Has && Native.IsHungAppWindow(W.Handle);
                }

                TryReadLog(C);

                if (Gone) { Clients.Remove(C.Key); OnExit(C, Now); }
                else if (C.UserId != 0) ConsiderRejoin(C, Now);
            }

            var Found = new Dictionary<int, IntPtr>();
            foreach (Client C in Clients.Values) Found[C.Pid] = Wins.TryGetValue(C.Pid, out Native.Win W) ? W.Handle : IntPtr.Zero;
            Handles = Found;

            RunDue(Now);
        }

        private static void SampleCpu(Client C, long Cpu100ns, DateTime Now)
        {
            if (C.LastSampleUtc != default)
            {
                double Wall = (Now - C.LastSampleUtc).TotalSeconds * 1e7 * Environment.ProcessorCount;

                if (Wall > 0) C.Cpu = Math.Max(0, Math.Min(100, (Cpu100ns - C.LastCpu100ns) / Wall * 100));
            }

            C.LastCpu100ns = Cpu100ns;
            C.LastSampleUtc = Now;
        }

        // ---------- logs ----------

        // Log files are matched for all clients without one at once (see ClientLogic.MatchLogs), at most every 2 s and only for a few minutes after a client starts.
        private static void AttachLogs(DateTime Now)
        {
            var Need = Clients.Values.Where(C => C.LogPath == null && (Now - C.StartUtc).TotalMinutes < 5).ToList();

            if (Need.Count == 0 || (Now - LastLogListUtc).TotalSeconds < 2) return;

            LastLogListUtc = Now;

            Dictionary<string, DateTime> Files = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

            try
            {
                if (Directory.Exists(LogDirectory))
                    foreach (string F in Directory.EnumerateFiles(LogDirectory, "*_last.log"))
                        if (ClientLogic.TryLogStart(Path.GetFileName(F), out DateTime Stamp) && Math.Abs((Now - Stamp).TotalMinutes) < 10) Files[F] = LogStart(F, Stamp); // old logs are never candidates
            }
            catch (Exception x) { WarnOnce($"Listing the Roblox log folder failed: {x.GetType().Name}: {x.Message}"); return; }

            foreach (string Taken in Clients.Values.Where(C => C.LogPath != null).Select(C => C.LogPath)) Files.Remove(Taken);

            foreach (var M in ClientLogic.MatchLogs(Need.ToDictionary(C => C.Key, C => C.StartUtc), Files))
            {
                Client C = Clients[M.Key];

                C.LogPath = M.Value;
                C.LogOffset = 0;
                C.LogReads = 0;
            }
        }

        private static readonly Dictionary<string, DateTime> LogStartCache = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        // When a log really began: the time on its first timestamped line (millisecond precision), else the whole-second time from its name.
        private static DateTime LogStart(string File, DateTime Stamp)
        {
            if (LogStartCache.TryGetValue(File, out DateTime Known)) return Known;

            try
            {
                using (FileStream S = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] Buf = new byte[4096];
                    int Got = S.Read(Buf, 0, Buf.Length);

                    foreach (string L in Encoding.UTF8.GetString(Buf, 0, Got).Split((char)10).Take(12))
                        if (ClientLogic.TryLineTime(L, out DateTime T)) { if (LogStartCache.Count > 200) LogStartCache.Clear(); LogStartCache[File] = T; return T; }
                }
            }
            catch { }

            return Stamp; // not cached: the file may not have a timestamped line yet
        }

        private static void TryReadLog(Client C)
        {
            try { if (C.LogPath != null) ReadLog(C); }
            catch (Exception x) { WarnOnce($"Reading a Roblox log failed: {x.GetType().Name}: {x.Message}"); C.LogPath = null; }
        }

        // Bounded, incremental read. A file that shrank was rotated or truncated: start again from its beginning.
        private static void ReadLog(Client C)
        {
            using (FileStream S = new FileStream(C.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long Len = S.Length;

                if (Len < C.LogOffset) { C.LogOffset = 0; C.LogSkipPartial = false; }
                if (Len == C.LogOffset) return;

                int Want = (int)Math.Min(MaxLogBytesPerRead, Len - C.LogOffset);
                byte[] Buf = new byte[Want];

                S.Position = C.LogOffset;

                int Got = 0;

                while (Got < Want) { int N = S.Read(Buf, Got, Want - Got); if (N <= 0) break; Got += N; }

                if (Got == 0) return;

                int Used = Got;
                int LastNl = Array.LastIndexOf(Buf, (byte)'\n', Got - 1);

                if (LastNl >= 0) Used = LastNl + 1; // never parse half a line: the rest arrives on the next read
                else if (Got < MaxLogBytesPerRead) return; // a half-written line: wait for it (a full chunk without any newline is read as is, so a giant line cannot stall us)

                string Text = Encoding.UTF8.GetString(Buf, 0, Used);
                IEnumerable<string> Lines = Text.Split('\n');

                if (C.LogSkipPartial) { Lines = Lines.Skip(1); C.LogSkipPartial = false; }

                foreach (string L in Lines) Apply(C, ClientLogic.ParseLine(L.TrimEnd('\r')));

                C.LogOffset += Used;
                C.LogReads++;

                // a long-running client's log can be huge: after the first chunk keep only the newest part
                if (C.LogReads == 1 && Len - C.LogOffset > 2 * 1024 * 1024) { C.LogOffset = Len - 512 * 1024; C.LogSkipPartial = true; }
            }
        }

        private static void Apply(Client C, ClientLogic.LogEvent E)
        {
            switch (E.Kind)
            {
                case ClientLogic.LogKind.Join: C.PlaceId = E.PlaceId; C.JobId = E.JobId; C.State = LogState.Joined; C.Code = 0; ServerHistory.Record(E.PlaceId, E.JobId, C.UserId, ServerLogic.Joined, null); break;
                case ClientLogic.LogKind.Disconnect: C.State = LogState.Disconnected; C.Code = E.Code; C.DisconnectedAt = DateTime.UtcNow; ServerHistory.Record(C.PlaceId, C.JobId, C.UserId, ServerLogic.Disconnected, E.Code > 0 ? ClientLogic.Reason(E.Code).Label : "disconnected"); break;
                case ClientLogic.LogKind.Clean: if (C.State != LogState.Disconnected) C.State = LogState.Clean; break;
            }
        }

        // ---------- exits ----------

        private static void OnExit(Client C, DateTime Now)
        {
            bool Multi = MultiActive();
            Account Acc = C.UserId == 0 ? null : AccountManager.AccountsList.FirstOrDefault(A => A.UserID == C.UserId);

            var Kind = ClientLogic.ClassifyExit(new ClientLogic.ExitFacts
            {
                ClosedByUs = C.Closing,
                Superseded = LaunchAt.TryGetValue(C.UserId, out DateTime L) && C.UserId != 0 && L > C.StartUtc.AddSeconds(ClientLogic.StartBeforeSeconds),
                ReplacedByOtherLaunch = !Multi && LaunchAt.Any(X => X.Key != C.UserId && (Now - X.Value).TotalSeconds <= ClientLogic.ReplacedWindowSeconds),
                LifetimeSeconds = (Now - C.StartUtc).TotalSeconds,
                Signal = C.State == LogState.Disconnected ? ClientLogic.LogSignal.Disconnected : C.State == LogState.Clean ? ClientLogic.LogSignal.Clean : ClientLogic.LogSignal.None
            });

            string Reason = C.Code > 0 ? ClientLogic.Reason(C.Code).Label : "";
            string Note = Kind == ClientLogic.ExitKind.Closed ? "closed" : Kind == ClientLogic.ExitKind.Crashed ? "crashed" : "exited";

            Exit E = new Exit { UserId = C.UserId, Kind = Kind, AtUtc = Now, Lifetime = (Now - C.StartUtc).TotalSeconds, Code = C.Code, Note = Reason, Place = C.PlaceId, Job = C.JobId };

            if (Acc == null) return; // an unlinked client is not reported as an account event

            LastExit[C.UserId] = E;

            if (!Targets.ContainsKey(C.UserId) && TargetFor(C) is Target Known) Targets[C.UserId] = Known; // an adopted client: remember what its log said, the client itself is about to disappear

            string Detail = $"{Note} after {Dur(E.Lifetime)}" + (Reason.Length > 0 ? $" ({Reason})" : "");

            // a rejoin was waiting for this client: if it vanished on its own after the disconnect the account is down, so the rejoin still starts it; a client that was closed cancels the rejoin
            if (PendingActs.TryGetValue(C.UserId, out Pending Waiting) && Waiting.Kind == "rejoin" && !Waiting.Running)
            {
                if (Kind == ClientLogic.ExitKind.Crashed) Waiting.ClientGone = true;
                else PendingActs.Remove(C.UserId);
            }

            if (Kind == ClientLogic.ExitKind.Crashed)
            {
                PendingActs.TryGetValue(C.UserId, out Pending Existing);

                var D = ClientLogic.DecideRelaunch(new ClientLogic.RelaunchFacts
                {
                    Enabled = Setting("ClientsRelaunch"), Paused = Setting("ClientsPause"), MultiRoblox = Multi, Orphan = false, HasTarget = TargetFor(C) != null, ClosedByUs = C.Closing,
                    RecoveryPending = Existing != null, Kind = Kind, Code = C.Code, DelaySeconds = Num("ClientsRelaunchDelay", 5, 600, 15), MaxPerHour = Num("ClientsRelaunchMax", 1, ClientLogic.RelaunchMaxPerHourLimit, 3),
                    AttemptsLastHour = ClientLogic.CountWithin(RelaunchTimes.TryGetValue(C.UserId, out var T) ? T : null, Now, TimeSpan.FromHours(1))
                });

                if (D.Act) { PendingActs[C.UserId] = new Pending { UserId = C.UserId, Kind = "relaunch", DueUtc = Now.AddSeconds(D.DelaySeconds), Code = C.Code }; Detail += $". Relaunching in {Dur(D.DelaySeconds)}"; }
                else if (Setting("ClientsRelaunch") && Existing == null)
                {
                    Detail += ". Not relaunching: " + D.Why;

                    if (D.Limit) Webhook.Event(WebhookLogic.GaveUp, Acc, "automatic relaunch stopped. " + D.Why + ".");
                }
            }

            if (Kind == ClientLogic.ExitKind.Crashed) { Webhook.Count("crash"); Webhook.Event(WebhookLogic.Crash, Acc, Detail); }

            ActivityLog.Write("client-exit", Acc, Detail);
        }

        // ---------- recovery ----------

        private static Target TargetFor(Client C)
        {
            if (Targets.TryGetValue(C.UserId, out Target T)) return T;

            return C.PlaceId > 0 ? new Target { Place = C.PlaceId, Job = C.JobId ?? string.Empty } : null; // adopted client: use what its log says
        }

        private static void ConsiderRejoin(Client C, DateTime Now)
        {
            if (C.State != LogState.Disconnected || C.Closing || C.HandledAt == C.DisconnectedAt || PendingActs.ContainsKey(C.UserId)) return;

            C.HandledAt = C.DisconnectedAt; // each disconnect is judged once

            int Daily = ClientLogic.CountWithin(RejoinTimes.TryGetValue(C.UserId, out var T) ? T : null, Now, TimeSpan.FromHours(24));
            int Incident = ClientLogic.CountWithin(T, Now, TimeSpan.FromMinutes(ClientLogic.IncidentWindowMinutes));

            var D = ClientLogic.DecideRejoin(new ClientLogic.RejoinFacts
            {
                Enabled = Setting("ClientsRejoin"), Paused = Setting("ClientsPause"), MultiRoblox = MultiActive(), Orphan = false, HasPlace = TargetFor(C) != null,
                Code = C.Code, IncidentAttempts = Incident, DailyAttempts = Daily
            });

            Account Acc = AccountManager.AccountsList.FirstOrDefault(A => A.UserID == C.UserId);

            if (D.Act)
            {
                PendingActs[C.UserId] = new Pending { UserId = C.UserId, Kind = "rejoin", DueUtc = Now.AddSeconds(D.DelaySeconds), Code = C.Code, SameServer = D.SameServer };
                ActivityLog.Write("disconnect", Acc, $"{D.Why}. Rejoining in {Dur(D.DelaySeconds)}");
            }
            else if (Setting("ClientsRejoin"))
            {
                ActivityLog.Write("disconnect", Acc, $"{ClientLogic.Reason(C.Code).Label}. Not rejoining: {D.Why}");

                if (D.Limit) Webhook.Event(WebhookLogic.GaveUp, Acc, "auto-rejoin stopped. " + D.Why + ".");
            }
        }

        private static void RunDue(DateTime Now)
        {
            foreach (Pending P in PendingActs.Values.ToList())
            {
                if (P.Running) continue;

                if (P.DueUtc > Now) continue;

                P.Running = true;
                Task.Run(() => Execute(P));
            }
        }

        private const string ExpiredLogin = "That account's login has expired. Log in again from the main window.";

        // Returns null once the client has been started, else why not.
        private static async Task<string> Execute(Pending P)
        {
            Target T = null;
            Account Acc = null;
            string Why = null;
            Client Live = null;

            lock (Gate)
            {
                Acc = AccountManager.AccountsList.FirstOrDefault(A => A.UserID == P.UserId);
                Live = Clients.Values.FirstOrDefault(C => C.UserId == P.UserId && !C.Closing);

                // the Rejoin button skips the settings, the state checks and the limits: the user decided
                if (Acc == null) Why = P.Manual ? "That account no longer exists." : "the account was removed";
                else if (P.Manual && !MultiActive() && Clients.Values.Any(C => C.UserId != P.UserId)) Why = "Turn on Multi-Roblox first, or your other games would close.";
                else if (!P.Manual && (!Setting(P.Kind == "rejoin" ? "ClientsRejoin" : "ClientsRelaunch") || Setting("ClientsPause"))) Why = "automatic recovery was turned off";
                else if (!P.Manual && !MultiActive()) Why = "Multi-Roblox is not active";
                else if (!P.Manual && P.Kind == "rejoin" && (Live == null ? !P.ClientGone : Live.State != LogState.Disconnected)) Why = "the client recovered or was closed";
                else if (!P.Manual && P.Kind == "relaunch" && Live != null) Why = "the account is running again";
                else
                {
                    Target Stored = Targets.TryGetValue(P.UserId, out Target S) ? S : null;

                    if (Stored == null && Live != null) Stored = TargetFor(Live);

                    Exit Last = P.Manual && Live == null && LastExit.TryGetValue(P.UserId, out Exit E) ? E : null;

                    if (P.Manual) P.SameServer = ClientLogic.Reason(Live?.Code ?? Last?.Code ?? 0).Verdict != ClientLogic.Verdict.RejoinPlace;

                    // where its log said it was: the running client, or (for the button) the one that is gone
                    long Place = Live?.PlaceId ?? Last?.Place ?? 0;
                    string Job = Live != null ? Live.JobId : Last?.Job;

                    if (Stored == null) Why = P.Manual ? "The place this account was in is not known." : "the place is not known";
                    else if (P.Kind == "rejoin" && Place > 0 && !Stored.Vip && !Stored.Follow)
                        T = new Target { Place = Place, Job = P.SameServer ? Job ?? string.Empty : string.Empty }; // same place from the log, same server only when the reason allows it
                    else T = Stored;

                    if (T != null && !P.Manual)
                    {
                        Dictionary<long, List<DateTime>> Times = P.Kind == "rejoin" ? RejoinTimes : RelaunchTimes;

                        if (!Times.TryGetValue(P.UserId, out List<DateTime> List)) Times[P.UserId] = List = new List<DateTime>();

                        List.Add(DateTime.UtcNow);
                        List.RemoveAll(X => (DateTime.UtcNow - X).TotalHours > 24);
                    }

                    if (T != null && Live != null) Live.Closing = true; // we are about to close it
                }

                if (T == null) PendingActs.Remove(P.UserId);
            }

            if (T == null) { ActivityLog.Write(P.Kind, Acc, "cancelled: " + Why); return Why; }

            try
            {
                // a running game is not given up for a login Roblox no longer takes
                if (P.Manual && Live != null && !Acc.GetCSRFToken(out string Refused))
                {
                    lock (Gate) Live.Closing = false;
                    ActivityLog.Write(P.Kind, Acc, "failed: login refused");

                    return Refused.StartsWith("Couldn't reach") ? Refused : ExpiredLogin; // a network problem says its own thing
                }

                if (Live != null) await CloseClient(Live.Pid, Live.StartUtc);

                string Result = await Acc.JoinServer(T.Place, T.Job, T.Follow, T.Vip);

                if (Result == "Success" && P.Kind == "rejoin" && !P.Manual) Webhook.Count("rejoin");

                // the crash is dealt with: no "Crashed" tile while the new client starts
                if (Result == "Success" && P.Manual) lock (Gate) LastExit.Remove(P.UserId);

                ActivityLog.Write(P.Kind, Acc, Result == "Success" ? (T.Follow ? $"user {T.Place}" : $"place {T.Place}") : "failed: " + FirstLine(Result));

                if (Result == "Success") return null;

                return LaunchPlanner.Classify(Result) == LaunchPlanner.Outcome.AccountProblem && !Result.Contains("already being launched") ? ExpiredLogin : LaunchPlanner.Reason(Result);
            }
            catch (Exception x)
            {
                Program.Logger?.Error($"{(P.Manual ? "Manual" : "Auto")} {P.Kind} failed: {x.Message}");
                ActivityLog.Write(P.Kind, Acc, "failed: " + x.Message);

                return "The game could not be started. See the log for details.";
            }
            finally { lock (Gate) PendingActs.Remove(P.UserId); }
        }

        // ---------- the user's own actions (Game Dashboard) ----------

        // Closes one game, linked or not. It reads as closed, never as crashed: no relaunch, no webhook. False = no such client.
        public static bool CloseByUser(int Pid)
        {
            Client C;

            lock (Gate)
            {
                C = Clients.Values.FirstOrDefault(X => X.Pid == Pid);

                if (C == null) return false;

                C.Closing = true;
            }

            _ = Task.Run(async () => { await CloseClient(C.Pid, C.StartUtc); Tick(); });

            return true;
        }

        // Puts a hidden or minimized game window back up, without giving it the keyboard.
        public static bool ShowByUser(int Pid)
        {
            if (!Handles.TryGetValue(Pid, out IntPtr H) || H == IntPtr.Zero) return false;

            Native.Apply(H, "restore");
            Kick();

            return true;
        }

        // The Rejoin button. Returns null once the game has been started again, else a message for the page.
        public static async Task<string> RejoinByUser(long UserId)
        {
            Pending P;

            lock (Gate)
            {
                if (!Clients.Values.Any(C => C.UserId == UserId) && !LastExit.ContainsKey(UserId)) return "That game is not running any more.";
                if (PendingActs.TryGetValue(UserId, out Pending Waiting) && Waiting.Running) return "That account is already rejoining.";

                PendingActs[UserId] = P = new Pending { UserId = UserId, Kind = "rejoin", DueUtc = DateTime.UtcNow, Running = true, Manual = true }; // replaces a waiting automatic one
            }

            Kick();
            _ = Task.Run(Tick); // the page shows "Rejoining" at once

            string Why = await Task.Run(() => Execute(P));

            _ = Task.Run(Tick);

            return Why;
        }

        // Forgets the last exit of an account (the Dismiss button on a crashed tile). False = there was none.
        public static bool DismissExit(long UserId)
        {
            lock (Gate) if (!LastExit.Remove(UserId)) return false;

            _ = Task.Run(Tick);

            return true;
        }

        // Politely close one client the same way AutoCloseLastProcess does (it must be the same process: pid and start time).
        private static async Task CloseClient(int Pid, DateTime StartUtc)
        {
            try
            {
                using (Process P = Process.GetProcessById(Pid))
                {
                    if (!Native.TryTimes(Pid, out DateTime S, out _) || S != StartUtc) return;

                    P.CloseMainWindow();
                    await Task.Delay(250);
                    P.CloseMainWindow();
                    await Task.Delay(250);
                    if (!P.HasExited) P.Kill();
                }

                await Task.Delay(1000);
            }
            catch { }
        }

        // ---------- manual binding ----------

        // Roblox can stay in the system tray without a window and keep Multi Roblox waiting. Only that helper is ended, never a game: no window, not a known client, started for the tray.
        public static int CloseTray()
        {
            int Closed = 0;

            foreach (Process P in Process.GetProcessesByName("RobloxPlayerBeta"))
                using (P)
                    try
                    {
                        if (Handles.ContainsKey(P.Id) || P.MainWindowHandle != IntPtr.Zero || P.GetCommandLine()?.Contains("--launch-to-tray") != true) continue;

                        P.Kill();
                        Closed++;
                    }
                    catch (Exception x) { Program.Logger.Warn($"Could not close Roblox in the tray: {x.GetType().Name}"); }

            return Closed;
        }

        public static bool BindManual(int Pid, long UserId)
        {
            lock (Gate)
            {
                Client C = Clients.Values.FirstOrDefault(X => X.Pid == Pid);

                if (C == null || (UserId != 0 && !AccountManager.AccountsList.Any(A => A.UserID == UserId))) return false;

                C.UserId = UserId;
                C.Bind = UserId == 0 ? ClientLogic.BindKind.Orphan : ClientLogic.BindKind.Intent;
                C.Manual = UserId != 0;
                if (UserId != 0) LastExit.Remove(UserId);
            }

            Tick();

            return true;
        }

        // ---------- windows ----------

        public class WindowResult { public long UserId; public bool Ok; public string State; public string Error; }

        public static List<IntPtr> WindowsOf(ICollection<long> UserIds)
        {
            lock (Gate) return Clients.Values.Where(C => UserIds.Contains(C.UserId) && Handles.ContainsKey(C.Pid)).Select(C => Handles[C.Pid]).ToList();
        }

        public static async Task<List<WindowResult>> WindowAction(IEnumerable<long> UserIds, string Action)
        {
            var Todo = new List<(long User, int Pid, IntPtr Hwnd)>();
            var Results = new List<WindowResult>();

            lock (Gate)
            {
                Dictionary<int, Native.Win> Wins = Native.MainWindows(new HashSet<int>(Clients.Values.Select(C => C.Pid)));

                foreach (long U in UserIds.Distinct())
                {
                    var Mine = Clients.Values.Where(C => C.UserId == U).ToList();

                    if (Mine.Count == 0) { Results.Add(new WindowResult { UserId = U, Error = "Not running" }); continue; }

                    int Found = 0;

                    foreach (Client C in Mine)
                        if (Wins.TryGetValue(C.Pid, out Native.Win W)) { Todo.Add((U, C.Pid, W.Handle)); Found++; }

                    if (Found == 0) Results.Add(new WindowResult { UserId = U, Error = "No window found yet" });
                }
            }

            foreach (var T in Todo) Native.Apply(T.Hwnd, Action);

            await Task.Delay(300); // ShowWindowAsync is a posted message: give the window's thread a moment, then read the real state back

            foreach (var G in Todo.GroupBy(T => T.User))
            {
                bool Ok = true;
                string State = "none";

                foreach (var T in G)
                {
                    var S = Native.Read(T.Hwnd);

                    State = Native.StateName(S);
                    Ok &= Native.Expected(Action, S);
                }

                Results.Add(new WindowResult { UserId = G.Key, Ok = Ok, State = State, Error = Ok ? null : "The window did not change" });
            }

            Kick();

            return Results;
        }

        // Safety action: every window of every Roblox client, tracked or not, becomes visible and restored.
        public static async Task<(int Shown, int Failed)> ShowAllWindows()
        {
            List<IntPtr> All = new List<IntPtr>();
            HashSet<int> Pids = new HashSet<int>();

            foreach (Process P in Process.GetProcessesByName(ProcessName)) { Pids.Add(P.Id); P.Dispose(); }

            foreach (var W in Native.MainWindows(Pids)) All.Add(W.Value.Handle);

            foreach (IntPtr H in All) Native.Apply(H, "restore");

            await Task.Delay(400);

            foreach (IntPtr H in All) LiveWall.Rescue(H);

            int Ok = All.Count(H => Native.Expected("restore", Native.Read(H)));

            Kick();

            return (Ok, All.Count - Ok);
        }

        // ---------- snapshot for the page ----------

        public static object Snapshot()
        {
            lock (Gate) return BuildSnapshot();
        }

        private static object BuildSnapshot()
        {
            return new
            {
                clients = Clients.Values.OrderBy(C => C.StartUtc).Select(C => new
                {
                    pid = C.Pid,
                    userId = C.UserId,
                    bind = C.UserId == 0 ? "unknown" : C.Manual ? "manual" : C.Bind == ClientLogic.BindKind.Tracker ? "tracker" : "launch",
                    cpu = Math.Round(C.Cpu, 1),
                    mem = (int)(C.WorkingSet / 1024 / 1024),
                    window = C.Window,
                    hung = C.Hung,
                    place = C.PlaceId > 0 ? (long?)C.PlaceId : null,
                    server = string.IsNullOrEmpty(C.JobId) ? null : C.JobId.Substring(0, 8),
                    started = new DateTimeOffset(C.StartUtc).ToUnixTimeMilliseconds(),
                    state = C.State == LogState.Disconnected ? "disconnected" : "ok",
                    reason = C.State == LogState.Disconnected && C.Code > 0 ? ClientLogic.Reason(C.Code).Label : null
                }).ToArray(),
                exits = LastExit.Values.Select(E => new { userId = E.UserId, kind = E.Kind.ToString().ToLowerInvariant(), at = new DateTimeOffset(E.AtUtc).ToUnixTimeMilliseconds(), seconds = (int)E.Lifetime, reason = string.IsNullOrEmpty(E.Note) ? null : E.Note }).ToArray(),
                pending = PendingActs.Values.Select(P => new { userId = P.UserId, kind = P.Kind, due = new DateTimeOffset(P.DueUtc).ToUnixTimeMilliseconds() }).ToArray()
            };
        }

        // ---------- helpers ----------

        private static bool Setting(string Key) => bool.TryParse(AccountManager.General?.Get(Key), out bool V) && V;

        // Holding the lock, not just having the setting on: while Multi Roblox still waits for Roblox to close, a relaunch would replace the running client
        private static bool MultiActive() => MultiRoblox.State == MultiRoblox.Active;

        private static int Num(string Key, int Min, int Max, int Default) => int.TryParse(AccountManager.General?.Get(Key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int V) ? Math.Min(Math.Max(V, Min), Max) : Default;

        private static string Dur(double Seconds) => Seconds < 90 ? $"{Math.Round(Seconds)} s" : Seconds < 5400 ? $"{Math.Round(Seconds / 60)} min" : $"{Math.Round(Seconds / 3600, 1)} h";

        private static string FirstLine(string S) => S == null ? "" : (S.Split('\n')[0].Length > 160 ? S.Substring(0, 160) : S.Split('\n')[0]);

        // ---------- Windows API (queries and window messages only) ----------

        private static class Native
        {
            private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            private const int GWL_STYLE = -16, GW_OWNER = 4;
            private const long WS_CAPTION = 0x00C00000L;
            private const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4, SW_SHOWMINNOACTIVE = 7, SW_SHOWNA = 8;

            [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint Access, bool Inherit, int Pid);
            [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr H);
            [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr H, out FILETIME Create, out FILETIME Exit, out FILETIME Kernel, out FILETIME User);
            [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")] private static extern bool GetProcessMemoryInfo(IntPtr H, out Counters C, int Size);
            [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc Proc, IntPtr Param);
            [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr H, out int Pid);
            [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr H);
            [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr H);
            [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr H);
            [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr H, int Cmd);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr H, StringBuilder Text, int Max);
            [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr H, int Index); // the style bits fit in 32 bits, and the Ptr variant does not exist in 32-bit user32
            [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr H, out Rect R);
            [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr H, int Cmd);

            private delegate bool EnumProc(IntPtr H, IntPtr Param);
            [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
            [StructLayout(LayoutKind.Sequential)] private struct Counters { public int Cb, PageFaults; public UIntPtr PeakWorkingSet, WorkingSet, QuotaPeakPaged, QuotaPaged, QuotaPeakNonPaged, QuotaNonPaged, Pagefile, PeakPagefile; }

            public class Win { public IntPtr Handle; public bool Visible, Minimized; }

            private static long ToTicks(FILETIME F) => ((long)F.dwHighDateTime << 32) | (uint)F.dwLowDateTime;

            // Creation time and total CPU time (100 ns units). Identity of a process is pid plus creation time.
            public static bool TryTimes(int Pid, out DateTime StartUtc, out long Cpu100ns)
            {
                StartUtc = default; Cpu100ns = 0;
                IntPtr H = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, Pid);

                if (H == IntPtr.Zero) return false;

                try
                {
                    if (!GetProcessTimes(H, out FILETIME C, out FILETIME E, out FILETIME K, out FILETIME U)) return false;
                    if (ToTicks(E) != 0) return false; // already exited

                    StartUtc = DateTime.FromFileTimeUtc(ToTicks(C));
                    Cpu100ns = ToTicks(K) + ToTicks(U);

                    return true;
                }
                finally { CloseHandle(H); }
            }

            public static bool TryWorkingSet(int Pid, out long Bytes)
            {
                Bytes = 0;
                IntPtr H = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, Pid);

                if (H == IntPtr.Zero) return false;

                try
                {
                    if (!GetProcessMemoryInfo(H, out Counters C, Marshal.SizeOf(typeof(Counters)))) return false;

                    Bytes = (long)(ulong)C.WorkingSet;

                    return true;
                }
                finally { CloseHandle(H); }
            }

            // One main window per process: top level, no owner, and either Roblox's window class or a normal captioned window of a sensible size (hidden windows keep their style and size).
            public static Dictionary<int, Win> MainWindows(HashSet<int> Pids)
            {
                var Found = new Dictionary<int, Win>();
                var Name = new StringBuilder(64);

                EnumWindows((H, _) =>
                {
                    GetWindowThreadProcessId(H, out int Pid);

                    if (!Pids.Contains(Pid) || GetWindow(H, GW_OWNER) != IntPtr.Zero) return true;

                    Name.Clear();
                    GetClassName(H, Name, 64);

                    bool Class = Name.ToString() == "WINDOWSCLIENT";
                    bool Iconic = IsIconic(H);

                    if (!Class)
                    {
                        long Style = (uint)GetWindowLong(H, GWL_STYLE);

                        if ((Style & WS_CAPTION) != WS_CAPTION) return true;
                        if (!Iconic && GetWindowRect(H, out Rect R) && (R.Right - R.Left < 200 || R.Bottom - R.Top < 150)) return true;
                    }

                    if (!Found.ContainsKey(Pid) || Class) Found[Pid] = new Win { Handle = H, Visible = IsWindowVisible(H), Minimized = Iconic };

                    return true;
                }, IntPtr.Zero);

                return Found;
            }

            // hidden wins over minimized: a window hidden while minimized is not on screen at all
            public static string StateName(Win W) => !W.Visible ? "hidden" : W.Minimized ? "minimized" : "visible";

            public static Win Read(IntPtr H) => new Win { Handle = H, Visible = IsWindowVisible(H), Minimized = IsIconic(H) };

            // Posted messages only, and the no-activate variants so the window never takes focus.
            public static void Apply(IntPtr H, string Action)
            {
                switch (Action)
                {
                    case "hide": ShowWindowAsync(H, SW_HIDE); break;
                    case "show": ShowWindowAsync(H, SW_SHOWNA); break;
                    case "minimize": ShowWindowAsync(H, SW_SHOWMINNOACTIVE); break;
                    case "restore":
                        if (!IsWindowVisible(H)) ShowWindowAsync(H, SW_SHOWNA);
                        ShowWindowAsync(H, SW_SHOWNOACTIVATE);
                        break;
                }
            }

            public static bool Expected(string Action, Win S)
            {
                switch (Action)
                {
                    case "hide": return !S.Visible;
                    case "show": return S.Visible;
                    case "minimize": return S.Visible && S.Minimized;
                    case "restore": return S.Visible && !S.Minimized;
                    default: return false;
                }
            }
        }
    }
}
