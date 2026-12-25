using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static RBX_Alt_Manager.Program;

namespace RBX_Alt_Manager.Classes
{
    // The favorite games list (FavoriteGames.json next to the exe). One list in memory for the classic Utilities window and the modern UI.
    public static class FavoritesStore
    {
        public static readonly string FileName = Path.Combine(Environment.CurrentDirectory, "FavoriteGames.json");

        private static readonly object SaveLock = new object();
        private static List<FavoriteGame> Items;

        // Loads the file once; throws when it exists but cannot be read (the caller reports it and may retry later).
        public static List<FavoriteGame> Load()
        {
            if (Items != null) return Items;

            List<FavoriteGame> Loaded = File.Exists(FileName) ? JsonConvert.DeserializeObject<List<FavoriteGame>>(File.ReadAllText(FileName)) ?? new List<FavoriteGame>() : new List<FavoriteGame>();

            return Items = Loaded;
        }

        public static void Save()
        {
            if (Items == null) return;

            lock (SaveLock)
            {
                Logger.Info($"Removing {Items.Count(x => x.Details == null)} favorite games because they have no GameDetails available!");

                Items.RemoveAll(f => f.Details == null); // Past favorite games' GameDetails are cached anyways so no need to worry about this

                File.WriteAllText(FileName, JsonConvert.SerializeObject(Items));
            }
        }

        // False when the list already has this place (a private server entry is always added).
        public static bool Add(FavoriteGame Game)
        {
            List<FavoriteGame> L = Load();

            // PlaceID stands in while Roblox's details are still loading, else two new favorites look like the same one
            if (string.IsNullOrEmpty(Game.PrivateServer) && L.Find(x => (x.Details?.placeId ?? x.PlaceID) == (Game.Details?.placeId ?? Game.PlaceID)) != null) return false;

            L.Add(Game);

            return true;
        }
    }

    // Looks up the region and ping of public servers by asking Roblox to "join" them (no game is started) and geolocating the machine address.
    // Used by both the classic server list and the modern UI. Create one per batch and dispose it.
    public sealed class RegionLoader : IDisposable
    {
        private readonly Account Acc;
        private readonly long ListedPlaceId;
        private readonly bool IsUniversePlace;
        private readonly long MainPlaceId;
        private readonly WebClient WC = new WebClient();
        private readonly Random RNG = new Random();
        private readonly Ping Pinger = new Ping();

        // MainPlaceId is the place in the launch box; when the listed place differs, the servers belong to a universe place and joining needs a teleport.
        public RegionLoader(Account Acc, long ListedPlaceId, long MainPlaceId)
        {
            this.Acc = Acc;
            this.ListedPlaceId = ListedPlaceId;
            this.MainPlaceId = MainPlaceId;

            IsUniversePlace = MainPlaceId > 0 && MainPlaceId != ListedPlaceId;
        }

        public Task Prepare() =>
            IsUniversePlace ? Acc.ExecuteAsync(AccountManager.GameJoinClient, Acc.MakeRequest("v1/join-game", Method.Post).AddHeader("Content-Type", "application/json").AddJsonBody(new { placeId = MainPlaceId })) : Task.CompletedTask;

