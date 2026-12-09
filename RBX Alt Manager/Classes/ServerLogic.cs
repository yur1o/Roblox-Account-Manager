using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    // Pure logic for server scoring, the per-place blacklist and the visit history. No I/O: ServerHistory stores it, SelfCheck() proves it.
    public static class ServerLogic
    {
        public const string Joined = "joined", Failed = "failed", Disconnected = "disconnected";

        public const int KeepPerPlace = 200;          // visits kept per place
        public const int MaxBlacklist = 500;          // blacklisted job ids per place
        public const int RecentFailMinutes = 10;      // a server that failed this recently is skipped by "hop"
        public const int DedupeSeconds = 300;         // our own join and the Roblox log both report the same visit

        // weights (sum to 1)
        public const double WFree = 0.30, WPing = 0.30, WFps = 0.15, WStability = 0.15, WFailures = 0.10;
        public const double Neutral = 0.5;            // used for any input we do not have

        public static readonly Regex JobPattern = new Regex(@"^[0-9a-fA-F\-]{32,40}$", RegexOptions.Compiled); // a public server's id; private server codes never match

        // Property names are the stored JSON names.
        public class Visit { public string job; public long user; public long at; public string outcome; public string reason; }

        public class Input
        {
            public int Playing, Max;
            public int? Ping;
            public double? Fps;
            public bool Blacklisted;
            public int JoinedCount, DisconnectedCount, FailedCount; // from local history for this server
        }

        public class Result
        {
            public int Score;               // 0..100
            public string Block;            // "full" or "blacklisted" when the score is forced to 0
            public double Free, Ping, Fps, Stability, Failures;
            public string Tip;
        }

        public static Result Score(Input I)
        {
            double Free = I.Max > 0 ? Clamp((I.Max - I.Playing) / (double)I.Max) : Neutral;
            double Ping = I.Ping.HasValue && I.Ping.Value > 0 ? 1 - Clamp(I.Ping.Value / 300.0) : Neutral;
            double Fps = I.Fps.HasValue && I.Fps.Value > 0 ? Clamp(I.Fps.Value / 60.0) : Neutral;
            bool Seen = I.JoinedCount + I.DisconnectedCount + I.FailedCount > 0;
            double Stability = (I.JoinedCount + I.DisconnectedCount) > 0 ? (I.JoinedCount + 1.0) / (I.JoinedCount + I.DisconnectedCount + 2.0) : Neutral;
            double Failures = I.FailedCount > 0 ? Neutral * (1 - Math.Min(I.FailedCount, 3) / 3.0) : Seen ? 1 : Neutral; // any failure ranks below "never visited"

            Result R = new Result { Free = Free, Ping = Ping, Fps = Fps, Stability = Stability, Failures = Failures };

            R.Block = I.Blacklisted ? "blacklisted" : I.Max > 0 && I.Playing >= I.Max ? "full" : null;
            R.Score = R.Block != null ? 0 : (int)Math.Round(100 * (WFree * Free + WPing * Ping + WFps * Fps + WStability * Stability + WFailures * Failures));

            string P(double V, double W, bool Known) => $"{Math.Round(V * 100)}%{(Known ? string.Empty : " (unknown, neutral)")} x {Math.Round(W * 100)}%";

            R.Tip = (R.Block != null ? (R.Block == "full" ? "Full server: score 0.\n" : "Blacklisted: score 0.\n") : string.Empty)
                + "Free slots " + P(Free, WFree, I.Max > 0)
                + "\nPing " + P(Ping, WPing, I.Ping.HasValue && I.Ping.Value > 0)
                + "\nFPS " + P(Fps, WFps, I.Fps.HasValue && I.Fps.Value > 0)
                + "\nStability " + P(Stability, WStability, I.JoinedCount + I.DisconnectedCount > 0)
                + "\nPast failures " + P(Failures, WFailures, Seen)
                + (Seen ? $"\nHistory: {I.JoinedCount} joined, {I.DisconnectedCount} disconnected, {I.FailedCount} failed" : "\nNo visits recorded here");

            return R;
        }

        private static double Clamp(double V) => V < 0 ? 0 : V > 1 ? 1 : V;

        public static Input Counts(IEnumerable<Visit> Visits, string Job, Input Into)
        {
            foreach (Visit V in Visits ?? Enumerable.Empty<Visit>())
            {
                if (V.job != Job) continue;

                if (V.outcome == Joined) Into.JoinedCount++; else if (V.outcome == Disconnected) Into.DisconnectedCount++; else if (V.outcome == Failed) Into.FailedCount++;
            }

            return Into;
        }

        // Why "hop" must not pick this server (null = it may be picked).
        public static string SkipReason(string Job, ICollection<string> Blacklist, IEnumerable<Visit> Visits, long NowUnix)
        {
            if (Blacklist != null && Blacklist.Contains(Job)) return "blacklisted";

            if (Visits != null && Visits.Any(V => V.job == Job && V.outcome == Failed && NowUnix - V.at <= RecentFailMinutes * 60L)) return "failed recently";

            return null;
        }

        // Adds a visit unless the same user already has the same outcome for this server within DedupeSeconds; keeps only the newest KeepPerPlace. Returns whether it was added.
        public static bool AddVisit(List<Visit> List, Visit V)
        {
            if (List.Any(X => X.job == V.job && X.user == V.user && X.outcome == V.outcome && Math.Abs(V.at - X.at) <= DedupeSeconds)) return false;

            List.Add(V);

            if (List.Count > KeepPerPlace) List.RemoveRange(0, List.Count - KeepPerPlace);

            return true;
        }

        public static void SelfCheck()
        {
            void Is(bool C, string What) { if (!C) throw new Exception("ServerLogic self-check failed: " + What); }

            Is(Math.Abs(WFree + WPing + WFps + WStability + WFailures - 1) < 1e-9, "weights sum to 1");

            // nothing known but the player count: neutral for the rest
            Result Plain = Score(new Input { Playing = 5, Max = 10 });

            Is(Plain.Score == (int)Math.Round(100 * (0.30 * 0.5 + 0.30 * 0.5 + 0.15 * 0.5 + 0.15 * 0.5 + 0.10 * 0.5)), "unknown inputs are neutral: " + Plain.Score);
            Is(Plain.Tip.Contains("unknown, neutral"), "tip names the unknown inputs");

            Result Great = Score(new Input { Playing = 1, Max = 10, Ping = 20, Fps = 60, JoinedCount = 5, FailedCount = 0 });
            Result Poor = Score(new Input { Playing = 9, Max = 10, Ping = 280, Fps = 15, JoinedCount = 0, DisconnectedCount = 4, FailedCount = 3 });

            Is(Great.Score > Plain.Score && Plain.Score > Poor.Score, "ordering: " + Great.Score + " " + Plain.Score + " " + Poor.Score);
            Is(Score(new Input { Playing = 10, Max = 10, Ping = 10, Fps = 60 }).Score == 0 && Score(new Input { Playing = 10, Max = 10 }).Block == "full", "full scores 0");
            Is(Score(new Input { Playing = 1, Max = 10, Blacklisted = true, Ping = 10, Fps = 60 }).Score == 0 && Score(new Input { Playing = 1, Max = 10, Blacklisted = true }).Block == "blacklisted", "blacklisted scores 0");
            Is(Score(new Input { Playing = 1, Max = 10, Ping = 20 }).Score > Score(new Input { Playing = 1, Max = 10, Ping = 250 }).Score, "lower ping scores higher");
            Is(Score(new Input { Playing = 1, Max = 10, FailedCount = 2 }).Score < Score(new Input { Playing = 1, Max = 10, JoinedCount = 1 }).Score, "failures lower the score");
            Is(Score(new Input { Playing = 0, Max = 0 }).Score > 0, "unknown capacity is not treated as full");
            Is(Score(new Input { Playing = 3, Max = 10, FailedCount = 1 }).Score < Score(new Input { Playing = 3, Max = 10 }).Score, "a server that failed ranks below one never visited");

            long Now = 1800000000;
            var H = new List<Visit> { new Visit { job = "a", at = Now - 60, outcome = Failed }, new Visit { job = "b", at = Now - 3600, outcome = Failed }, new Visit { job = "c", at = Now - 10, outcome = Joined } };

            Is(SkipReason("a", null, H, Now) == "failed recently", "recent failure skipped");
            Is(SkipReason("b", null, H, Now) == null, "an old failure is forgiven");
            Is(SkipReason("c", null, H, Now) == null, "a good visit is fine");
            Is(SkipReason("c", new HashSet<string> { "c" }, H, Now) == "blacklisted", "blacklist skipped");

            var L = new List<Visit>();

            Is(AddVisit(L, new Visit { job = "x", user = 1, at = Now, outcome = Joined }), "first visit added");
            Is(!AddVisit(L, new Visit { job = "x", user = 1, at = Now + 20, outcome = Joined }), "duplicate within 5 minutes ignored");
            Is(AddVisit(L, new Visit { job = "x", user = 2, at = Now + 20, outcome = Joined }) && AddVisit(L, new Visit { job = "x", user = 1, at = Now + 20, outcome = Disconnected }), "other user or outcome added");

            for (int i = 0; i < 300; i++) AddVisit(L, new Visit { job = "j" + i, user = 1, at = Now + i, outcome = Joined });

            Is(L.Count == KeepPerPlace && L.Last().job == "j299" && L.All(v => v.job != "x"), "history keeps the newest " + KeepPerPlace);

            Input C = Counts(H.Concat(new[] { new Visit { job = "a", outcome = Joined }, new Visit { job = "a", outcome = Disconnected } }), "a", new Input());

            Is(C.FailedCount == 1 && C.JoinedCount == 1 && C.DisconnectedCount == 1, "counts per server");
            Is(JobPattern.IsMatch("3f2504e0-4f89-11d3-9a0c-0305e82c3301") && !JobPattern.IsMatch("privateServerLinkCode=123") && !JobPattern.IsMatch("VIP:abc"), "only public job ids are recorded");
        }
    }
}
