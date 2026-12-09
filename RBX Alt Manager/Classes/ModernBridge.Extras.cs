using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    // Commands for the Discord webhook alerts and the server blacklist / history. The logic lives in Webhook, ServerLogic and ServerHistory;
    // this file validates the page's input. The webhook URL only ever travels page -> app.
    public partial class ModernBridge
    {
        // Returns null when the command is not one of these, so the caller can try the next group.
        private Task<object> DispatchExtras(string Cmd, JObject A)
        {
            switch (Cmd)
            {
                case "webhookSet":
                {
                    string Error = Webhook.SetUrl(Str(A, "url", 400, true));

                    if (Error != null) throw new BridgeException(Error);

                    return Task.FromResult<object>(WebhookState());
                }

                case "webhookClear":
                    Webhook.SetUrl(string.Empty);

                    return Task.FromResult<object>(WebhookState());

                case "webhookTest": return WebhookTestAsync();

                case "serverMemory": // what the Servers tab shows about the blacklist and history of a place
                    return Task.FromResult<object>(ServerMemory(Id(A, "placeId")));

                case "serverBlacklist":
                {
                    long Place = Id(A, "placeId");
                    string Error = ServerHistory.Blacklist(Place, Str(A, "jobId", 64, true), Bool(A, "add"));

                    if (Error != null) throw new BridgeException(Error);

                    return Task.FromResult<object>(ServerMemory(Place));
                }

                case "serverBlacklistClear":
                {
                    long Place = Id(A, "placeId");

                    ServerHistory.ClearBlacklist(Place);

                    return Task.FromResult<object>(ServerMemory(Place));
                }

                case "serverHistoryClear":
                    ServerHistory.ClearHistory();

                    return Task.FromResult<object>(ServerMemory(Id(A, "placeId", false)));

                default: return null;
            }
        }

        private static object WebhookState() => new { set = Webhook.IsSet, hint = Webhook.Hint };

        private static async Task<object> WebhookTestAsync()
        {
            string Error = await Webhook.SendTest();

            return new { ok = Error == null, error = Error };
        }

        // The blacklist of a place, the stored visit count, and fresh scores for the servers currently listed (blacklisting changes them).
        private static object ServerMemory(long Place)
        {
            var View = ServerHistory.Snapshot(Place);
            var Scores = new Dictionary<string, object>();

            if (Place > 0 && Place == ServerList.CurrentPlaceID)
                foreach (ServerData S in ServerList.servers.Where(s => s.type != "VIP" && !string.IsNullOrEmpty(s.id)).ToList())
                {
                    ServerLogic.Result R = ServerHistory.ScoreFor(S, View.Blacklist, View.Visits);

                    Scores[S.id] = new { score = R.Score, scoreTip = R.Tip, block = R.Block };
                }

            return new { blacklist = View.Blacklist, visits = ServerHistory.VisitCount(), scores = Scores };
        }
    }
}