        // Fills server.region (and ip/ping). Gives up after a few failed attempts; never throws.
        public async Task Load(ServerData server, CancellationToken Token, Action<ServerData> Changed)
        {
            try
            {
                for (int t = 0; t < 5 && !Token.IsCancellationRequested; t++)
                {
                    if (server.regionLoaded && !string.IsNullOrEmpty(server.ip))
                    {
                        PingReply reply = await Pinger.SendPingAsync(server.ip, 400);

                        if (reply.Status == IPStatus.Success)
                        {
                            server.ping = Convert.ToInt32(reply.RoundtripTime);
                            Changed(server);

                            return;
                        }

                        continue;
                    }

                    RestRequest request = new RestRequest("v1/join-game-instance", Method.Post);
                    request.AddCookie(".ROBLOSECURITY", Acc.SecurityToken, "/", ".roblox.com");
                    request.AddHeader("Content-Type", "application/json");

                    if (IsUniversePlace)
                        request.AddJsonBody(new { gameId = server.id, placeId = ListedPlaceId, isTeleport = true });
                    else
                        request.AddJsonBody(new { gameId = server.id, placeId = ListedPlaceId });

                    RestResponse response = await Acc.ExecuteAsync(AccountManager.GameJoinClient, request);

                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        server.region = $"{response.StatusCode}";
                        Changed(server);

                        return;
                    }

                    JObject JS = JObject.Parse(response.Content);
                    string IP = JS?["joinScript"]?.Value<JObject>()?["MachineAddress"]?.Value<string>() ?? string.Empty;

                    if (string.IsNullOrEmpty(IP))
                    {
                        if (!JoinErrors.TryGetValue(JS?["status"]?.Value<int>() ?? 0, out string ErrorMessage))
                            ErrorMessage = JS?["status"]?.Value<string>() ?? "?";

                        server.region = $"{JS?["message"]?.Value<string>() ?? "Error:"} {ErrorMessage}";
                        Changed(server);

                        return;
                    }

                    int N2 = RNG.Next(32, 50);
                    WC.Headers["User-Agent"] = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.{N2} (KHTML, like Gecko) Chrome/{string.Format("{0}.{1}.{2}.{3}", RNG.Next(93, 110), 0, RNG.Next(4950, 5162), RNG.Next(80, 212))} Safari/537.{N2}";

                    JObject IPJS = JObject.Parse(await WC.DownloadStringTaskAsync(AccountManager.General.Get<string>("IPApiLink").Replace("<ip>", IP)));

                    Logger.Info($"IP API Response: {IPJS}");

                    IPJS.Add("address", IP);
                    IPJS.Add("port", JS?["joinScript"]?.Value<JObject>()?["ServerPort"]?.Value<string>() ?? string.Empty);

                    server.ip = IP;
                    server.region = FormatRegion(IPJS);
                    server.regionLoaded = true;

                    Changed(server); // then loops once more to ping it
                }

                if (!server.regionLoaded) { server.region = "Failed"; Changed(server); }
            }
            catch (Exception x)
            {
                Logger.Warn($"Region lookup failed: {x.GetType().Name}: {RedactingPatternLayout.Redact(x.Message)}");

                if (!server.regionLoaded) server.region = "Failed";

                Changed(server);
            }
        }

        private static string FormatRegion(JObject IPJS)
        {
            string Format = AccountManager.General.Get<string>("ServerRegionFormat");

            if (string.IsNullOrEmpty(Format)) Format = "<city>, <region_code>";

            string Region = Format;

            foreach (Match m in Regex.Matches(Format, @"<(\w+)>"))
                Region = Region.Replace(m.Value, IPJS?[m.Groups[1].Value]?.Value<string>() ?? "?");

            return Region;
        }

        public void Dispose()
        {
            WC.Dispose();
            Pinger.Dispose();
        }

