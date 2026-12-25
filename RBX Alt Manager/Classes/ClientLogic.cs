using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    // Every decision the client tracker makes lives here as a pure function (no processes, files, clocks or settings), so SelfCheck() can prove the rules.
    // The runtime (ClientTracker) only gathers facts and carries out what these functions decide.
    public static class ClientLogic
    {
        public const int IntentTtlSeconds = 90;       // a launch intent can claim a new process for this long
        public const double StartBeforeSeconds = 2;   // the process may report a start time slightly before the intent timestamp
        public const double StartAfterSeconds = 60;   // ...and at most this long after it
        public const int CrashWindowSeconds = 120;    // a client that vanishes sooner than this after launch counts as crashed
        public const int ReplacedWindowSeconds = 20;  // with Multi Roblox off, an exit this soon after another launch is the old client being replaced
        public const int RejoinBaseSeconds = 5, RejoinCapSeconds = 300, RejoinMaxPerIncident = 5, RejoinMaxPerDay = 20, IncidentWindowMinutes = 15;
        public const int RelaunchMaxPerHourLimit = 10;

        // ---------- Roblox's own maximum frame rate ----------

        public const int MinFps = 15, MaxFps = 240; // Roblox ignores anything above 240
        private static readonly Regex FpsCap = new Regex(@"(<int name=""FramerateCap"">)(-?\d+)(</int>)");

        // Null when the settings text has no frame rate entry: it is never added, only changed.
        public static int? ReadFpsCap(string Xml)
        {
            Match M = FpsCap.Match(Xml ?? string.Empty);

            return M.Success && int.TryParse(M.Groups[2].Value, out int V) ? V : (int?)null;
        }

        public static string WithFpsCap(string Xml, int Cap) => FpsCap.Replace(Xml, M => M.Groups[1].Value + Cap.ToString(CultureInfo.InvariantCulture) + M.Groups[3].Value);

        // ---------- binding a process to an account ----------

        public class Intent { public long UserId; public DateTime At; public string Tracker; }
        public enum BindKind { Orphan, Tracker, Intent }
        public struct Bind { public BindKind Kind; public long UserId; public Intent Used; }

        // 1) the browser tracker id on the process command line names the account exactly; 2) otherwise exactly one account may have a fresh launch intent that fits the start time; 3) anything else is an orphan.
        // Callers pass only intents that are not already used. Several intents of the SAME account still count as one candidate (the newest is used).
        public static Bind BindProcess(DateTime ProcStart, string ProcTracker, IDictionary<string, long> TrackerOwners, IEnumerable<Intent> Intents, DateTime Now)
        {
            if (!string.IsNullOrEmpty(ProcTracker) && TrackerOwners != null && TrackerOwners.TryGetValue(ProcTracker, out long Owner))
                return new Bind { Kind = BindKind.Tracker, UserId = Owner };

            var Fit = (Intents ?? Enumerable.Empty<Intent>()).Where(I =>
                (Now - I.At).TotalSeconds <= IntentTtlSeconds &&
                (ProcStart - I.At).TotalSeconds >= -StartBeforeSeconds &&
                (ProcStart - I.At).TotalSeconds <= StartAfterSeconds).ToList();

            if (Fit.Select(I => I.UserId).Distinct().Count() != 1) return new Bind { Kind = BindKind.Orphan };

            Intent Best = Fit.OrderByDescending(I => I.At).First();

            return new Bind { Kind = BindKind.Intent, UserId = Best.UserId, Used = Best };
        }

        // ---------- how a client ended ----------

        public enum LogSignal { None, Clean, Disconnected }
        public enum ExitKind { Closed, Crashed, Exited }

        public class ExitFacts
        {
            public bool ClosedByUs;            // we closed it (rejoin, relaunch, window close)
            public bool Superseded;            // a newer launch for the same account exists
            public bool ReplacedByOtherLaunch; // Multi Roblox off and another account was launched just before
            public double LifetimeSeconds;
            public LogSignal Signal;           // what the last log lines said
        }

        // "closed": the user or we closed it. "crashed": gone within 120 s of launch, or the log shows a disconnect. "exited": anything else.
        public static ExitKind ClassifyExit(ExitFacts F)
        {
            if (F.ClosedByUs || F.Superseded || F.ReplacedByOtherLaunch) return ExitKind.Closed;
            if (F.Signal == LogSignal.Disconnected) return ExitKind.Crashed;
            if (F.Signal == LogSignal.Clean) return ExitKind.Closed;
            return F.LifetimeSeconds < CrashWindowSeconds ? ExitKind.Crashed : ExitKind.Exited;
        }

        // ---------- disconnect reasons ----------

        public enum Verdict { Never, RejoinPlace, RejoinSame } // Never: no automatic action. RejoinPlace: a fresh server of the same place. RejoinSame: the same server may still exist.
        public class ReasonInfo { public int Code; public string Label; public Verdict Verdict; }

        // Deliberately small. The codes are the numeric errors Roblox shows in its disconnect dialog. Only network-level failures are eligible; everything else, including every code not listed, is Never.
        // The wording and numbers come from Roblox's published error codes, they have NOT been seen in logs on the development machine (it had no disconnect in its logs), so the log parser below is best effort.
        private static readonly ReasonInfo[] Catalog =
        {
            new ReasonInfo { Code = 277, Label = "Lost connection to the server", Verdict = Verdict.RejoinSame },
            new ReasonInfo { Code = 279, Label = "Could not connect to the server", Verdict = Verdict.RejoinPlace },
            new ReasonInfo { Code = 529, Label = "Roblox had a connection problem", Verdict = Verdict.RejoinPlace },
            new ReasonInfo { Code = 267, Label = "Kicked from the game", Verdict = Verdict.Never },
            new ReasonInfo { Code = 268, Label = "Unexpected client behavior", Verdict = Verdict.Never },
            new ReasonInfo { Code = 273, Label = "Same account launched from another place", Verdict = Verdict.Never },
            new ReasonInfo { Code = 264, Label = "Same account launched from another place", Verdict = Verdict.Never },
            new ReasonInfo { Code = 256, Label = "Removed by the game or by Roblox", Verdict = Verdict.Never },
            new ReasonInfo { Code = 257, Label = "Removed by the game or by Roblox", Verdict = Verdict.Never },
            new ReasonInfo { Code = 272, Label = "Removed by the game or by Roblox", Verdict = Verdict.Never },
            new ReasonInfo { Code = 288, Label = "Removed by the game or by Roblox", Verdict = Verdict.Never }
        };

        public static ReasonInfo Reason(int Code)
        {
            if (Code <= 0) return new ReasonInfo { Code = 0, Label = "", Verdict = Verdict.Never };

            return Catalog.FirstOrDefault(R => R.Code == Code) ?? new ReasonInfo { Code = Code, Label = "Unknown reason (" + Code + ")", Verdict = Verdict.Never };
        }

        // ---------- log lines ----------

        public enum LogKind { None, Join, Disconnect, Clean }
        public class LogEvent { public LogKind Kind; public long PlaceId; public string JobId; public int Code; public string Label; }

        // A line from a RobloxPlayerBeta log. Seen on the development machine (redacted):
        //   2026-12-09T17:26:02.096Z,2.096833,3c88,6 [FLog::Output] ! Joining game '<job guid>' place <place id> at <ip>
        //   2026-12-09T17:31:38.327Z,338.327057,43c8,6,Info [DFLog::NetworkClient] Client:Disconnect        (also written when leaving or teleporting)
        //   2026-12-09T17:31:41.580Z,341.580475,43c8,7 [FLog::Network] NetworkClient:Remove                  (end of a normal shutdown)
        // Not seen locally, matched from other tools' knowledge of Roblox logs: "Sending disconnect with reason: 277" and "Disconnection Notification. Reason: 273".
        private static readonly Regex JoinLine = new Regex(@"! Joining game '(?<job>[0-9a-fA-F-]{36})' place (?<place>\d{1,19})", RegexOptions.Compiled);
        private static readonly Regex ReasonLine = new Regex(@"(?:disconnect(?:ion)?\b[^\r\n]{0,60}?reason\W{0,4}|disconnect\w*\W{1,3}code\W{0,4})(?<code>\d{3})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static LogEvent ParseLine(string Line)
        {
            if (string.IsNullOrEmpty(Line) || Line.Length > 4000) return new LogEvent();

            Match J = JoinLine.Match(Line);

            if (J.Success && long.TryParse(J.Groups["place"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long Place))
                return new LogEvent { Kind = LogKind.Join, PlaceId = Place, JobId = J.Groups["job"].Value.ToLowerInvariant() };

            Match R = ReasonLine.Match(Line);

            if (R.Success)
            {
                int Code = int.Parse(R.Groups["code"].Value, CultureInfo.InvariantCulture);

                return new LogEvent { Kind = LogKind.Disconnect, Code = Code, Label = Reason(Code).Label };
            }

            if (Line.IndexOf("NetworkClient:Remove", StringComparison.Ordinal) >= 0) return new LogEvent { Kind = LogKind.Clean };

            return new LogEvent();
        }

        // Log file names look like "<version>_<yyyyMMdd>T<HHmmss>Z_Player_<5 hex>_last.log": the time is the UTC start of that client. The hex part is NOT a process id.
        private static readonly Regex FileStamp = new Regex(@"_(?<t>\d{8}T\d{6})Z_Player_[0-9A-Fa-f]+_last\.log$", RegexOptions.Compiled);

        public static bool TryLogStart(string FileName, out DateTime StartUtc)
        {
            StartUtc = default;
            Match M = FileStamp.Match(FileName ?? "");

            return M.Success && DateTime.TryParseExact(M.Groups["t"].Value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out StartUtc);
        }

        // The first timestamped line of a log, to the millisecond ("2026-12-09T17:26:00.314Z,0.314495,..."). More exact than the file name, which only has whole seconds.
        private static readonly Regex LineTime = new Regex(@"^(?<t>\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?)Z,", RegexOptions.Compiled);

        public static bool TryLineTime(string Line, out DateTime Utc)
        {
            Utc = default;
            Match M = LineTime.Match(Line ?? "");

            return M.Success && DateTime.TryParse(M.Groups["t"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out Utc);
        }

        // Maps processes to log files by when they started. A log is created a moment after its process (about 0.3 s for Roblox), so a file counts for a process when it
        // appeared between 2 s before and 15 s after the process start. If as many processes as candidate files are waiting, they pair up in time order (so two clients
        // started a moment apart cannot swap logs). Otherwise only a pair that is the single candidate for both sides is matched; anything unclear stays unmapped,
        // because a wrong mapping would act on the wrong account.
        public static Dictionary<string, string> MatchLogs(IDictionary<string, DateTime> ProcStartsUtc, IDictionary<string, DateTime> FileStartsUtc, double BeforeSeconds = 2, double AfterSeconds = 15)
        {
            bool Fits(DateTime Proc, DateTime File) { double D = (File - Proc).TotalSeconds; return D >= -BeforeSeconds && D <= AfterSeconds; }

            var Map = new Dictionary<string, string>();
            var Procs = ProcStartsUtc.OrderBy(P => P.Value).ToList();
            var Files = FileStartsUtc.Where(F => ProcStartsUtc.Any(P => Fits(P.Value, F.Value))).OrderBy(F => F.Value).ToList();

            if (Procs.Count == 0 || Files.Count == 0) return Map;

            if (Procs.Count == Files.Count)
            {
                for (int n = 0; n < Procs.Count; n++)
                    if (Fits(Procs[n].Value, Files[n].Value) && (n == 0 || Files[n].Value != Files[n - 1].Value) && (n == Files.Count - 1 || Files[n].Value != Files[n + 1].Value)) Map[Procs[n].Key] = Files[n].Key;

                return Map;
            }

            foreach (var P in Procs)
            {
                var Mine = Files.Where(F => Fits(P.Value, F.Value)).ToList();

                if (Mine.Count == 1 && Procs.Count(Q => Fits(Q.Value, Mine[0].Value)) == 1) Map[P.Key] = Mine[0].Key;
            }

            return Map;
        }

        // ---------- recovery decisions ----------

        public static int CountWithin(IEnumerable<DateTime> Times, DateTime Now, TimeSpan Span) => Times == null ? 0 : Times.Count(T => Now - T <= Span && Now - T >= TimeSpan.Zero);

        public static double Backoff(int AttemptsSoFar) => Math.Min(RejoinCapSeconds, RejoinBaseSeconds * Math.Pow(2, Math.Max(0, Math.Min(AttemptsSoFar, 20))));

        public class Decision { public bool Act, SameServer, Limit; public double DelaySeconds; public string Why; } // Limit: stopped by a cap (worth an alert), not by a rule or setting

        public class RejoinFacts
        {
            public bool Enabled, Paused, MultiRoblox, Orphan, HasPlace;
            public int Code;
            public int IncidentAttempts, DailyAttempts;
        }

        public static Decision DecideRejoin(RejoinFacts F)
        {
            Decision No(string Why, bool Limit = false) => new Decision { Why = Why, Limit = Limit };

            if (!F.Enabled) return No("Auto-rejoin is off");
            if (F.Paused) return No("Automatic recovery is paused");
            if (F.Orphan) return No("This client is not linked to an account");
            if (!F.MultiRoblox) return No("Multi Roblox is off");
            if (!F.HasPlace) return No("The place is not known");

            ReasonInfo R = Reason(F.Code);

            if (R.Verdict == Verdict.Never) return No(F.Code > 0 ? "this reason is never rejoined automatically" : "there is no disconnect reason");
            if (F.DailyAttempts >= RejoinMaxPerDay) return No("Daily limit of " + RejoinMaxPerDay + " rejoins reached", true);
            if (F.IncidentAttempts >= RejoinMaxPerIncident) return No("Gave up after " + RejoinMaxPerIncident + " attempts", true);

            return new Decision { Act = true, SameServer = R.Verdict == Verdict.RejoinSame, DelaySeconds = Backoff(F.IncidentAttempts), Why = R.Label };
        }

        public class RelaunchFacts
        {
            public bool Enabled, Paused, MultiRoblox, Orphan, HasTarget, ClosedByUs, RecoveryPending;
            public ExitKind Kind;
            public int Code;            // last disconnect reason seen in the log, 0 when none
            public int DelaySeconds;    // from settings
            public int MaxPerHour, AttemptsLastHour;
        }

        public static Decision DecideRelaunch(RelaunchFacts F)
        {
            Decision No(string Why, bool Limit = false) => new Decision { Why = Why, Limit = Limit };

            if (!F.Enabled) return No("Relaunch after crash is off");
            if (F.Paused) return No("Automatic recovery is paused");
            if (F.Orphan) return No("This client is not linked to an account");
            if (F.ClosedByUs || F.Kind != ExitKind.Crashed) return No("It was not a crash");
            if (F.RecoveryPending) return No("A rejoin is already scheduled");
            if (!F.MultiRoblox) return No("Multi Roblox is off");
            if (!F.HasTarget) return No("The place it was launched with is not known");
            if (F.Code > 0 && Reason(F.Code).Verdict == Verdict.Never) return No("this reason is never relaunched automatically");
            if (F.AttemptsLastHour >= Math.Max(1, Math.Min(F.MaxPerHour, RelaunchMaxPerHourLimit))) return No("Hourly limit of " + F.MaxPerHour + " relaunches reached", true);

            return new Decision { Act = true, DelaySeconds = Math.Max(0, F.DelaySeconds), Why = "crashed" };
        }

        // ---------- checks ----------

        public static void SelfCheck()
        {
            void Ok(bool C, string What) { if (!C) throw new InvalidOperationException("ClientLogic self-check failed: " + What); }

            DateTime T0 = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
            var Owners = new Dictionary<string, long> { ["111"] = 1, ["222"] = 2 };
            Intent I1 = new Intent { UserId = 1, At = T0 }, I2 = new Intent { UserId = 2, At = T0.AddSeconds(1) };

            // binding
            Ok(BindProcess(T0.AddSeconds(3), "222", Owners, new[] { I1 }, T0.AddSeconds(5)).UserId == 2, "tracker id wins over intents");
            Ok(BindProcess(T0.AddSeconds(3), null, Owners, new[] { I1 }, T0.AddSeconds(5)).Kind == BindKind.Intent, "one intent binds");
            Ok(BindProcess(T0.AddSeconds(3), null, Owners, new[] { I1, I2 }, T0.AddSeconds(5)).Kind == BindKind.Orphan, "two accounts is ambiguous");
            Ok(BindProcess(T0.AddSeconds(3), null, Owners, new[] { I1, new Intent { UserId = 1, At = T0.AddSeconds(2) } }, T0.AddSeconds(5)).Used.At == T0.AddSeconds(2), "same account twice uses the newest");
            Ok(BindProcess(T0.AddSeconds(3), null, Owners, new[] { I1 }, T0.AddSeconds(IntentTtlSeconds + 1)).Kind == BindKind.Orphan, "expired intent");
            Ok(BindProcess(T0.AddSeconds(-30), null, Owners, new[] { I1 }, T0.AddSeconds(5)).Kind == BindKind.Orphan, "process started long before the intent");
            Ok(BindProcess(T0.AddSeconds(-1), null, Owners, new[] { I1 }, T0.AddSeconds(5)).Kind == BindKind.Intent, "small clock skew is tolerated");
            Ok(BindProcess(T0.AddSeconds(80), null, Owners, new[] { I1 }, T0.AddSeconds(85)).Kind == BindKind.Orphan, "process started far after the intent");
            Ok(BindProcess(T0, "999", Owners, null, T0).Kind == BindKind.Orphan, "unknown tracker id and no intents");

            // frame rate setting
            const string Fps = "<a>\n<int name=\"FramerateCap\">-1</int>\n</a>";
            Ok(ReadFpsCap(Fps) == -1 && ReadFpsCap(WithFpsCap(Fps, 60)) == 60 && WithFpsCap(WithFpsCap(Fps, 60), -1) == Fps, "frame rate cap is changed and restored");
            Ok(ReadFpsCap("<a/>") == null && ReadFpsCap(null) == null && WithFpsCap("<a/>", 60) == "<a/>", "no frame rate entry: nothing is added");

            // exit classification
            ExitKind K(double Life, LogSignal S = LogSignal.None, bool Ours = false, bool Sup = false, bool Rep = false) => ClassifyExit(new ExitFacts { LifetimeSeconds = Life, Signal = S, ClosedByUs = Ours, Superseded = Sup, ReplacedByOtherLaunch = Rep });
            Ok(K(10) == ExitKind.Crashed, "early vanish is a crash");
            Ok(K(500) == ExitKind.Exited, "late vanish is an exit");
            Ok(K(500, LogSignal.Disconnected) == ExitKind.Crashed, "disconnect is a crash");
            Ok(K(500, LogSignal.Clean) == ExitKind.Closed, "clean shutdown is closed");
            Ok(K(10, LogSignal.Clean) == ExitKind.Closed, "clean shutdown beats the early rule");
            Ok(K(10, LogSignal.Disconnected, Ours: true) == ExitKind.Closed, "our own close is closed");
            Ok(K(10, Sup: true) == ExitKind.Closed && K(10, Rep: true) == ExitKind.Closed, "superseded and replaced are closed");
            Ok(K(CrashWindowSeconds) == ExitKind.Exited && K(CrashWindowSeconds - 0.1) == ExitKind.Crashed, "the 120 s boundary");

            // reasons and log lines
            Ok(Reason(277).Verdict == Verdict.RejoinSame && Reason(279).Verdict == Verdict.RejoinPlace, "transient reasons");
            Ok(Reason(267).Verdict == Verdict.Never && Reason(273).Verdict == Verdict.Never && Reason(268).Verdict == Verdict.Never, "kicks never rejoin");
            Ok(Reason(999).Verdict == Verdict.Never && Reason(0).Verdict == Verdict.Never, "unknown never rejoins");
            LogEvent J = ParseLine("2026-12-09T17:26:02.096Z,2.096833,3c88,6 [FLog::Output] ! Joining game 'FAC3E68F-3be9-4674-9188-b4d3285b45ee' place 107778070777162 at 10.0.0.1");
            Ok(J.Kind == LogKind.Join && J.PlaceId == 107778070777162 && J.JobId == "fac3e68f-3be9-4674-9188-b4d3285b45ee", "join line");
            Ok(ParseLine("2026-12-09T17:31:41.580Z,341.580475,43c8,7 [FLog::Network] NetworkClient:Remove").Kind == LogKind.Clean, "clean line");
            Ok(ParseLine("2026-12-09T17:31:38.327Z,338.327057,43c8,6,Info [DFLog::NetworkClient] Client:Disconnect").Kind == LogKind.None, "plain Client:Disconnect is not a reason");
            Ok(ParseLine("[FLog::Network] Sending disconnect with reason: 277").Code == 277, "reason line (sending)");
            Ok(ParseLine("[FLog::Network] Disconnection Notification. Reason: 273").Code == 273, "reason line (notification)");
            Ok(ParseLine("[FLog::Output] Teleported to place 1234 reason 500").Kind == LogKind.None, "reason words without disconnect are ignored");
            Ok(ParseLine(null).Kind == LogKind.None && ParseLine(new string('x', 5000)).Kind == LogKind.None, "empty and oversized lines");

            // log file names and mapping
            Ok(TryLogStart("0.750.0.7502041_20261209T172600Z_Player_53490_last.log", out DateTime Ls) && Ls == new DateTime(2026, 12, 9, 17, 26, 0, DateTimeKind.Utc), "log file time");
            Ok(!TryLogStart("0.750.0.7502041_20261209T172600Z_Player_53490_CrashHandler_last.log", out _), "crash handler files are not player logs");
            Dictionary<string, DateTime> At(params double[] Secs) => Secs.Select((V, n) => new { V, n }).ToDictionary(X => "x" + X.n, X => T0.AddSeconds(X.V));
            var M2 = MatchLogs(new Dictionary<string, DateTime> { ["x0"] = T0, ["x1"] = T0.AddSeconds(0.7) }, new Dictionary<string, DateTime> { ["x0"] = T0.AddSeconds(0.75), ["x1"] = T0.AddSeconds(1.5) });
            Ok(M2.Count == 2 && M2["x0"] == "x0" && M2["x1"] == "x1", "two clients a moment apart pair in time order, not by nearest");
            Ok(MatchLogs(At(0), At(100)).Count == 0 && MatchLogs(At(50), At(0)).Count == 0, "outside the window");
            Ok(MatchLogs(At(0), At(0.3)).Count == 1, "one process, one log");
            Ok(MatchLogs(At(0, 5), At(5.3)).Count == 0, "a process without a log makes a lone file ambiguous");
            Ok(MatchLogs(At(0), At(1, 5)).Count == 0, "two candidate files for one process is ambiguous");
            Ok(MatchLogs(At(0, 0.5), At(1, 1)).Count == 0, "two logs with the same time cannot be told apart");
            var M3 = MatchLogs(At(0, 30), At(0.3, 30.3, -100));
            Ok(M3.Count == 2 && M3["x0"] == "x0" && M3["x1"] == "x1", "an unrelated old log is ignored");
            Ok(TryLineTime("2026-12-09T17:26:00.314Z,0.314495,43c8,6,Warning [FLog::X] y", out DateTime Lt) && Lt == new DateTime(2026, 12, 9, 17, 26, 0, 314, DateTimeKind.Utc), "first line time");
            Ok(!TryLineTime("[FLog::Output] All use of Roblox services", out _) && !TryLineTime(null, out _), "header line has no time");

            // backoff and counting
            Ok(Backoff(0) == 5 && Backoff(1) == 10 && Backoff(2) == 20 && Backoff(5) == 160 && Backoff(6) == 300 && Backoff(40) == 300, "backoff 5 s doubling, capped at 300 s");
            Ok(CountWithin(new[] { T0, T0.AddMinutes(-30), T0.AddMinutes(-90) }, T0, TimeSpan.FromHours(1)) == 2, "counts inside the window");

            RejoinFacts R(Action<RejoinFacts> Edit = null) { var F = new RejoinFacts { Enabled = true, MultiRoblox = true, HasPlace = true, Code = 277 }; Edit?.Invoke(F); return F; }
            Ok(DecideRejoin(R()).Act && DecideRejoin(R()).SameServer && DecideRejoin(R()).DelaySeconds == 5, "rejoin on a lost connection");
            Ok(!DecideRejoin(R(F => F.Code = 279)).SameServer && DecideRejoin(R(F => F.Code = 279)).Act, "place-only rejoin");
            Ok(!DecideRejoin(R(F => F.Enabled = false)).Act, "rejoin off by default path");
            Ok(!DecideRejoin(R(F => F.Paused = true)).Act, "kill switch");
            Ok(!DecideRejoin(R(F => F.Orphan = true)).Act, "no rejoin for orphans");
            Ok(!DecideRejoin(R(F => F.MultiRoblox = false)).Act, "no rejoin without Multi Roblox");
            Ok(!DecideRejoin(R(F => F.Code = 267)).Act && !DecideRejoin(R(F => F.Code = 273)).Act && !DecideRejoin(R(F => F.Code = 0)).Act && !DecideRejoin(R(F => F.Code = 12345)).Act, "kicks, unknown and missing reasons never rejoin");
            Ok(DecideRejoin(R(F => F.IncidentAttempts = 4)).DelaySeconds == 80, "fifth attempt waits 80 s");
            Ok(!DecideRejoin(R(F => F.IncidentAttempts = 5)).Act, "incident cap");
            Ok(!DecideRejoin(R(F => F.DailyAttempts = 20)).Act && DecideRejoin(R(F => F.DailyAttempts = 19)).Act, "daily cap");
            Ok(DecideRejoin(R(F => F.IncidentAttempts = 5)).Limit && DecideRejoin(R(F => F.DailyAttempts = 20)).Limit && !DecideRejoin(R(F => F.Code = 267)).Limit && !DecideRejoin(R(F => F.Enabled = false)).Limit, "only caps are flagged as limits (alert-worthy), rules and settings are not");

            RelaunchFacts L(Action<RelaunchFacts> Edit = null) { var F = new RelaunchFacts { Enabled = true, MultiRoblox = true, HasTarget = true, Kind = ExitKind.Crashed, DelaySeconds = 15, MaxPerHour = 3 }; Edit?.Invoke(F); return F; }
            Ok(DecideRelaunch(L()).Act && DecideRelaunch(L()).DelaySeconds == 15, "relaunch after a crash");
            Ok(!DecideRelaunch(L(F => F.Enabled = false)).Act && !DecideRelaunch(L(F => F.Paused = true)).Act, "relaunch off and kill switch");
            Ok(!DecideRelaunch(L(F => F.Orphan = true)).Act, "no relaunch for orphans");
            Ok(!DecideRelaunch(L(F => F.Kind = ExitKind.Closed)).Act && !DecideRelaunch(L(F => F.Kind = ExitKind.Exited)).Act && !DecideRelaunch(L(F => F.ClosedByUs = true)).Act, "no relaunch for closed or exited clients");
            Ok(!DecideRelaunch(L(F => F.Code = 267)).Act && DecideRelaunch(L(F => F.Code = 277)).Act, "kick reason blocks relaunch");
            Ok(!DecideRelaunch(L(F => F.AttemptsLastHour = 3)).Act && DecideRelaunch(L(F => F.AttemptsLastHour = 2)).Act, "hourly cap");
            Ok(!DecideRelaunch(L(F => F.HasTarget = false)).Act && !DecideRelaunch(L(F => F.RecoveryPending = true)).Act && !DecideRelaunch(L(F => F.MultiRoblox = false)).Act, "other blockers");
        }
    }
}
