using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    // Wave launching, planning half. Pure: no I/O, no Account, no clocks, no threads, so it can be checked in isolation (SelfCheck below).
    // LaunchRunner is the executor that turns a Plan into real launches through the existing Account.JoinServer path.
    //
    // Shape of a plan: accounts are ordered by priority (highest first, ties keep the order they were given), cut into waves of at most
    // Concurrency accounts, launches inside a wave start Stagger seconds apart, and the next wave begins DelaySeconds after the last launch of
    // the previous one. The ETA is therefore a lower bound: it does not include the time Roblox itself needs to answer each request.
    public static class LaunchPlanner
    {
        public const int MaxAccounts = 50, MinConcurrency = 1, MaxConcurrency = 10;
        public const double MinDelay = 0.5, MaxDelay = 300, Stagger = 0.5;

        public sealed class Options
        {
            public int Concurrency = 1;
            public double DelaySeconds = 8;
            public bool SkipRunning = true;
        }

        // RunningReason: null when the account is not running; otherwise why it is considered running ("in game"). The caller decides what
        // "running" means, so presence data today and process tracking later (Batch B) plug in without touching the planner.
        public sealed class Candidate
        {
            public long UserId;
            public string Name;
            public int Priority;
            public string RunningReason;
        }

        public sealed class Entry { public long UserId; public string Name; public int Priority, Wave, Slot; public double StartAt; } // Wave is 1-based, StartAt in seconds from Start
        public sealed class Skip { public long UserId; public string Name, Reason; }

        public sealed class Plan
        {
            public List<Entry> Entries = new List<Entry>();
            public List<Skip> Skipped = new List<Skip>();
            public int WaveCount;
            public double EtaSeconds;      // when the last launch begins, counted from pressing Start
            public string Explanation = string.Empty;
            public string Error;           // set when the options or the input are unusable; Entries is then empty
        }

        public static Plan Build(IEnumerable<Candidate> Candidates, Options O)
        {
            Plan P = new Plan();

            if (O == null) return Fail(P, "Missing launch options.");
            if (O.Concurrency < MinConcurrency || O.Concurrency > MaxConcurrency) return Fail(P, $"Clients per wave must be {MinConcurrency} to {MaxConcurrency}.");
            if (double.IsNaN(O.DelaySeconds) || O.DelaySeconds < MinDelay || O.DelaySeconds > MaxDelay) return Fail(P, $"The delay must be {Num(MinDelay)} to {Num(MaxDelay)} seconds.");

            // the same account twice would be two launches of one login; the first mention wins
            List<Candidate> Input = (Candidates ?? Enumerable.Empty<Candidate>()).Where(c => c != null).GroupBy(c => c.UserId).Select(g => g.First()).ToList();
            List<Candidate> Todo = new List<Candidate>();

            foreach (Candidate C in Input)
            {
                if (O.SkipRunning && C.RunningReason != null) P.Skipped.Add(new Skip { UserId = C.UserId, Name = C.Name, Reason = "Already " + C.RunningReason });
                else Todo.Add(C);
            }

            // OrderByDescending is stable, so equal priorities keep the order the caller gave
            List<Candidate> Ordered = Todo.OrderByDescending(c => c.Priority).ToList();

            foreach (Candidate C in Ordered.Skip(MaxAccounts))
                P.Skipped.Add(new Skip { UserId = C.UserId, Name = C.Name, Reason = $"Over the {MaxAccounts}-account limit for one run" });

            Ordered = Ordered.Take(MaxAccounts).ToList();

            double T = 0;
            int Wave = 0;

            for (int i = 0; i < Ordered.Count; i += O.Concurrency)
            {
                Wave++;

                int N = Math.Min(O.Concurrency, Ordered.Count - i);

                for (int s = 0; s < N; s++)
                    P.Entries.Add(new Entry { UserId = Ordered[i + s].UserId, Name = Ordered[i + s].Name, Priority = Ordered[i + s].Priority, Wave = Wave, Slot = s, StartAt = Math.Round(T + s * Stagger, 1) });

                P.EtaSeconds = Math.Round(T + (N - 1) * Stagger, 1);
                T += (N - 1) * Stagger + O.DelaySeconds;
            }

            P.WaveCount = Wave;
            P.Explanation = Explain(P, Input.Count, O);

            return P;
        }

        private static Plan Fail(Plan P, string Error)
        {
            P.Error = Error;
            P.Explanation = Error;

            return P;
        }

        private static string Explain(Plan P, int Requested, Options O)
        {
            List<string> L = new List<string>();
            int N = P.Entries.Count;

            if (N == 0) L.Add(Requested == 0 ? "No accounts were chosen, so nothing will launch." : "Nothing will launch: every chosen account is skipped.");
            else
            {
                L.Add($"{N} {(N == 1 ? "account" : "accounts")} will launch in {P.WaveCount} {(P.WaveCount == 1 ? "wave" : "waves")} of up to {O.Concurrency}, highest priority first (equal priorities keep the order of the account list).");

                if (O.Concurrency > 1) L.Add($"Launches inside a wave start {Num(Stagger)} s apart.");

                if (P.WaveCount > 1) L.Add($"The next wave starts {Num(O.DelaySeconds)} s after the last launch of the previous wave.");

                if (P.EtaSeconds > 0) L.Add($"The last launch begins about {Duration(P.EtaSeconds)} after you press Start, plus the time Roblox takes to answer each launch.");
            }

            int Running = P.Skipped.Count(s => s.Reason.StartsWith("Already", StringComparison.Ordinal));
            int Over = P.Skipped.Count - Running;

            if (Running > 0) L.Add($"{Running} {(Running == 1 ? "account is" : "accounts are")} skipped because {(Running == 1 ? "it is" : "they are")} already running.");
            if (Over > 0) L.Add($"{Over} {(Over == 1 ? "account is" : "accounts are")} not scheduled: a run is limited to {MaxAccounts} accounts.");

            L.Add("If Roblox rate-limits a launch the run waits longer, retries once, then stops.");

            return string.Join(" ", L);
        }

        private static string Num(double V) => V.ToString("0.#", CultureInfo.InvariantCulture);

        public static string Duration(double Seconds)
        {
            if (Seconds < 60) return Num(Seconds) + " s";

            int S = (int)Math.Round(Seconds);

            return S / 60 + " min" + (S % 60 == 0 ? "" : " " + S % 60 + " s");
        }

        // ---- backoff, also pure: the executor feeds it what each launch returned ----

        public enum Outcome { Success, AccountProblem, RateLimited, Error }

        // Account.JoinServer reports with text ("Success" or "ERROR: ..."); the 429 case arrives inside it as "[429 TooManyRequests]".
        public static Outcome Classify(string Result)
        {
            if (string.IsNullOrEmpty(Result)) return Outcome.Error;
            if (Result.StartsWith("Success", StringComparison.Ordinal)) return Outcome.Success;
            if (Result.Contains("[429") || Result.IndexOf("TooManyRequests", StringComparison.OrdinalIgnoreCase) >= 0 || Result.IndexOf("too many requests", StringComparison.OrdinalIgnoreCase) >= 0) return Outcome.RateLimited;
            if (Result.Contains("Couldn't reach Roblox")) return Outcome.Error; // network trouble, not a problem with the account
            if (Result.Contains("Session Expired") || Result.Contains("Invalid Authentication Ticket") || Result.Contains("already being launched")) return Outcome.AccountProblem;

            return Outcome.Error;
        }

        private static readonly Regex PrivateCode = new Regex(@"[?&]privateServerLinkCode=([0-9A-Za-z_\-]{1,64})(?:[&#\s]|$)", RegexOptions.IgnoreCase);
        public static bool HasPrivateCode(string Text) => Text != null && Text.IndexOf("privateServerLinkCode", StringComparison.OrdinalIgnoreCase) >= 0;

        // A Place ID or a Roblox game link; 0 when it is neither.
        public static long ParsePlace(string Text)
        {
            Text = (Text ?? string.Empty).Trim();

            Match M = Regex.Match(Text, @"^(?:https?://)?(?:[\w-]+\.)*roblox\.com/(?:[\w-]+/)?games/(\d+)(?:[/?#]|$)", RegexOptions.IgnoreCase);

            if (!M.Success) M = Regex.Match(Text, @"^(?:(?:https?://)?(?:[\w-]+\.)*roblox\.com/|roblox:).*?\bplaceId=(\d+)(?:[&#]|$)", RegexOptions.IgnoreCase);
            if (!M.Success) M = Regex.Match(Text, @"^([0-9]+)$");

            if (HasPrivateCode(Text) && !PrivateCode.IsMatch(Text)) return 0; // a broken private link must not become a public launch

            return M.Success && long.TryParse(M.Groups[1].Value, out long Place) && Place <= 9007199254740991L ? Place : 0;
        }

        // The clean form of a private server link, or null when the text has no readable private server code.
        public static string PrivateLink(string Text)
        {
            long Place = ParsePlace(Text);
            Match M = PrivateCode.Match(Text ?? string.Empty);

            return Place > 0 && M.Success ? $"https://www.roblox.com/games/{Place}/?privateServerLinkCode={M.Groups[1].Value}" : null;
        }

        // JoinServer's text for the modern window: no "ERROR:", and no token wording when the token request itself failed (the reason is then on the second line).
        public static string Reason(string Result)
        {
            string[] Lines = (Result ?? string.Empty).Split(new[] { '\n' }, 2);

            if (Lines[0].Contains("Invalid X-CSRF-Token") && Lines.Length == 2 && Lines[1].Trim().Length > 0) return Lines[1].Trim();

            return Lines[0].Replace("ERROR:", string.Empty).Trim();
        }

        // Extra seconds to wait before the next launch. Rate limits back off hard, other errors gently, a good launch relaxes it again;
        // a bad login says nothing about Roblox's mood, so it leaves the penalty alone.
        public static double NextPenalty(Outcome O, double Current)
        {
            switch (O)
            {
                case Outcome.RateLimited: return Math.Min(MaxDelay, Math.Max(30, Current * 2));
                case Outcome.Error: return Math.Min(MaxDelay, Math.Max(5, Current * 2));
                case Outcome.Success: return Current / 2 < 1 ? 0 : Current / 2;
                default: return Current;
            }
        }

        // ---- self check: throws on the first failed assertion (run by the test harness, not at runtime) ----

        private static void Assert(bool Ok, string What) { if (!Ok) throw new InvalidOperationException("LaunchPlanner self-check failed: " + What); }

        private static List<Candidate> Make(int Count, Func<int, int> Priority = null, Func<int, string> Running = null) =>
            Enumerable.Range(1, Count).Select(i => new Candidate { UserId = i, Name = "acc" + i, Priority = Priority?.Invoke(i) ?? 0, RunningReason = Running?.Invoke(i) }).ToList();

        public static void SelfCheck()
        {
            // concurrency caps the wave size; 10 accounts at 3 per wave = 4 waves of 3,3,3,1
            Plan P = Build(Make(10), new Options { Concurrency = 3, DelaySeconds = 8 });
            Assert(P.Error == null && P.Entries.Count == 10 && P.WaveCount == 4, "wave count");
            Assert(Enumerable.Range(1, 4).Select(w => P.Entries.Count(e => e.Wave == w)).SequenceEqual(new[] { 3, 3, 3, 1 }), "wave sizes");
            Assert(P.Entries.All(e => P.Entries.Count(x => x.Wave == e.Wave) <= 3), "never more than the cap in a wave");

            // delay: wave 2 starts Delay after the last launch of wave 1 (slots at 0, .5, 1 -> wave 2 at 1 + 8)
            Assert(P.Entries.Where(e => e.Wave == 1).Select(e => e.StartAt).SequenceEqual(new[] { 0.0, 0.5, 1.0 }), "stagger inside a wave");
            Assert(P.Entries.First(e => e.Wave == 2).StartAt == 9.0, "delay between waves");
            Assert(P.EtaSeconds == P.Entries.Max(e => e.StartAt), "eta is the last start");

            // one at a time: launches are exactly Delay apart
            P = Build(Make(3), new Options { Concurrency = 1, DelaySeconds = 2.5 });
            Assert(P.Entries.Select(e => e.StartAt).SequenceEqual(new[] { 0.0, 2.5, 5.0 }), "sequential delay");

            // limits of the options
            Assert(Build(Make(1), new Options { Concurrency = 0 }).Error != null, "concurrency 0 refused");
            Assert(Build(Make(1), new Options { Concurrency = 11 }).Error != null, "concurrency 11 refused");
            Assert(Build(Make(1), new Options { DelaySeconds = 0.4 }).Error != null, "delay under 0.5 refused");
            Assert(Build(Make(1), new Options { DelaySeconds = 300.5 }).Error != null, "delay over 300 refused");
            Assert(Build(Make(1), new Options { Concurrency = 10, DelaySeconds = 0.5 }).Error == null, "edge values accepted");
            Assert(Build(Make(1), new Options { DelaySeconds = double.NaN }).Error != null, "NaN delay refused");

            // running accounts are skipped, with a reason, and only when asked
            P = Build(Make(4, null, i => i % 2 == 0 ? "in game" : null), new Options());
            Assert(P.Entries.Select(e => e.UserId).SequenceEqual(new long[] { 1, 3 }), "running skipped");
            Assert(P.Skipped.Count == 2 && P.Skipped.All(s => s.Reason == "Already in game"), "skip reason");
            Assert(P.Explanation.Contains("2 accounts are skipped because they are already running"), "skip explanation");
            Assert(Build(Make(4, null, i => "in game"), new Options { SkipRunning = false }).Entries.Count == 4, "skip can be turned off");
            P = Build(Make(2, null, i => "in game"), new Options());
            Assert(P.Entries.Count == 0 && P.Explanation.StartsWith("Nothing will launch"), "all skipped");

            // higher priority first, ties keep the given order
            P = Build(Make(5, i => i == 4 ? 10 : i == 2 ? 5 : 0), new Options { Concurrency = 2 });
            Assert(P.Entries.Select(e => e.UserId).SequenceEqual(new long[] { 4, 2, 1, 3, 5 }), "priority order");
            Assert(P.Entries[0].Wave == 1 && P.Entries[1].Wave == 1 && P.Entries[2].Wave == 2, "priority fills waves in order");

            // 50 launches per run; the rest are reported, not silently dropped, and the lowest priorities are the ones cut
            P = Build(Make(60, i => i > 55 ? 3 : 0), new Options { Concurrency = 10 });
            Assert(P.Entries.Count == 50 && P.Skipped.Count == 10, "50-account limit");
            Assert(P.Entries.Take(5).All(e => e.UserId > 55), "priority survives the cut");
            Assert(P.Skipped.All(s => s.Reason.Contains("50-account limit")) && P.Explanation.Contains("limited to 50"), "limit explained");
            Assert(Build(Make(50), new Options()).Skipped.Count == 0, "exactly 50 is fine");
            Assert(Build(Make(60, null, i => i <= 20 ? "in game" : null), new Options()).Entries.Count == 40, "running accounts do not count toward the limit");

            // duplicates and empty input
            Assert(Build(new[] { new Candidate { UserId = 7, Name = "a" }, new Candidate { UserId = 7, Name = "b" } }, new Options()).Entries.Count == 1, "duplicate account");
            P = Build(new List<Candidate>(), new Options());
            Assert(P.Error == null && P.Entries.Count == 0 && P.Explanation.Contains("nothing will launch"), "empty input");

            // explanation text names the numbers it is based on
            P = Build(Make(7), new Options { Concurrency = 3, DelaySeconds = 12 });
            Assert(P.Explanation.Contains("7 accounts will launch in 3 waves of up to 3"), "explanation counts");
            Assert(P.Explanation.Contains("12 s after the last launch"), "explanation delay");
            Assert(Build(Make(1), new Options()).Explanation.Contains("1 account will launch in 1 wave"), "singular wording");

            // durations
            Assert(Duration(8) == "8 s" && Duration(0.5) == "0.5 s" && Duration(90) == "1 min 30 s" && Duration(120) == "2 min", "duration text");

            // backoff
            Assert(Classify("Success") == Outcome.Success, "classify success");
            Assert(Classify("ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n[429 TooManyRequests] x") == Outcome.RateLimited, "classify 429");
            Assert(Classify("ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\n[401 Unauthorized] x") == Outcome.AccountProblem, "classify expired");
            Assert(Classify("ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\nCouldn't reach Roblox (network error or timeout).") == Outcome.Error, "classify network");
            Assert(Classify("ERROR: Invalid Authentication Ticket, re-add the account") == Outcome.AccountProblem, "classify ticket");
            Assert(Reason("ERROR: Account Session Expired, re-add the account or try again. (Invalid X-CSRF-Token)\nCouldn't reach Roblox (network error or timeout).") == "Couldn't reach Roblox (network error or timeout)." && Reason("ERROR: Failed to launch: boom") == "Failed to launch: boom", "modern wording");
            foreach (string Good in new[] { "920587237", " 920587237 ", "https://www.roblox.com/games/920587237/Adopt-Me", "roblox.com/games/920587237", "https://www.roblox.com/de/games/920587237?privateServerLinkCode=1", "https://www.roblox.com/games/start?placeId=920587237&x=1", "roblox://placeId=920587237" }) Assert(ParsePlace(Good) == 920587237, "place " + Good);
            foreach (string Bad in new[] { null, "", "0", "-5", "abc1", "1.5", "12 34", "920587237abc", "99999999999999999999", "https://www.roblox.com/games/5?privateServerLinkCode=", "https://www.roblox.com/games/5?privateserverlinkcode=1.", "https://evil.example/games/5", "https://evilroblox.com/games/5", "https://evil.example/?u=roblox.com/games/5" }) Assert(ParsePlace(Bad) == 0, "not a place " + Bad);
            foreach (string Good in new[] { "https://www.roblox.com/games/5/A-Game?privateServerLinkCode=1a-_", "roblox.com/games/5?privateServerLinkCode=1a-_", "https://web.roblox.com/de/games/5/x?a=1&privateServerLinkCode=1a-_&foo=1#x", "https://www.roblox.com/games/5/A-Game?PRIVATESERVERLINKCODE=1a-_" }) Assert(PrivateLink(Good) == "https://www.roblox.com/games/5/?privateServerLinkCode=1a-_", "private " + Good);
            foreach (string Bad in new[] { null, "5", "https://www.roblox.com/games/5", "https://www.roblox.com/games/5?privateServerLinkCode=", "https://evil.example/games/5?privateServerLinkCode=1" }) Assert(PrivateLink(Bad) == null, "not private " + Bad);
            Assert(Classify("ERROR: Failed to launch: boom") == Outcome.Error && Classify(null) == Outcome.Error, "classify other");
            Assert(NextPenalty(Outcome.RateLimited, 0) == 30 && NextPenalty(Outcome.RateLimited, 30) == 60 && NextPenalty(Outcome.RateLimited, 200) == MaxDelay, "rate limit backoff doubles to the cap");
            Assert(NextPenalty(Outcome.Error, 0) == 5 && NextPenalty(Outcome.Error, 5) == 10, "error backoff");
            Assert(NextPenalty(Outcome.AccountProblem, 12) == 12 && NextPenalty(Outcome.Success, 12) == 6 && NextPenalty(Outcome.Success, 1) == 0, "penalty relaxes only on success");
        }
    }
}