        public static readonly Dictionary<int, string> JoinErrors = new Dictionary<int, string>
        {
            { 6, "Server Full" },
            { 11, "Server no longer available" },
            { 12, "No Access" }
        };
    }

    // The Roblox requests behind the Utilities window (server list, games, universes, outfits): written once, used by the classic form and the modern UI.
    public static class ServerTools
    {
        public static string Describe(RestResponse Response)
        {
            if ((int)Response.StatusCode == 429) return "Roblox is rate limiting requests right now. Wait a minute and try again.";
            if (Response.StatusCode == 0) return "Could not reach Roblox. Check your internet connection.";

            return $"Roblox answered {(int)Response.StatusCode} {Response.StatusCode}.";
        }

        // One page of public servers. Cursor "_" or empty starts at the beginning.
        public static async Task<(ServersInfo Page, string Error)> PublicServers(long PlaceId, string Cursor, bool Ascending = true)
        {
            bool First = string.IsNullOrEmpty(Cursor) || Cursor == "_";
            RestRequest request = new RestRequest($"v1/games/{PlaceId}/servers/public?" + (Ascending ? "sortOrder=Asc&" : "") + "limit=100" + (First ? "" : "&cursor=" + Uri.EscapeDataString(Cursor)), Method.Get);
            RestResponse response = await ServerList.GamesClient.ExecuteAsync(request);

            if (response.StatusCode != HttpStatusCode.OK) return (null, Describe(response));

            try { return (JsonConvert.DeserializeObject<ServersInfo>(response.Content), null); }
            catch (JsonException) { return (null, "Roblox sent a server list this app could not read."); }
        }

        // One page of the account's private (VIP) servers. Blocks on the network.
        public static (ServersInfo Page, string Error) VipServers(Account Acc, long PlaceId, string Cursor)
        {
            bool First = string.IsNullOrEmpty(Cursor) || Cursor == "_";
            RestRequest request = Acc.MakeRequest($"v1/games/{PlaceId}/servers/VIP?sortOrder=Asc&limit=25" + (First ? "" : "&cursor=" + Uri.EscapeDataString(Cursor)), Method.Get).AddHeader("Accept", "application/json");
            RestResponse response = Acc.Execute(ServerList.GamesClient, request);

            if (response.StatusCode != HttpStatusCode.OK) return (null, Describe(response));

            try { return (JsonConvert.DeserializeObject<ServersInfo>(response.Content), null); }
            catch (JsonException) { return (null, "Roblox sent a server list this app could not read."); }
        }

        // The headshot URL used to recognise a player in a server's player tokens.
        public static async Task<(string Url, string Error)> Headshot(long UserId)
        {
            RestResponse response = await ServerList.ThumbClient.ExecuteAsync(new RestRequest($"v1/users/avatar-headshot?size=48x48&format=png&userIds={UserId}", Method.Get));

            if (response.StatusCode != HttpStatusCode.OK) return (null, $"Failed to get the avatar of that user. {Describe(response)}");

            Avatar Found = JsonConvert.DeserializeObject<AvatarRoot>(response.Content)?.data?.FirstOrDefault();

            if (Found == null) return (null, "That user has no avatar image to look for.");

            return (Found.imageUrl, null);
        }

        // True when the target player (by headshot URL) is in this server. Needs one thumbnail request per server.
        public static async Task<bool> ServerHasAvatar(ServerData Server, string AvatarUrl)
        {
            RestRequest batch = new RestRequest("v1/batch", Method.Post);

            batch.AddJsonBody(Server.playerTokens.ConvertAll(s => new TokenRequest(s)));

            RestResponse response = await ServerList.ThumbClient.ExecuteAsync(batch);

            if (!response.IsSuccessful) return false;

            TokenAvatarRoot Avatars = JsonConvert.DeserializeObject<TokenAvatarRoot>(response.Content);

            return Avatars?.data != null && Avatars.data.Exists(x => x.imageUrl == AvatarUrl);
        }

        public static int LikeRatio(long Up, long Down) => Up > 0 ? (int)((decimal)(Up / (double)(Up + Down)) * 100) : 0;

        // The Games tab search: the top games when there is no term, otherwise a keyword search. Content is Roblox's JSON, the caller parses it.
        public static Task<RestResponse> SearchGamesRaw(string Term, int Page) =>
            string.IsNullOrEmpty(Term)
                ? ServerList.GamesClient.ExecuteAsync(new RestRequest(string.Format("v1/games/list?model.startRows={0}&model.maxRows=50", Page * 50), Method.Get))
                : AccountManager.MainClient.ExecuteAsync(new RestRequest($"games/list-json?keyword={Uri.EscapeDataString(Term)}&startRows={Page * 40}&maxRows=40", Method.Get));

        private static readonly RestClient ApisClient = new RestClient("https://apis.roblox.com/");

        // Roblox removed the endpoints SearchGamesRaw uses (404), so the modern Games tab reads the ones the Roblox site uses today (public, no cookie):
        // omni-search for a term (40 per page, paged by a token), the "Top Playing Now" sort when there is none. Items carry universeId/rootPlaceId/name/playerCount/votes.
        public static async Task<(JArray Items, bool More, string Error)> SearchGames(string Term, int Page)
        {
            RestRequest Request;

            if (string.IsNullOrEmpty(Term))
            {
                if (Page > 0) return (new JArray(), false, null);

                Request = new RestRequest($"explore-api/v1/get-sort-content?sessionId={Guid.NewGuid()}&sortId=top-playing-now&device=computer&country=all", Method.Get);
            }
            else
            {
                Request = new RestRequest($"search-api/omni-search?searchQuery={Uri.EscapeDataString(Term)}&sessionId={Guid.NewGuid()}&pageType=all", Method.Get);

                if (Page > 0) Request.AddQueryParameter("pageToken", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"start\":{Page * 40},\"count\":40,\"endOfPage\":false}}")));
            }

            RestResponse Response = await ApisClient.ExecuteAsync(Request);

            if (Response.StatusCode != System.Net.HttpStatusCode.OK) return (null, false, Describe(Response));

            try
            {
                JObject Root = JObject.Parse(Response.Content);

                if (string.IsNullOrEmpty(Term)) return (Root["games"] as JArray ?? new JArray(), false, null);

                JArray Items = new JArray();

                foreach (JToken Group in Root["searchResults"] as JArray ?? new JArray())
                    if ((string)Group["contentGroupType"] == "Game")
                        foreach (JToken Item in Group["contents"] as JArray ?? new JArray()) Items.Add(Item);

                return (Items, Items.Count > 0 && !string.IsNullOrEmpty((string)Root["nextPageToken"]), null);
            }
            catch (Exception) { return (null, false, "Roblox sent a game list this app could not read."); }
        }

        // The name of the game a place belongs to, or null. Needs no login.
        public static async Task<string> GameName(long PlaceId)
        {
            RestResponse Resp = await ApisClient.ExecuteAsync(new RestRequest($"universes/v1/places/{PlaceId}/universe"));
            string Universe = Resp.IsSuccessful ? JObject.Parse(Resp.Content)["universeId"]?.Value<string>() : null;

            if (string.IsNullOrEmpty(Universe)) return null;

            Resp = await ServerList.GamesClient.ExecuteAsync(new RestRequest($"v1/games?universeIds={Universe}"));

            return Resp.IsSuccessful ? JObject.Parse(Resp.Content)["data"]?.FirstOrDefault()?["name"]?.Value<string>() : null;
        }

        // The universe a place belongs to, or null. Needs a valid account. Blocks on the network.
        public static string UniverseIdOf(Account Acc, long PlaceId)
        {
            RestResponse Resp = Acc.Execute(ServerList.GamesClient, Acc.MakeRequest($"v1/games/multiget-place-details?placeIds={PlaceId}"));

            if (!Resp.IsSuccessful) return null;

            JArray Details = JArray.Parse(Resp.Content);

            return Details.HasValues ? Details[0]?["universeId"]?.Value<string>() : null;
        }

        // Every place of a universe (follows the paging cursor, at most 20 pages).
        public static async Task<(List<(long Id, string Name)> Places, string Error)> UniversePlaces(string UniverseId)
        {
            List<(long, string)> Places = new List<(long, string)>();
            string Cursor = "";

            for (int Pages = 0; Pages < 20; Pages++)
            {
                RestResponse Resp = await ServerList.DevelopClient.ExecuteAsync(new RestRequest($"v1/universes/{UniverseId}/places?sortOrder=Asc&limit=100&cursor={Uri.EscapeDataString(Cursor)}"));

                if (!Resp.IsSuccessful) return (Places.Count > 0 ? Places : null, Describe(Resp));

                JObject Details = JObject.Parse(Resp.Content);

                if (Details["data"] is JArray Data)
                    foreach (JToken Place in Data)
                        Places.Add((Place["id"].Value<long>(), Place["name"].Value<string>()));

                Cursor = Details["nextPageCursor"]?.Type == JTokenType.String ? Details["nextPageCursor"].Value<string>() : null;

                if (string.IsNullOrEmpty(Cursor)) break;
            }

            return (Places, null);
        }

        // The user's saved outfits (id, name). Roblox allows few enough that one page is enough.
        public static async Task<(List<(long Id, string Name)> Outfits, string Error)> Outfits(long UserId)
        {
            RestResponse Resp = await AccountManager.AvatarClient.ExecuteAsync(new RestRequest($"v1/users/{UserId}/outfits?page=1&itemsPerPage=50"));

            if (!Resp.IsSuccessful) return (null, Describe(Resp));

            List<(long, string)> List = new List<(long, string)>();

            if (JObject.Parse(Resp.Content)["data"] is JArray Data)
                foreach (JToken Outfit in Data)
                    List.Add((Outfit["id"].Value<long>(), Outfit["name"].Value<string>()));

            return (List, null);
        }

        // The favorite for the place (and private server link) currently in the launch boxes; the name comes from Roblox. Error is set when it can't be made.
        public static async Task<(FavoriteGame Game, string Error)> NewFavorite(string PlaceId, string JobId, Action Save)
        {
            string AssetId = PlaceId;

            if (!string.IsNullOrEmpty(JobId) && JobId.Contains("privateServerLinkCode") && Regex.IsMatch(JobId, @"\/games\/(\d+)\/"))
                AssetId = Regex.Match(JobId, @"\/games\/(\d+)\/").Groups[1].Value;

            RestRequest request = new RestRequest($"v2/assets/{AssetId}/details", Method.Get);
            request.AddHeader("Accept", "application/json");
            RestResponse response = await AccountManager.EconClient.ExecuteAsync(request);

            Logger.Info($"MarketResponse for {AssetId}: [{response.StatusCode}] {response.Content}");

            if (!response.IsSuccessful || response.StatusCode != HttpStatusCode.OK || !long.TryParse(PlaceId, out long Place))
                return (null, $"Can't add {AssetId} to favorites. [{response.StatusCode} {response.StatusDescription}]");

            ProductInfo placeInfo = JsonConvert.DeserializeObject<ProductInfo>(response.Content);

            return (!string.IsNullOrEmpty(JobId) && JobId.Contains("privateServerLinkCode") ? new FavoriteGame($"{placeInfo.Name} (VIP)", Place, JobId, Save) : new FavoriteGame(placeInfo.Name, Place, Save), null);
        }

        // The JSON Account.SetAvatar understands, or null when Roblox refused.
        public static async Task<string> OutfitDetails(long OutfitId)
        {
            RestResponse Details = await AccountManager.AvatarClient.ExecuteAsync(new RestRequest($"v1/outfits/{OutfitId}/details", Method.Get));

            return Details.IsSuccessful ? Details.Content : null;
        }
    }
}
