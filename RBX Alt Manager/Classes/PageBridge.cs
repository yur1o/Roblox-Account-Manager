using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    // How one page talks to the app: it sends {id, cmd, args}, the derived class answers from a fixed list of commands, and the app pushes events back.
    public abstract class PageBridge : IDisposable
    {
        protected class BridgeException : Exception { public BridgeException(string Message) : base(Message) { } }

        protected const int MaxMessage = 1500000;
        private const int MaxIds = 1000;

        protected static readonly string[] Themes = { "dark", "light" };
        protected static readonly string[] Accents = { "lime", "periwinkle", "orange", "cyan" };

        protected readonly CoreWebView2 Core;
        private readonly WebWindow Owner;
        protected bool Disposed;

        public bool PageSeen { get; protected set; } // set by the first message from the page, cleared if the page process dies

        protected static AccountManager AM => AccountManager.Instance;

        protected PageBridge(CoreWebView2 Core, WebWindow Owner)
        {
            this.Core = Core;
            this.Owner = Owner;

            Core.WebMessageReceived += OnMessage;
        }

        public virtual void Dispose() => Disposed = true;

        protected abstract Task<object> Dispatch(string Cmd, JObject A, IReadOnlyList<object> Files);

        protected static string Pick(string Value, string[] Allowed) => Allowed.Contains(Value) ? Value : Allowed[0];

        // ---- transport ----

        public static bool IsTrustedSource(string Source) => Source != null && Source.StartsWith(WebWindow.Origin, StringComparison.Ordinal);

        private async void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (Disposed || !IsTrustedSource(e.Source)) return;

            PageSeen = true;

            JToken Id = null;
            IReadOnlyList<object> Files = e.AdditionalObjects; // dropped files: only valid to read inside this handler, before the first await
            string Json = e.WebMessageAsJson;

            // Leave WebView2's event callback before doing any work: a command may open an in-page dialog (Dialogs.cs) and wait for the page's answer in a
            // nested message loop, and WebView2 does not deliver the next message from inside one of its own callbacks.
            await Task.Yield();

            try
            {
                if (Json == null || Json.Length > MaxMessage) return;

                if (!(JToken.Parse(Json) is JObject Msg)) return;

                Id = Msg["id"];

                if (Id == null || !(Id.Type == JTokenType.Integer || (Id.Type == JTokenType.String && Id.ToString().Length <= 40))) return;

                string Cmd = Msg["cmd"]?.Type == JTokenType.String ? (string)Msg["cmd"] : null;
                JObject Args = Msg["args"] as JObject ?? new JObject();

                if (string.IsNullOrEmpty(Cmd) || Cmd.Length > 40) throw new BridgeException("Unknown command.");

                object Data = await Dispatch(Cmd, Args, Files);

                Reply(Id, true, Data, null);
            }
            catch (BridgeException x) { if (Id != null) Reply(Id, false, null, x.Message); }
            catch (Exception x)
            {
                Program.Logger.Error($"Modern UI command failed: {x.GetType().Name}: {RedactingPatternLayout.Redact(x.Message)}");

                if (Id != null) Reply(Id, false, null, "Something went wrong. See the log for details.");
            }
        }

        private void Reply(JToken Id, bool Ok, object Data, string Error) =>
            Post(JsonConvert.SerializeObject(new { id = Id, ok = Ok, data = Data, error = Error == null ? null : RedactingPatternLayout.Redact(Error) }));

        // Until the accounts are unlocked the page gets nothing but window and dialog events.
        public void Push(string Name, object Data)
        {
            if (AM.Gate != AccountManager.GateKind.None && Name != "winState" && Name != "dialog" && Name != "dialogClose") return;

            Post(JsonConvert.SerializeObject(new { @event = Name, data = Data }));
        }

        // Background work reports through here, so hop to the UI thread (WebView2 only accepts calls from it).
        private void Post(string Json)
        {
            if (Disposed) return;

            if (Owner.InvokeRequired)
            {
                try { Owner.BeginInvoke((Action)(() => Post(Json))); }
                catch (InvalidOperationException) { } // closing

                return;
            }

            try { Core.PostWebMessageAsJson(Json); }
            catch (Exception x) { Program.Logger.Warn($"Modern UI post failed: {x.Message}"); }
        }

        // The page's window buttons; null when the command is not one of them.
        protected object WindowButton(string Cmd)
        {
            switch (Cmd)
            {
                case "winMinimize": Owner.Minimize(); return new { };
                case "winToggleMax": Owner.ToggleMaximize(); return new { maximized = Owner.Maximized };
                case "winState": return new { maximized = Owner.Maximized };
                case "winClose": Owner.BeginInvoke((Action)Owner.Close); return new { }; // same path as Alt+F4: FormClosing decides what closing means
                default: return null;
            }
        }

        // ---- argument checks ----

        protected static string Str(JObject A, string Key, int Max, bool Required = false)
        {
            JToken T = A[Key];

            if (T == null || T.Type == JTokenType.Null) { if (Required) throw new BridgeException("Missing value."); return null; }
            if (T.Type != JTokenType.String) throw new BridgeException("Invalid value.");

            string S = (string)T;

            if (S.Length > Max) throw new BridgeException("That value is too long.");
            if (Required && S.Length == 0) throw new BridgeException("Missing value.");

            return S;
        }

        protected static bool Bool(JObject A, string Key)
        {
            if (A[Key]?.Type != JTokenType.Boolean) throw new BridgeException("Invalid value.");

            return (bool)A[Key];
        }

        protected static List<long> IdList(JObject A, string Key = "userIds")
        {
            if (!(A[Key] is JArray Arr) || Arr.Count > MaxIds) throw new BridgeException("Invalid account list.");

            List<long> Ids = new List<long>();

            foreach (JToken T in Arr)
            {
                if (T.Type != JTokenType.Integer) throw new BridgeException("Invalid account list.");

                long V = (long)T;

                if (V <= 0) throw new BridgeException("Invalid account list.");

                Ids.Add(V);
            }

            return Ids;
        }

        // Accounts for the ids, in list order; ids that no longer exist are ignored.
        protected static List<Account> Accounts(JObject A, string Key = "userIds")
        {
            HashSet<long> Ids = new HashSet<long>(IdList(A, Key));

            return AccountManager.AccountsList.Where(a => a != null && Ids.Contains(a.UserID)).ToList();
        }

        protected static Account One(JObject A)
        {
            if (A["userId"]?.Type != JTokenType.Integer) throw new BridgeException("Invalid account.");

            long Id = (long)A["userId"];

            return AccountManager.AccountsList.FirstOrDefault(a => a != null && a.UserID == Id) ?? throw new BridgeException("That account no longer exists.");
        }

        protected static List<Account> NonEmpty(List<Account> L)
        {
            if (L.Count == 0) throw new BridgeException("Select at least one account first.");

            return L;
        }

        protected static int Int(JObject A, string Key, int Min, int Max)
        {
            if (A[Key]?.Type != JTokenType.Integer) throw new BridgeException("Invalid value.");

            long V = (long)A[Key];

            if (V < Min || V > Max) throw new BridgeException("Invalid value.");

            return (int)V;
        }
    }
}
