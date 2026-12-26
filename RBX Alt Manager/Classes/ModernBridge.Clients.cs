using Newtonsoft.Json.Linq;
using System;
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
                    AM.Dashboard?.Wall?.HoldForeground(); // with the Dashboard open, showing a window must not hand it the focus
                    return WindowActionAsync(A);

                case "showAllWindows":
                    AM.Dashboard?.Wall?.HoldForeground(); // as above: they end up parked, not played
                    return ShowAllWindowsAsync();

                case "closeTray":
                {
                    int Closed = ClientTracker.CloseTray();

                    if (Closed == 0) throw new BridgeException("Roblox isn't waiting in the tray. Close its open windows instead.");

                    return Task.FromResult<object>(new { closed = Closed });
                }

                default: return null;
            }
        }

        private async Task<object> WindowActionAsync(JObject A)
        {
            string Action = Str(A, "action", 10, true);

            if (!WindowActions.Contains(Action)) throw new BridgeException("Invalid action.");

            var Ids = NonEmpty(Accounts(A)).Select(a => a.UserID).ToList();
            var Results = await ClientTracker.WindowAction(Ids, Action);

            return new { results = Results.Select(R => new { userId = R.UserId, ok = R.Ok, state = R.State, error = R.Error }).ToArray(), clients = ClientTracker.Snapshot() };
        }

        private async Task<object> ShowAllWindowsAsync()
        {
            var R = await ClientTracker.ShowAllWindows();

            return new { shown = R.Shown, failed = R.Failed };
        }
    }
}
