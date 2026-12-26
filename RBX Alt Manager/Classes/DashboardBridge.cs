using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // The Game Dashboard page's few commands. It gets the look, the account names (as the main window shows them) and the running games; nothing else.
    public sealed class DashboardBridge : PageBridge
    {
        private const int MaxTiles = 64;

        private readonly DashboardWindow Window;
        private readonly System.Windows.Forms.Timer Debounce = new System.Windows.Forms.Timer { Interval = 100 };

        public DashboardBridge(CoreWebView2 Core, DashboardWindow Window) : base(Core, Window)
        {
            this.Window = Window;

            Core.ProcessFailed += (s, e) =>
            {
                // only when the page itself is gone (a helper process restarts on its own): the games must not stay covered
                if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.RenderProcessExited && e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;

                PageSeen = false;
                Window.Wall.Release();
                Window.BeginInvoke((Action)Window.Quit);
            };
            AccountManager.AccountsChanged += OnAccountsChanged;
            ClientTracker.Updated += OnClients;
            Debounce.Tick += (s, e) => { Debounce.Stop(); Push("accounts", new { accounts = Names() }); };
        }

        public override void Dispose()
        {
            if (Disposed) return;

            base.Dispose();

            AccountManager.AccountsChanged -= OnAccountsChanged;
            ClientTracker.Updated -= OnClients;
            Debounce.Dispose();
        }

        private void OnAccountsChanged() { if (!Disposed) { Debounce.Stop(); Debounce.Start(); } }
        private void OnClients(object Snapshot) { if (PageSeen) Push("clients", Snapshot); }

        public static object Look() => new { theme = Pick(AccountManager.General.Get("ModernTheme"), Themes), accent = Pick(AccountManager.General.Get("ModernAccent"), Accents) };

        private static object[] Names()
        {
            bool Hide = AM.HideUsernamesOn;

            return AccountManager.AccountsList.Where(a => a != null).Select(a => (object)new { userId = a.UserID, username = Hide ? string.Empty : a.Username, alias = a.Alias }).ToArray();
        }

        protected override async Task<object> Dispatch(string Cmd, JObject A, IReadOnlyList<object> Files)
        {
            if (AM.Gate != AccountManager.GateKind.None) throw new BridgeException("Unlock your accounts first.");

            switch (Cmd)
            {
                case "state": return new { look = Look(), accounts = Names() };

                case "clientsState":
                    ClientTracker.Kick();
                    return ClientTracker.Snapshot();

                case "liveLayout":
                    Window.Wall.Apply(ReadLayout(A));
                    return new { };

                case "clientClose":
                    if (!ClientTracker.CloseByUser(Int(A, "pid", 1, int.MaxValue))) throw new BridgeException("That game has already closed.");
                    return new { };

                case "clientShow":
                {
                    int Pid = Int(A, "pid", 1, int.MaxValue);

                    Window.Wall.HoldForeground(); // the game must not take the keyboard as it comes back

                    if (!ClientTracker.ShowByUser(Pid)) throw new BridgeException("That game has no window.");

                    return new { };
                }

                case "clientRejoin":
                {
                    string Error = await ClientTracker.RejoinByUser(UserId(A));

                    if (Error != null) throw new BridgeException(Error);

                    return new { };
                }

                case "exitDismiss":
                    ClientTracker.DismissExit(UserId(A)); // already gone is what the user wanted
                    return new { };

                default: return WindowButton(Cmd) ?? throw new BridgeException("Unknown command.");
            }
        }

        private static long UserId(JObject A) => A["userId"]?.Type == JTokenType.Integer && (long)A["userId"] > 0 ? (long)A["userId"] : throw new BridgeException("Invalid account.");

        // Pids the tracker does not know are dropped, not refused: a game can close while its layout is on the way.
        private static LiveWall.Layout ReadLayout(JObject A)
        {
            if (!(A["tiles"] is JArray Tiles) || Tiles.Count > MaxTiles) throw new BridgeException("Invalid layout.");

            var L = new LiveWall.Layout { Clip = ReadRect(A["clip"] as JObject) };

            foreach (JToken T in Tiles)
            {
                LiveWall.Tile Tile = ReadTile(T as JObject);

                if (ClientTracker.Windows.ContainsKey(Tile.Pid) && !L.Tiles.Any(X => X.Pid == Tile.Pid)) L.Tiles.Add(Tile);
            }

            if (A["spot"] != null && A["spot"].Type != JTokenType.Null)
            {
                LiveWall.Tile Spot = ReadTile(A["spot"] as JObject);

                Spot.Focus = Px(A["spot"]["focus"], 0, int.MaxValue);

                if (ClientTracker.Windows.ContainsKey(Spot.Pid)) L.Spot = Spot;
            }

            return L;
        }

        private static LiveWall.Tile ReadTile(JObject O) => new LiveWall.Tile { Rect = ReadRect(O), Pid = Px(O["pid"], 1, int.MaxValue) };

        private static Rectangle ReadRect(JObject O)
        {
            if (O == null) throw new BridgeException("Invalid layout.");

            return new Rectangle(Px(O["x"], -100000, 100000), Px(O["y"], -100000, 100000), Px(O["w"], 0, 20000), Px(O["h"], 0, 20000));
        }

        private static int Px(JToken T, int Min, int Max) => T?.Type == JTokenType.Integer && (long)T >= Min && (long)T <= Max ? (int)(long)T : throw new BridgeException("Invalid layout.");
    }
}
