using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    // Pure decisions for the Discord webhook alerts: URL validation, naming, message building, burst coalescing and send timing.
    // No I/O and no settings reads, so SelfCheck() can prove them without running the app (like LaunchPlanner and ClientLogic).
    public static class WebhookLogic
    {
        public const string Expired = "expired", Crash = "crash", GaveUp = "gaveup", Run = "run", Backup = "backup", Daily = "daily", Test = "test";

        public const int MinGapSeconds = 2;          // at most one message per 2 s
        public const int MaxAttempts = 3;            // then the message is dropped
        public const int BurstHoldSeconds = 30;      // crash/expiry/gave-up alerts wait this long so a burst becomes one message
        public const int MaxLines = 10, MaxChars = 1800, MaxRetryAfterSeconds = 120;

        private static readonly string[] Hosts = { "discord.com", "discordapp.com", "ptb.discord.com", "canary.discord.com" };
        private static readonly Regex PathRule = new Regex(@"^/api/webhooks/(\d{5,25})/([A-Za-z0-9_\-]{20,150})/?$", RegexOptions.Compiled);

        public class Item { public string Kind, Text; public DateTime At; public int Attempts; public object Tag; }

        // null when the URL is acceptable, otherwise what is wrong (never echoes the URL).
        public static string Validate(string Url)
        {
            if (string.IsNullOrWhiteSpace(Url)) return "Enter the webhook URL.";
            if (Url.Length > 300 || Url.Any(char.IsWhiteSpace)) return "That is not a Discord webhook URL.";
            if (!Uri.TryCreate(Url, UriKind.Absolute, out Uri U)) return "That is not a Discord webhook URL.";
            if (U.Scheme != Uri.UriSchemeHttps) return "The webhook URL must start with https://.";
            if (!Hosts.Contains(U.Host, StringComparer.OrdinalIgnoreCase) || !U.IsDefaultPort || U.UserInfo.Length > 0) return "Only discord.com webhook URLs are accepted.";
            if (U.Query.Length > 0 || U.Fragment.Length > 0 || !PathRule.IsMatch(U.AbsolutePath)) return "The URL must look like https://discord.com/api/webhooks/<id>/<token>.";

            return null;
        }

        // What the page may show instead of the URL: the last four characters of the token.
        public static string Hint(string Url)
        {
            if (Validate(Url) != null) return string.Empty;

            string Token = PathRule.Match(new Uri(Url).AbsolutePath).Groups[2].Value;

            return "…/" + Token.Substring(Token.Length - 4);
        }

        // Alerts follow Hide Usernames: when hidden, the alias or "Account #n", never the username.
        public static string DisplayName(bool Hide, string Username, string Alias, int Index)
        {
            string Raw = Hide ? (string.IsNullOrWhiteSpace(Alias) ? "Account #" + Index : Alias) : (string.IsNullOrWhiteSpace(Username) ? "Account #" + Index : Username);
            string Clean = new string(Raw.Where(c => !char.IsControl(c)).ToArray()).Trim();

            if (Clean.Length > 40) Clean = Clean.Substring(0, 40);

            return Clean.Length == 0 ? "Account #" + Index : Clean;
        }

        public static int Hold(string Kind) => Kind == Crash || Kind == Expired || Kind == GaveUp ? BurstHoldSeconds : 0;

        // When the next message may go out and which kind it is (null = nothing queued). Earliest: the oldest item of a kind plus that kind's hold, but never before NextAllowed.
        public static (string Kind, DateTime When)? NextDue(IEnumerable<Item> Queue, DateTime NextAllowed)
        {
            (string Kind, DateTime When)? Best = null;

            foreach (var G in Queue.GroupBy(i => i.Kind))
            {
                DateTime When = G.Min(i => i.At).AddSeconds(Hold(G.Key));

                if (When < NextAllowed) When = NextAllowed;

                if (Best == null || When < Best.Value.When) Best = (G.Key, When);
            }

            return Best;
        }

        // One message text for all queued items of a kind (a burst of crashes becomes one message).
        public static string Build(string Kind, IList<Item> Items)
        {
            if (Items.Count == 1) return Clip("[RAM] " + Items[0].Text);

            string Head = Kind == Crash ? Items.Count + " clients crashed" : Kind == Expired ? Items.Count + " sessions expired" : Kind == GaveUp ? Items.Count + " automatic recoveries stopped" : Items.Count + " alerts";
            StringBuilder B = new StringBuilder("[RAM] " + Head + ":");

            foreach (Item I in Items.Take(MaxLines)) B.Append("\n- ").Append(I.Text);

            if (Items.Count > MaxLines) B.Append("\n...and " + (Items.Count - MaxLines) + " more");

            return Clip(B.ToString());
        }

        private static string Clip(string S) => S.Length <= MaxChars ? S : S.Substring(0, MaxChars - 3) + "...";

        public static string DailyText(int Accounts, int Valid, int Expired, int Launches, int Crashes, int Rejoins)
        {
            string N(int V, string One, string End) => V + " " + One + (V == 1 ? string.Empty : End);

            return $"Daily summary: {N(Accounts, "account", "s")} ({Valid} valid, {Expired} expired). Today: {N(Launches, "launch", "es")}, {N(Crashes, "crash", "es")}, {N(Rejoins, "auto-rejoin", "s")}.";
        }

        // Seconds to wait after a failed send: Discord's own retry_after for 429, otherwise a short growing pause.
        public static double RetryDelay(int Attempt, double? RetryAfter) => RetryAfter.HasValue ? Math.Min(Math.Max(RetryAfter.Value, 0), MaxRetryAfterSeconds) : Math.Min(5 * Attempt, 30);

        public static bool Drop(int Attempts) => Attempts >= MaxAttempts;

        public static void SelfCheck()
        {
            const string Good = "https://discord.com/api/webhooks/123456789012345678/AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcd";

            void Is(bool C, string What) { if (!C) throw new Exception("WebhookLogic self-check failed: " + What); }

            Is(Validate(Good) == null, "good url");
            Is(Validate(Good.Replace("discord.com", "ptb.discord.com")) == null && Validate(Good.Replace("discord.com", "canary.discord.com")) == null && Validate(Good.Replace("discord.com", "discordapp.com")) == null, "other discord hosts");
            Is(Validate(Good.Replace("https", "http")) != null, "http refused");
            Is(Validate(Good.Replace("discord.com", "evil.com")) != null, "other host refused");
            Is(Validate(Good.Replace("discord.com", "discord.com.evil.com")) != null, "lookalike host refused");
            Is(Validate(Good.Replace("https://discord.com", "https://discord.com@evil.com")) != null, "userinfo refused");
            Is(Validate(Good.Replace("https://discord.com", "https://discord.com:444")) != null, "port refused");
            Is(Validate(Good + "?wait=true") != null && Validate(Good + "#x") != null, "query refused");
            Is(Validate("https://discord.com/api/webhooks/abc/def") != null && Validate("https://discord.com/other") != null && Validate("") != null && Validate(null) != null, "bad paths");
            Is(Hint(Good) == "…/abcd" && Hint("nope") == string.Empty, "hint");
            Is(!Hint(Good).Contains("AbCd"), "hint hides the token");

            Is(DisplayName(true, "RealName", "", 3) == "Account #3", "hidden, no alias");
            Is(DisplayName(true, "RealName", "Main", 3) == "Main", "hidden, alias");
            Is(DisplayName(false, "RealName", "Main", 3) == "RealName", "shown");
            Is(DisplayName(false, "", "", 7) == "Account #7", "empty name");
            Is(!DisplayName(true, "x", "a\nb", 1).Contains("\n"), "control chars stripped");

            DateTime T = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var Q = new List<Item> { new Item { Kind = Crash, Text = "a", At = T }, new Item { Kind = Crash, Text = "b", At = T.AddSeconds(20) }, new Item { Kind = Run, Text = "r", At = T.AddSeconds(5) } };
            var D = NextDue(Q, T).Value;

            Is(D.Kind == Run && D.When == T.AddSeconds(5), "an immediate kind goes first");
            Is(NextDue(Q.Where(i => i.Kind == Crash), T).Value.When == T.AddSeconds(BurstHoldSeconds), "a burst waits for its hold");
            Is(NextDue(Q.Where(i => i.Kind == Run), T.AddSeconds(60)).Value.When == T.AddSeconds(60), "the 2 s gap is respected");
            Is(NextDue(new List<Item>(), T) == null, "empty queue");

            var Ten = Enumerable.Range(0, 10).Select(i => new Item { Kind = Crash, Text = "user" + i, At = T }).ToList();
            string Msg = Build(Crash, Ten);

            Is(Msg.StartsWith("[RAM] 10 clients crashed") && Msg.Contains("user9"), "ten crashes become one message");
            Is(Build(Crash, Ten.Take(1).ToList()) == "[RAM] user0", "single item");
            Is(Build(Crash, Enumerable.Range(0, 30).Select(i => new Item { Kind = Crash, Text = "u" + i, At = T }).ToList()).Contains("...and 20 more"), "more than the line cap");
            Is(Build(Run, new List<Item> { new Item { Kind = Run, Text = new string('x', 5000) } }).Length <= MaxChars, "message length cap");

            Is(RetryDelay(1, 3.5) == 3.5 && RetryDelay(1, 9999) == MaxRetryAfterSeconds && RetryDelay(2, null) == 10 && RetryDelay(9, null) == 30, "retry delay");
            Is(!Drop(2) && Drop(3), "drop after three failures");
            Is(DailyText(5, 3, 2, 10, 1, 0) == "Daily summary: 5 accounts (3 valid, 2 expired). Today: 10 launches, 1 crash, 0 auto-rejoins.", "daily text");
        }
    }
}
