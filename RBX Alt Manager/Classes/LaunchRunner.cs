using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // Wave launching, executing half: takes the plan from LaunchPlanner and performs the launches through the existing Account.JoinServer path.
    // One run at a time. Cancel only stops launches that have not started yet; clients that are already open are never touched.
    // Everything here runs on the UI thread (the awaits resume there), so the state needs no locks.
    public sealed class LaunchRunner
    {
        public const string Queued = "queued", Launching = "launching", Launched = "launched", Skipped = "skipped", Failed = "failed", Cancelled = "cancelled";

        public sealed class Request
        {
            public string Title;                 // "Selected accounts" or the profile's name
            public List<Account> Accounts;       // in the order the caller wants ties kept
            public long PlaceId;
            public string JobId = string.Empty;  // already normalised: a job id, an access code (Vip) or a private server link
            public bool Vip;
            public bool UseSaved;                // Join: an account with its own saved place or server goes there instead
            public LaunchPlanner.Options Options = new LaunchPlanner.Options();
        }

        private sealed class Item
        {
            public Account Acc;
            public string State = Queued, Message;
            public int Wave, Retries;
        }

        // Batch B hook: process tracking (and anything else that knows an account has a client open) registers here. Return a short reason such as
        // "running", or null. Presence ("in game") is always consulted too.
        public static Func<Account, string> ExtraRunningCheck;

        public static string RunningReason(Account A)
        {
            string Extra = null;

            try { Extra = ExtraRunningCheck?.Invoke(A); } catch (Exception x) { Program.Logger?.Warn($"Running check failed: {x.Message}"); }

            if (!string.IsNullOrEmpty(Extra)) return Extra;

            return A.Presence != null && A.Presence.userPresenceType == UserPresenceType.InGame ? "in game" : null;
        }

        public static LaunchPlanner.Plan Plan(IEnumerable<Account> Accounts, LaunchPlanner.Options O) =>
            LaunchPlanner.Build(Accounts.Where(a => a != null).Select(a => new LaunchPlanner.Candidate { UserId = a.UserID, Name = a.Username, Priority = a.Priority, RunningReason = RunningReason(a) }), O);

        public event Action<object> Changed;

        private CancellationTokenSource Cts;
        private string State = "idle", Title = string.Empty, Stop;
        private long PlaceId;
        private int Wave, Waves, Extra; // Extra: skipped accounts beyond the listed ones
        private double Penalty;
        private DateTime? NextAt;
        private List<Item> Items = new List<Item>();

        public bool Active => State == "preparing" || State == "running" || State == "waiting";

        public void Cancel() { try { Cts?.Cancel(); } catch (ObjectDisposedException) { } }

        // Starts a run and returns at once; progress arrives through Changed. Throws InvalidOperationException with a user-facing message if it can't start.
        public void Start(Request R)
        {
            if (Active) throw new InvalidOperationException("A launch run is already in progress. Wait for it to finish or cancel it.");
            if (R.Accounts == null || R.Accounts.Count == 0) throw new InvalidOperationException("There are no accounts to launch.");

            Cts = new CancellationTokenSource();
            State = "preparing"; Title = R.Title ?? string.Empty; PlaceId = R.PlaceId; Stop = null; Wave = Waves = Extra = 0; Penalty = 0; NextAt = null; Items = new List<Item>();

            Raise();

            CancellationTokenSource Mine = Cts;

            _ = Run(R, Mine); // runs on the UI thread up to its first await; every failure is handled inside
        }

        // ---- the run ----

        private async Task Run(Request R, CancellationTokenSource Mine)
        {
            CancellationToken Token = Mine.Token;

            try
            {
                if (R.Options.SkipRunning) await RefreshPresence(R.Accounts);

                LaunchPlanner.Plan P = Plan(R.Accounts, R.Options);

                if (P.Error != null || P.Entries.Count == 0) { Stop = P.Error ?? P.Explanation; State = "done"; Raise(); return; }

                Dictionary<long, Account> ById = R.Accounts.Where(a => a != null).GroupBy(a => a.UserID).ToDictionary(g => g.Key, g => g.First());

                Items = P.Entries.Select(e => new Item { Acc = ById[e.UserId], Wave = e.Wave }).ToList();
                Waves = P.WaveCount;

                // skipped accounts are listed (up to a cap, the page only needs a sample) so the user sees who was left out and why
                foreach (LaunchPlanner.Skip S in P.Skipped.Take(100)) Items.Add(new Item { Acc = ById[S.UserId], State = Skipped, Message = S.Reason });

                Extra = Math.Max(0, P.Skipped.Count - 100);

                await Execute(R, Items.Where(i => i.State == Queued).ToList(), Token);

                State = Token.IsCancellationRequested ? "cancelled" : Stop != null ? "stopped" : "done";
            }
            catch (OperationCanceledException) { State = "cancelled"; }
            catch (Exception x)
            {
                Program.Logger?.Error($"Launch run failed: {x.GetType().Name}: {RedactingPatternLayout.Redact(x.Message)}");

                Stop = "The run stopped because of an unexpected error. See the log.";
                State = "stopped";
            }
            finally
            {
                foreach (Item I in Items.Where(i => i.State == Queued || i.State == Launching)) { I.State = Cancelled; I.Message = Stop != null ? "Not started: the run stopped." : "Cancelled before it started."; }

                NextAt = null;
                Mine.Dispose();

                if (Items.Count > 0) Webhook.Event(WebhookLogic.Run, null, RunSummary());

                if (ReferenceEquals(Cts, Mine)) Cts = null;

                Raise();
            }
        }

        // One line for the Discord alert: counts only, never account names, jobs or links.
        private string RunSummary()
        {
            int N(string St) => Items.Count(i => i.State == St);
            string Text = $"Launch run {State}{(string.IsNullOrEmpty(Title) ? string.Empty : " (" + Title + ")")}: {N(Launched)} launched, {N(Failed)} failed, {N(Skipped) + Extra} skipped, {N(Cancelled)} not started.";

            return Stop != null ? Text + " " + Stop : Text;
        }

        private async Task Execute(Request R, List<Item> Todo, CancellationToken Token)
        {
            Queue<Item> Pending = new Queue<Item>(Todo);
            int Done = 0, ErrorsInARow = 0;

            State = "running";

            while (Pending.Count > 0 && !Token.IsCancellationRequested)
            {
                List<Item> Batch = new List<Item>();

                while (Batch.Count < R.Options.Concurrency && Pending.Count > 0) Batch.Add(Pending.Dequeue());

                Wave = Math.Min(Waves, ++Done);

                foreach (Item I in Batch) { I.State = Queued; I.Wave = Wave; }

                Raise();

                string[] Results = await Task.WhenAll(Batch.Select((I, Slot) => LaunchOne(R, I, Slot, Token)));

                List<Item> Retry = new List<Item>();

                for (int i = 0; i < Batch.Count; i++)
                {
                    Item I = Batch[i];

                    if (Results[i] == null) { I.State = Cancelled; I.Message = "Cancelled before it started."; continue; } // never started

                    LaunchPlanner.Outcome O = LaunchPlanner.Classify(Results[i]);

                    Penalty = LaunchPlanner.NextPenalty(O, Penalty);

                    if (O == LaunchPlanner.Outcome.Success) { I.State = Launched; I.Message = null; ErrorsInARow = 0; }
                    else if (O == LaunchPlanner.Outcome.AccountProblem) { I.State = Failed; I.Message = Results[i].Contains("already being launched") ? "Already being launched." : "Session expired or refused by Roblox. Log in to this account again."; }
                    else if (O == LaunchPlanner.Outcome.RateLimited)
                    {
                        if (I.Retries++ == 0) { I.State = Queued; I.Message = "Roblox rate-limited this launch. Retrying after a pause."; Retry.Add(I); }
                        else { I.State = Failed; I.Message = "Roblox rate-limited this launch again (429)."; Stop = "Roblox keeps rate-limiting launches (429), so the run stopped. Wait a few minutes before trying again."; }
                    }
                    else
                    {
                        I.State = Failed; I.Message = Short(Results[i]);

                        if (++ErrorsInARow >= 3) Stop = "Three launches in a row failed, so the run stopped to avoid hammering Roblox. Check your connection and the Roblox install.";
                    }
                }

                if (Stop != null) break;

                if (Retry.Count > 0) Pending = new Queue<Item>(Retry.Concat(Pending)); // rate-limited ones go back to the front of the queue

                Raise();

                if (Pending.Count == 0 || Token.IsCancellationRequested) break;

                double Wait = R.Options.DelaySeconds + Penalty;

                State = "waiting";
                NextAt = DateTime.UtcNow.AddSeconds(Wait);
                Raise();

                try { await Task.Delay(TimeSpan.FromSeconds(Wait), Token); }
                catch (OperationCanceledException) { break; }

                State = "running";
                NextAt = null;
            }
        }

        // Returns what JoinServer said, or null when cancelled before this launch began.
        private async Task<string> LaunchOne(Request R, Item I, int Slot, CancellationToken Token)
        {
            try
            {
                if (Slot > 0) await Task.Delay(TimeSpan.FromSeconds(Slot * LaunchPlanner.Stagger), Token);
            }
            catch (OperationCanceledException) { return null; }

            if (Token.IsCancellationRequested) return null;

            I.State = Launching;
            Raise();

            long Place = R.PlaceId;
            string Job = R.JobId;

            if (R.UseSaved)
            {
                if (long.TryParse(I.Acc.GetField("SavedPlaceId"), out long Saved)) Place = Saved;
                if (!string.IsNullOrEmpty(I.Acc.GetField("SavedJobId"))) Job = I.Acc.GetField("SavedJobId");
            }

            try { return await I.Acc.JoinServer(Place, Job, false, R.Vip) ?? "ERROR: no answer"; }
            catch (Exception x) { return "ERROR: " + x.Message; }
        }

        // Presence is only as fresh as the last refresh, so ask Roblox once before deciding who is already in game. Best effort: a failure just means older data.
        private static async Task RefreshPresence(List<Account> Accounts)
        {
            try
            {
                long[] Ids = Accounts.Where(a => a != null).Select(a => a.UserID).Distinct().Take(100).ToArray();

                for (int i = 0; i < Ids.Length; i += 50)
                    await Presence.UpdatePresence(Ids.Skip(i).Take(50).ToArray());
            }
            catch (Exception x) { Program.Logger?.Warn($"Presence refresh before launch failed: {x.Message}"); }
        }

        private static string Short(string Result)
        {
            string First = (Result ?? string.Empty).Split('\n')[0].Replace("ERROR:", string.Empty).Trim();

            First = RedactingPatternLayout.Redact(First);

            return First.Length == 0 ? "Launch failed." : First.Length > 140 ? First.Substring(0, 140) : First;
        }

        // ---- what the page sees: ids, states and short messages only ----

        public object Snapshot() => new
        {
            state = State,
            active = Active,
            title = Title,
            placeId = PlaceId,
            wave = Wave,
            waves = Waves,
            launched = Items.Count(i => i.State == Launched),
            failed = Items.Count(i => i.State == Failed),
            skipped = Items.Count(i => i.State == Skipped) + Extra,
            cancelled = Items.Count(i => i.State == Cancelled),
            queued = Items.Count(i => i.State == Queued || i.State == Launching),
            total = Items.Count(i => i.State != Skipped),
            nextAt = NextAt == null ? (long?)null : (long)(NextAt.Value - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds,
            penalty = Math.Round(Penalty, 1),
            stop = Stop,
            items = Items.Select(i => new { userId = i.Acc.UserID, state = i.State, wave = i.Wave, message = i.Message }).ToArray()
        };

        private void Raise() => Changed?.Invoke(Snapshot());
    }
}
