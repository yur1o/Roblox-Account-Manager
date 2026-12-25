using Newtonsoft.Json.Linq;
using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // Commands of the running-clients tracker: the live state, linking an unknown client to an account, and window control.
    // Everything is decided in ClientLogic / ClientTracker; this file validates the page's input and maps the results.
    public partial class ModernBridge
    {
        private static readonly string[] WindowActions = { "hide", "show", "minimize", "restore" };

        // Returns null when the command is not a client command, so the caller can try the next group.
        private Task<object> DispatchClients(string Cmd, JObject A)
        {
            switch (Cmd)
            {
                case "clientsState":
                    ClientTracker.Kick(); // also refreshes: the page asked to look
                    return Task.FromResult<object>(ClientTracker.Snapshot());

                case "clientBind":
                {
                    if (A["pid"]?.Type != JTokenType.Integer) throw new BridgeException("Invalid client.");

                    long UserId = A["userId"]?.Type == JTokenType.Integer ? (long)A["userId"] : 0;

                    if (!ClientTracker.BindManual((int)(long)A["pid"], UserId)) throw new BridgeException("That client has closed, or the account no longer exists.");

                    return Task.FromResult<object>(ClientTracker.Snapshot());
                }

                case "windowAction":
                    Wall.HoldForeground(); // "Show window" on a live tile must not hand the client the focus
                    return WindowActionAsync(A);

                case "showAllWindows":
                    Wall.HoldForeground(); // as above: in Live they end up parked, not spotlighted
                    return ShowAllWindowsAsync();

                case "liveLayout":
                    Wall.Apply(ReadLayout(A));
                    return Task.FromResult<object>(new { });

                case "closeTray":
                {
                    int Closed = ClientTracker.CloseTray();

                    if (Closed == 0) throw new BridgeException("Roblox isn't waiting in the tray. Close its open windows instead.");

                    return Task.FromResult<object>(new { closed = Closed });
                }

                default: return null;
            }
        }

        private const int MaxTiles = 64;

        // Pids the tracker does not know are dropped, not refused: a client can close while its layout is on the way.
        private static LiveWall.Layout ReadLayout(JObject A)
        {
            if (!(A["tiles"] is JArray Tiles) || Tiles.Count > MaxTiles) throw new BridgeException("Invalid layout.");

            var L = new LiveWall.Layout { Suspended = Bool(A, "suspended"), Clip = ReadRect(A["clip"] as JObject) };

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

        private async Task<object> WindowActionAsync(JObject A)
        {
            string Action = Str(A, "action", 10, true);

            if (!WindowActions.Contains(Action)) throw new BridgeException("Invalid action.");

            var Ids = NonEmpty(Accounts(A)).Select(a => a.UserID).ToList();
            var Results = await ClientTracker.WindowAction(Ids, Action);

            if (Action == "show" || Action == "restore") Wall.SendHome(ClientTracker.WindowsOf(Ids)); // a parked window would stay covered

            return new { results = Results.Select(R => new { userId = R.UserId, ok = R.Ok, state = R.State, error = R.Error }).ToArray(), clients = ClientTracker.Snapshot() };
        }

        private async Task<object> ShowAllWindowsAsync()
        {
            var R = await ClientTracker.ShowAllWindows();

            Wall.SendHome(ClientTracker.Windows.Values);

            return new { shown = R.Shown, failed = R.Failed };
        }
    }
}
