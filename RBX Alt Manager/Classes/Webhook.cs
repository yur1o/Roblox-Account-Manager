using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // Optional Discord webhook alerts. Everything is off until the user sets a URL and ticks an event.
    // The URL lives only in RAMSettings.ini; the page can set it but never read it back, and it is never logged.
    // Sending: one background queue, at most one message per 2 s, 429 retry_after respected, dropped after 3 failures,
    // bursts coalesced (see WebhookLogic), 10 s timeout, redirects never followed.
    public static class Webhook
    {
        private const string UrlKey = "WebhookUrl";

        public static readonly string[] Kinds = { WebhookLogic.Expired, WebhookLogic.Crash, WebhookLogic.GaveUp, WebhookLogic.Run, WebhookLogic.Backup };

        private static readonly object Gate = new object();
        private static readonly List<WebhookLogic.Item> Queue = new List<WebhookLogic.Item>();
        private static readonly HttpClient Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        private static Timer SendTimer, DailyTimer;
        private static DateTime NextAllowed = DateTime.MinValue;
        private static bool Pumping;

        // today's counters for the daily summary (in memory: they start again with the app)
        private static DateTime CountDay = DateTime.Today;
        private static int Launches, Crashes, Rejoins;

        private static string Url => AccountManager.General?.Get(UrlKey) ?? string.Empty;

        public static bool IsSet => WebhookLogic.Validate(Url) == null;

        public static string Hint => WebhookLogic.Hint(Url);

        public static string ToggleKey(string Kind) => "WebhookOn" + char.ToUpperInvariant(Kind[0]) + Kind.Substring(1);

        public static bool On(string Kind) => AccountManager.General != null && AccountManager.General.Get<bool>(ToggleKey(Kind));

        // Returns an error for the user, or null once saved. An empty string removes the webhook.
        public static string SetUrl(string Value)
        {
            Value = (Value ?? string.Empty).Trim();

            if (Value.Length > 0 && WebhookLogic.Validate(Value) is string Error) return Error;

            AccountManager.General.Set(UrlKey, Value);
            AccountManager.IniSettings.Save("RAMSettings.ini");

            if (Value.Length == 0) lock (Gate) Queue.Clear();

            return null;
        }

        public static void Start()
        {
            if (DailyTimer != null) return;

            DailyTimer = new Timer(_ => { try { CheckDaily(); } catch (Exception x) { Program.Logger?.Warn($"Webhook daily check failed: {x.GetType().Name}"); } }, null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(1));
        }

        public static void Stop()
        {
            DailyTimer?.Dispose(); DailyTimer = null;
            SendTimer?.Dispose(); SendTimer = null;
        }

        // ---------- events ----------

        public static void Count(string What)
        {
            lock (Gate)
            {
                if (CountDay != DateTime.Today) { CountDay = DateTime.Today; Launches = Crashes = Rejoins = 0; }

                if (What == "launch") Launches++; else if (What == "crash") Crashes++; else if (What == "rejoin") Rejoins++;
            }
        }

        // Queues an alert when the URL is set and this kind is ticked. Detail must already be free of secrets (counts, places, reasons).
        public static void Event(string Kind, Account Who, string Detail)
        {
            try
            {
                if (!IsSet || !On(Kind)) return;

                Enqueue(Kind, (Who == null ? string.Empty : NameOf(Who) + ": ") + Detail, null);
            }
            catch (Exception x) { Program.Logger?.Warn($"Webhook event failed: {x.GetType().Name}"); }
        }

        private static string NameOf(Account A)
        {
            bool Hide = AccountManager.General.Get<bool>("HideUsernames");
            List<Account> All = AccountManager.AccountsList;
            int Index = All == null ? 0 : All.IndexOf(A) + 1;

            return WebhookLogic.DisplayName(Hide, A.Username, A.Alias, Index);
        }

        // Sends one test message now (queued behind anything already waiting). Returns null on success or what went wrong.
        public static Task<string> SendTest()
        {
            if (!IsSet) return Task.FromResult("Set a webhook URL first.");

            TaskCompletionSource<string> Done = new TaskCompletionSource<string>();

            Enqueue(WebhookLogic.Test, "Test message from Roblox Account Manager. Alerts are working.", Done);

            return Done.Task;
        }

        private static void Enqueue(string Kind, string Text, TaskCompletionSource<string> Done)
        {
            lock (Gate)
            {
                if (Queue.Count >= 200) return; // a runaway source can't grow the queue without bound

                Queue.Add(new WebhookLogic.Item { Kind = Kind, Text = Text, At = DateTime.UtcNow, Tag = Done, Attempts = Done != null ? WebhookLogic.MaxAttempts - 1 : 0 }); // a test gets one try so the page hears the result at once
            }

            Schedule();
        }

        // ---------- daily summary ----------

        private static void CheckDaily()
        {
            if (AccountManager.General == null || !On(WebhookLogic.Daily) || !IsSet) return;

            DateTime Now = DateTime.Now;
            int Hour = int.TryParse(AccountManager.General.Get("WebhookDailyHour"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int H) ? Math.Min(Math.Max(H, 0), 23) : 9;
            string Today = Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (Now.Hour != Hour || AccountManager.General.Get("WebhookDailyLast") == Today) return;

            AccountManager.General.Set("WebhookDailyLast", Today);
            AccountManager.IniSettings.Save("RAMSettings.ini");

            List<Account> All = AccountManager.AccountsList?.Where(a => a != null).ToList() ?? new List<Account>();

            int L, C, R;

            lock (Gate) { if (CountDay != DateTime.Today) { CountDay = DateTime.Today; Launches = Crashes = Rejoins = 0; } L = Launches; C = Crashes; R = Rejoins; }

            Enqueue(WebhookLogic.Daily, WebhookLogic.DailyText(All.Count, All.Count(a => a.SessionStatus == Account.SessionValid), All.Count(a => a.SessionStatus == Account.SessionExpired), L, C, R), null);
        }

        // ---------- sending ----------

        private static void Schedule()
        {
            DateTime Now = DateTime.UtcNow;
            (string Kind, DateTime When)? Due;

            lock (Gate) Due = WebhookLogic.NextDue(Queue, NextAllowed);

            if (Due == null) return;

            TimeSpan Wait = Due.Value.When - Now;

            if (Wait < TimeSpan.Zero) Wait = TimeSpan.Zero;

            lock (Gate)
            {
                if (SendTimer == null) SendTimer = new Timer(_ => Task.Run(Pump), null, Wait, Timeout.InfiniteTimeSpan);
                else SendTimer.Change(Wait, Timeout.InfiniteTimeSpan);
            }
        }

        private static async Task Pump()
        {
            List<WebhookLogic.Item> Batch;
            string Kind;

            lock (Gate)
            {
                if (Pumping) return;

                var Due = WebhookLogic.NextDue(Queue, NextAllowed);

                if (Due == null) return;

                if (Due.Value.When > DateTime.UtcNow) { Schedule2(Due.Value.When); return; } // the timer fired early (a gap or hold is still running)

                Pumping = true;
                Kind = Due.Value.Kind;
                Batch = Queue.Where(i => i.Kind == Kind).ToList();
                Queue.RemoveAll(i => i.Kind == Kind);
            }

            string Error = null;
            double? RetryAfter = null;

            try { (Error, RetryAfter) = await Post(WebhookLogic.Build(Kind, Batch)); }
            catch (Exception x) { Error = "network error (" + x.GetType().Name + ")"; }

            lock (Gate)
            {
                Pumping = false;

                if (Error == null) NextAllowed = DateTime.UtcNow.AddSeconds(WebhookLogic.MinGapSeconds);
                else
                {
                    NextAllowed = DateTime.UtcNow.AddSeconds(Math.Max(WebhookLogic.MinGapSeconds, WebhookLogic.RetryDelay(Batch.Max(i => i.Attempts) + 1, RetryAfter)));

                    foreach (var I in Batch) I.Attempts++;
                }

                List<WebhookLogic.Item> Again = Error == null ? new List<WebhookLogic.Item>() : Batch.Where(i => !WebhookLogic.Drop(i.Attempts)).ToList();

                Queue.InsertRange(0, Again);

                foreach (var I in Batch)
                    if (I.Tag is TaskCompletionSource<string> T && (Error == null || !Again.Contains(I))) T.TrySetResult(Error);
            }

            if (Error != null)
            {
                int Dropped = Batch.Count(i => WebhookLogic.Drop(i.Attempts) && !(i.Tag is TaskCompletionSource<string>));

                Program.Logger?.Warn($"Discord webhook send failed: {Error}" + (Dropped > 0 ? $". {Dropped} alert(s) dropped after {WebhookLogic.MaxAttempts} attempts" : string.Empty));
            }

            Schedule();
        }

        private static void Schedule2(DateTime When)
        {
            TimeSpan Wait = When - DateTime.UtcNow;

            if (Wait < TimeSpan.Zero) Wait = TimeSpan.Zero;

            SendTimer?.Change(Wait, Timeout.InfiniteTimeSpan);
        }

        // Returns (null, null) on success, otherwise (what went wrong, Discord's retry_after seconds when it rate-limited us). Never includes the URL.
        private static async Task<(string, double?)> Post(string Text)
        {
            string Target = Url;

            if (WebhookLogic.Validate(Target) != null) return ("no valid webhook URL is set", null);

            string Body = JsonConvert.SerializeObject(new { content = Text, username = "Roblox Account Manager", allowed_mentions = new { parse = new string[0] } });

            using (HttpRequestMessage Req = new HttpRequestMessage(HttpMethod.Post, Target) { Content = new StringContent(Body, Encoding.UTF8, "application/json") })
            using (HttpResponseMessage Res = await Http.SendAsync(Req, HttpCompletionOption.ResponseContentRead))
            {
                int Code = (int)Res.StatusCode;

                if (Code >= 200 && Code < 300) return (null, null);

                if (Code == 429)
                {
                    double? After = null;

                    try { After = (double?)JObject.Parse(await Res.Content.ReadAsStringAsync())["retry_after"]; } catch { }

                    if (After == null && Res.Headers.RetryAfter?.Delta is TimeSpan D) After = D.TotalSeconds;

                    return ("Discord rate-limited the webhook (HTTP 429)", After ?? 5);
                }

                if (Code >= 300 && Code < 400) return ("Discord answered with a redirect, which is not followed (HTTP " + Code + ")", null);

                return (Code == 401 || Code == 404 ? "Discord does not know this webhook (HTTP " + Code + "); it may have been deleted" : "Discord answered HTTP " + Code, null);
            }
        }
    }
}
