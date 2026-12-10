using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    // The commands of the "Servers & Games" area (the old Utilities window: servers, games, favorites, universe, outfits, watcher) and of the
    // account utilities dialog (AccountUtils). The work itself lives in ServerTools / Account / ServerList so the classic windows share it.
    public partial class ModernBridge
    {
        private static readonly Regex JobIdText = new Regex(@"^[0-9A-Za-z:_\-]{1,64}$", RegexOptions.Compiled);
        private static readonly string[] WatcherBools = { "enabled", "exitOnBeta", "exitIfNoConnection", "saveWindowPositions", "verifyDataModel", "ignoreExisting", "closeWindowTitle", "closeMemory" };
        private static readonly string[] WatcherNumbers = { "timeout", "memoryLow", "scanInterval", "readInterval" };

        private CancellationTokenSource ToolCts; // the one server search / region lookup that may run at a time

        // ---- argument checks ----

        // A Roblox id (place, universe, outfit, user): a positive whole number.
        private static long Id(JObject A, string Key, bool Required = true)
        {
            JToken T = A[Key];

            if (T == null || T.Type == JTokenType.Null) { if (Required) throw new BridgeException("Missing value."); return 0; }
            if (T.Type != JTokenType.Integer) throw new BridgeException("Invalid value.");

            long V = (long)T;

            if (V <= 0 || V > 9007199254740991L) throw new BridgeException("Invalid value.");

            return V;
        }

        private static int Int(JObject A, string Key, int Min, int Max)
        {
            if (A[Key]?.Type != JTokenType.Integer) throw new BridgeException("Invalid value.");

            long V = (long)A[Key];

            if (V < Min || V > Max) throw new BridgeException("Invalid value.");

            return (int)V;
        }

        // A cursor handed out by Roblox: opaque, but short and plain text.
        private static string Cursor(JObject A)
        {
            string C = Str(A, "cursor", 400);

            if (!string.IsNullOrEmpty(C) && !Regex.IsMatch(C, @"^[A-Za-z0-9+/=_\-.]+$")) throw new BridgeException("Invalid value.");

            return C;
        }

        // The account a request is made with: the one the page names, or (like the classic window) the last account that worked.
        private static Account Actor(JObject A, bool Optional)
        {
            if (A["userId"] != null && A["userId"].Type != JTokenType.Null) return One(A);

            return Optional && AccountManager.LastValidAccount != null ? AccountManager.LastValidAccount : throw new BridgeException("Select an account on the Accounts page first.");
        }

        private static string Clip(string S, int Max) => S == null ? string.Empty : S.Length > Max ? S.Substring(0, Max) : S;

        // Only Roblox CDN thumbnails are ever handed to the page (the CSP allows nothing else).
        private static string SafeImage(string Url) => !string.IsNullOrEmpty(Url) && ModernShell.IsRobloxCdnImage(Url) ? Url : null;

        private static object ServerDto(ServerData S) => ServerDto(S, ServerList.CurrentPlaceID, null);

        // A whole list at once: the blacklist and history are copied once, not per server.
        private static object[] ServerDtos(IEnumerable<ServerData> Servers, long Place)
        {
            var View = ServerHistory.Snapshot(Place);

            return Servers.Select(S => ServerDto(S, Place, View)).ToArray();
        }

        private static object ServerDto(ServerData S, long Place, (List<string> Blacklist, List<ServerLogic.Visit> Visits)? View)
        {
            ServerLogic.Result Scored = null;

            if (S.type != "VIP") { var V = View ?? ServerHistory.Snapshot(Place); Scored = ServerHistory.ScoreFor(S, V.Blacklist, V.Visits); }

            return new
            {
                score = Scored?.Score, scoreTip = Scored?.Tip, block = Scored?.Block, // 0..100, how it was worked out, and "full" / "blacklisted" when forced to 0
                id = S.id,
                jobId = S.type == "VIP" ? "VIP:" + S.accessCode : S.id,
                type = S.type ?? "Public",
                name = S.type == "VIP" ? Clip(S.name, 100) : null,
                playing = S.playing,
                maxPlayers = S.maxPlayers,
                fps = double.TryParse(S.fps, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double F) ? Math.Round(F, 1) : (double?)null,
                ping = S.ping > 0 ? S.ping : (int?)null,
                region = S.region,
                regionLoaded = S.regionLoaded
            };
        }

        // ---- the commands ----

        private async Task<object> DispatchTools(string Cmd, JObject A)
        {
            switch (Cmd)
            {
                // -- window --
                case "winMinimize": Shell.Minimize(); return new { };
                case "winToggleMax": Shell.ToggleMaximize(); return new { maximized = Shell.Maximized };
                case "winExpand": Shell.Expand(); return new { maximized = Shell.Maximized };
                case "winState": return new { maximized = Shell.Maximized };
                case "winClose": Shell.BeginInvoke((Action)Shell.Close); return new { }; // same path as the old close button: FormClosing hands over to AccountManager

                case "copyText":
                    Clipboard.SetText(Str(A, "text", 20000, true));

                    return new { };

                // -- servers --
                case "serversPublic":
                {
                    long Place = Id(A, "placeId");
                    string Cursor = ModernBridge.Cursor(A);

                    if (string.IsNullOrEmpty(Cursor))
                    {
                        ServerList.servers.Clear(); // the web API's "SetRecommendedServer" reads this list, same as with the classic window
                        ServerList.CurrentPlaceID = Place;
                    }

                    (ServersInfo Page, string Error) = await ServerTools.PublicServers(Place, Cursor);

                    if (Error != null) throw new BridgeException(Error);

                    foreach (ServerData S in Page.data) { S.type = "Public"; ServerList.servers.Add(S); }

                    return new { servers = ServerDtos(Page.data, Place), next = string.IsNullOrEmpty(Page.nextPageCursor) ? null : Page.nextPageCursor };
                }

                case "serversVip":
                {
                    long Place = Id(A, "placeId");
                    Account Acc = One(A);
                    string Cursor = ModernBridge.Cursor(A);

                    (ServersInfo Page, string Error) = await Task.Run(() => ServerTools.VipServers(Acc, Place, Cursor));

                    if (Error != null) throw new BridgeException(Error);

                    foreach (ServerData S in Page.data) { S.id = S.name; S.type = "VIP"; ServerList.servers.Add(S); }

                    return new { servers = ServerDtos(Page.data, Place), next = string.IsNullOrEmpty(Page.nextPageCursor) ? null : Page.nextPageCursor };
                }

                case "serversCancel": ToolCts?.Cancel(); return new { };

                case "serversFindPlayer": return StartFindPlayer(Str(A, "username", 50, true).Trim(), Id(A, "placeId"));

                case "serversRegions": return StartRegions(Actor(A, true), Id(A, "placeId"), Id(A, "mainPlaceId", false), A);

                // "Join Server" with a different place ID in the classic window: sets the server for the account's next teleport instead of launching.
                case "serverSet":
                {
                    Account Acc = One(A);
                    long Place = Id(A, "placeId");
                    string Job = Str(A, "jobId", 100, true);

                    if (!JobIdText.IsMatch(Job)) throw new BridgeException("That isn't a server (Job) ID.");

                    string Result = await Task.Run(() => { string R = Acc.SetServer(Place, Job, out bool Ok); return Ok ? null : R; });

                    if (Result != null) throw new BridgeException(Clip(Result, 300));

                    return new { };
                }

                // -- games --
                case "gamesSearch": return await SearchGames(Str(A, "term", 100) ?? string.Empty, Int(A, "page", 0, 999999));

                case "thumbs":
                {
                    string Kind = Str(A, "kind", 10, true);

                    if (Kind != "place" && Kind != "outfit") throw new BridgeException("Invalid value.");
                    if (!(A["ids"] is JArray Arr) || Arr.Count > 60 || Arr.Any(t => t.Type != JTokenType.Integer || (long)t <= 0)) throw new BridgeException("Invalid value.");

                    List<long> Ids = Arr.Select(t => (long)t).Distinct().ToList();
                    Task<string>[] Jobs = Ids.Select(i => Batch.GetImage(i, Kind == "place" ? "PlaceIcon" : "Outfit", "150x150")).ToArray();
                    Task All = Task.WhenAll(Jobs);

                    await Task.WhenAny(All, Task.Delay(20000));

                    Dictionary<string, string> Map = new Dictionary<string, string>();

                    for (int i = 0; i < Ids.Count; i++)
                        if (Jobs[i].Status == TaskStatus.RanToCompletion && SafeImage(Jobs[i].Result) is string Url) Map[Ids[i].ToString()] = Url;

                    return new { images = Map };
                }

                case "copyPlaceDetails":
                {
                    long Place = Id(A, "placeId");
                    Account Acc = Actor(A, true);
                    string Json = await Task.Run(() => { RestSharp.RestResponse R = Acc.Execute(ServerList.GamesClient, Acc.MakeRequest($"v1/games/multiget-place-details?placeIds={Place}")); return R.IsSuccessful ? R.Content : null; });

                    if (Json == null) throw new BridgeException("Roblox would not give the details. Select an account with a valid session.");

                    Clipboard.SetText(Json);

                    return new { };
                }

                case "recentGames": return new { games = AM.RecentPlaces().Take(50).Select(p => new { placeId = p.PlaceId, name = Clip(p.Name, 100) }).ToArray() };

                // -- favorites --
                case "favoritesList": return FavoritesDto();

                case "favoriteAdd":
                {
                    string Name = Str(A, "name", 100, true).Trim();

                    return AddFavorite(new FavoriteGame(Name.Length == 0 ? "???" : Name, Id(A, "placeId"), FavoritesStore.Save));
                }

                case "favoriteAddCurrent":
                {
                    string Place = Id(A, "placeId").ToString(), Job = Str(A, "jobId", 1000) ?? string.Empty;
                    (FavoriteGame Game, string Error) = await ServerTools.NewFavorite(Place, Job, FavoritesStore.Save);

                    if (Game == null) throw new BridgeException(Error);

                    return AddFavorite(Game);
                }

                case "favoriteRename":
                {
                    FavoriteGame Game = Favorite(A);
                    string Name = Str(A, "name", 100, true).Trim();

                    if (Name.Length == 0) throw new BridgeException("Enter a name.");

                    Game.Name = Name;
                    FavoritesStore.Save();

                    return FavoritesDto();
                }

                case "favoriteRemove":
                    FavoritesStore.Load().Remove(Favorite(A));
                    FavoritesStore.Save();

                    return FavoritesDto();

                case "favoriteUse":
                {
                    FavoriteGame Game = Favorite(A);

                    return new { placeId = Game.Details?.placeId ?? Game.PlaceID, jobId = Game.PrivateServer ?? string.Empty };
                }

                // -- universe --
                case "universeOf":
                {
                    long Place = Id(A, "placeId");
                    Account Acc = Actor(A, true);
                    string Universe = await Task.Run(() => ServerTools.UniverseIdOf(Acc, Place));

                    if (Universe == null) throw new BridgeException("Roblox did not know that place. Check the ID, and that the account's session is valid.");

                    return new { universeId = Universe };
                }

                case "universePlaces":
                {
                    (List<(long Id, string Name)> Places, string Error) = await ServerTools.UniversePlaces(Id(A, "universeId").ToString());

                    if (Places == null) throw new BridgeException(Error ?? "No places found.");

                    return new { places = Places.Select(p => new { placeId = p.Id, name = Clip(p.Name, 100) }).ToArray(), partial = Error != null };
                }

                // -- outfits --
                case "outfits":
                {
                    string Name = Str(A, "username", 50, true).Trim();

                    if (Name.Length == 0) throw new BridgeException("Enter a username.");

                    long UserId = 0;

                    if (!await Task.Run(() => AccountManager.GetUserID(Name, out UserId, out _))) throw new BridgeException($"Roblox has no user called {Name}.");

                    (List<(long Id, string Name)> Outfits, string Error) = await ServerTools.Outfits(UserId);

                    if (Outfits == null) throw new BridgeException(Error);

                    return new { userId = UserId, outfits = Outfits.Select(o => new { id = o.Id, name = Clip(o.Name, 100) }).ToArray() };
                }

                case "outfitWear":
                {
                    Account Acc = One(A);
                    string Details = await ServerTools.OutfitDetails(Id(A, "outfitId"));

                    if (Details == null) throw new BridgeException("Roblox would not give that outfit's details.");

                    await Task.Run(() => Acc.SetAvatar(Details));

                    return new { };
                }

                case "outfitCopy":
                {
                    string Details = await ServerTools.OutfitDetails(Id(A, "outfitId"));

                    if (Details == null) throw new BridgeException("Roblox would not give that outfit's details.");

                    Clipboard.SetText(Details);

                    return new { };
                }

                case "avatarWearCustom":
                {
                    Account Acc = One(A);
                    string Json = Str(A, "json", 200000, true);

                    if (!Json.TryParseJson(out object _)) throw new BridgeException("That isn't valid avatar JSON.");

                    await Task.Run(() => Acc.SetAvatar(Json));

                    return new { };
                }

                // -- watcher --
                case "watcherGet": return AM.Servers.WatcherState();

                case "watcherSet":
                {
                    string Key = Str(A, "key", 30, true);
                    object Value;

                    if (WatcherBools.Contains(Key)) Value = Bool(A, "value");
                    else if (WatcherNumbers.Contains(Key)) Value = Int(A, "value", 0, 100000);
                    else if (Key == "windowTitle") Value = Str(A, "value", 100) ?? string.Empty;
                    else throw new BridgeException("That setting can't be changed here.");

                    AM.Servers.SetWatcherOption(Key, Value);

                    return AM.Servers.WatcherState();
                }

                case "openRobloxLogs": ServerList.OpenRobloxLogs(); return new { };

                // -- account utilities --
                case "utilFollowPrivacy": return await Util(One(A), Acc => Acc.SetFollowPrivacy(Int(A, "level", 0, 4), true));

                case "utilSignOut": return await Util(One(A), Acc => Acc.LogOutOfOtherSessions(false, true));

                case "utilUnlockPin":
                {
                    string Pin = Str(A, "pin", 4, true);

                    if (!Regex.IsMatch(Pin, @"^\d{4}$")) throw new BridgeException("A PIN is exactly 4 digits.");

                    return await Util(One(A), Acc => Acc.UnlockPin(Pin));
                }

                case "utilChangePassword":
                {
                    string Current = Str(A, "current", 200, true), New = Str(A, "new", 200, true);

                    if (New.Length < 8) throw new BridgeException("The new password must be at least 8 characters.");

                    return await Util(One(A), Acc => Acc.ChangePassword(Current, New, true));
                }

                case "utilChangeEmail":
                {
                    string Password = Str(A, "password", 200, true), Email = Str(A, "email", 254, true).Trim();

                    if (!Regex.IsMatch(Email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) throw new BridgeException("That doesn't look like an email address.");

                    return await Util(One(A), Acc => Acc.ChangeEmail(Password, Email, true));
                }

                case "utilBlock":
                {
                    Account Acc = One(A);
                    string Name = Str(A, "username", 50, true).Trim();
                    bool Unblocked = false;

                    try
                    {
                        if (!await Task.Run(() => Acc.TogglePlayerBlocked(Name, ref Unblocked, true))) throw new BridgeException($"Failed to {(Unblocked ? "unblock" : "block")} {Name}.");
                    }
                    catch (BridgeException) { throw; }
                    catch (Exception x) { throw new BridgeException($"Failed to block or unblock {Name}: {RedactingPatternLayout.Redact(x.Message)}"); }

                    AccountManager.SetStatus($"{(Unblocked ? "Unb" : "B")}locked {Name}");

                    return new { unblocked = Unblocked };
                }

                case "utilDisplayName":
                {
                    Account Acc = One(A);
                    string Name = Str(A, "name", 30, true).Trim();

                    try { await Task.Run(() => Acc.SetDisplayName(Name)); }
                    catch (Exception x) { throw new BridgeException(Clip(RedactingPatternLayout.Redact(x.Message), 300)); }

                    AccountManager.SetStatus($"Set {Acc.Username}'s Display Name to {Name}");

                    return new { };
                }

                case "utilAddFriend": return await Util(One(A), Acc => Acc.SendFriendRequest(Str(A, "username", 50, true).Trim()), "Roblox refused the friend request (wrong username, already friends, or too many requests).");

                default:
                {
                    Task<object> Group = DispatchClients(Cmd, A) ?? DispatchExtras(Cmd, A);

                    return Group != null ? await Group : DispatchLaunch(Cmd, A);
                }
            }
        }

        // Runs one blocking account call off the UI thread. A false result becomes the error the dialog shows.
        private static async Task<object> Util(Account Acc, Func<Account, bool> Work, string Failure = null)
        {
            bool Ok;

            try { Ok = await Task.Run(() => Work(Acc)); }
            catch (BridgeException) { throw; }
            catch (Exception x)
            {
                Program.Logger.Warn($"Account utility failed: {x.GetType().Name}: {RedactingPatternLayout.Redact(x.Message)}");

                throw new BridgeException("Roblox did not accept that. Try again in a minute.");
            }

            if (!Ok)
            {
                bool PinLocked = false;

                try { PinLocked = !await Task.Run(() => Acc.CheckPin(true)); } catch { }

                throw new BridgeException(PinLocked ? "This account's PIN is locked. Unlock it first (Security section)." : Failure ?? "Roblox refused that. Check the values, and that the account's session is still valid.");
            }

            return new { };
        }

        // ---- favorites ----

        private static FavoriteGame Favorite(JObject A)
        {
            List<FavoriteGame> L = FavoritesStore.Load();
            int Index = Int(A, "index", 0, 100000);

            if (Index >= L.Count || (L[Index].Details?.placeId ?? L[Index].PlaceID) != Id(A, "placeId")) throw new BridgeException("The favorites list changed. Reopen the tab.");

            return L[Index];
        }

        private static object FavoritesDto()
        {
            try
            {
                return new { favorites = FavoritesStore.Load().Select((f, i) => new { index = i, placeId = f.Details?.placeId ?? f.PlaceID, name = Clip(f.Name, 100), vip = !string.IsNullOrEmpty(f.PrivateServer) }).ToArray() };
            }
            catch (Exception x)
            {
                Program.Logger.Warn($"Could not load favorites: {x.Message}");

                throw new BridgeException("The favorites file could not be read.");
            }
        }

        private static object AddFavorite(FavoriteGame Game)
        {
            // Roblox details arrive a moment later; only then can the entry be saved (entries without details are dropped on save, as in the classic window).
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 90 && Game.Details == null; i++) await Task.Delay(1000);

                if (Game.Details != null) FavoritesStore.Save();
            });

            bool Added = FavoritesStore.Add(Game);

            return new { added = Added, list = FavoritesDto() };
        }

        // ---- games ----

        private static async Task<object> SearchGames(string Term, int Page)
        {
            (JArray Items, bool More, string Error) = await ServerTools.SearchGames(Term, Page);

            if (Error != null) throw new BridgeException(Error);

            object[] Games = Items.OfType<JObject>().Select(g =>
            {
                long Up = g["totalUpVotes"]?.Value<long?>() ?? 0, Down = g["totalDownVotes"]?.Value<long?>() ?? 0;

                return new
                {
                    placeId = g["rootPlaceId"]?.Value<long?>() ?? 0,
                    name = Clip(g["name"]?.Value<string>(), 100),
                    players = g["playerCount"]?.Value<int?>() ?? 0,
                    likeRatio = Up + Down > 0 ? ServerTools.LikeRatio(Up, Down) : (int?)null,
                    creator = Clip(g["creatorName"]?.Value<string>(), 50)
                };
            }).Where(g => g.placeId > 0).ToArray<object>();

            return new { games = Games, more = More };
        }

        // ---- long running server work ----

        private object StartFindPlayer(string Name, long Place)
        {
            if (ToolCts != null) throw new BridgeException("The server list is busy. Cancel the other lookup first.");
            if (Name.Length == 0) throw new BridgeException("Enter the username to look for.");

            CancellationTokenSource Cts = ToolCts = new CancellationTokenSource();

            Fire(async () =>
            {
                string Outcome = "none", Error = null;
                object Found = null;

                try
                {
                    long UserId = 0;

                    if (!await Task.Run(() => AccountManager.GetUserID(Name, out UserId, out _))) { Error = $"Roblox has no user called {Name}."; return; }

                    (string Avatar, string AvatarError) = await ServerTools.Headshot(UserId);

                    if (Avatar == null) { Error = AvatarError; return; }

                    string Cursor = "_";

                    for (int Pages = 1; Pages <= 100 && !string.IsNullOrEmpty(Cursor) && !Cts.IsCancellationRequested; Pages++)
                    {
                        (ServersInfo Page, string PageError) = await ServerTools.PublicServers(Place, Cursor, false);

                        if (PageError != null) { Error = PageError; return; }

                        Push("serversFind", new { state = "progress", page = Pages });

                        foreach (ServerData Server in Page.data)
                        {
                            if (Cts.IsCancellationRequested) break;

                            if (await ServerTools.ServerHasAvatar(Server, Avatar))
                            {
                                Server.type = "Public";
                                Found = ServerDto(Server, Place, null);
                                Outcome = "found";

                                return;
                            }
                        }

                        Cursor = Page.nextPageCursor;

                        await Task.Delay(750); // same pause as the classic window: Roblox rate-limits this
                    }

                    if (Cts.IsCancellationRequested) Outcome = "cancelled";
                }
                catch (Exception x)
                {
                    Program.Logger.Warn($"Player search failed: {x.GetType().Name}: {RedactingPatternLayout.Redact(x.Message)}");

                    Error = "The search stopped because of an error.";
                }
                finally
                {
                    ToolCts = null;
                    Cts.Dispose();

                    Push("serversFind", new { state = Error != null ? "error" : "done", outcome = Outcome, server = Found, error = Error });
                }
            });

            return new { started = true };
        }

        private object StartRegions(Account Acc, long Place, long MainPlace, JObject A)
        {
            if (ToolCts != null) throw new BridgeException("The server list is busy. Cancel the other lookup first.");
            if (!(A["ids"] is JArray Arr) || Arr.Count == 0 || Arr.Count > 16 || Arr.Any(t => t.Type != JTokenType.String || !JobIdText.IsMatch((string)t))) throw new BridgeException("Pick up to 16 servers."); // like the classic window: more than that gets rate limited

            List<ServerData> Servers = Arr.Select(t => (string)t).Distinct().Select(id => ServerList.servers.FirstOrDefault(s => s.id == id && s.type != "VIP") ?? throw new BridgeException("That server is no longer in the list.")).ToList();

            CancellationTokenSource Cts = ToolCts = new CancellationTokenSource();

            Fire(async () =>
            {
                string Failed = null;

                try
                {
                    if (!await Task.Run(() => Acc.GetCSRFToken(out _))) throw new BridgeException("That account's session has expired. Pick another account.");

                    foreach (ServerData S in Servers) if (!S.regionLoaded) S.region = "Loading";

                    foreach (ServerData S in Servers) Push("serverRegion", ServerDto(S));

                    using (RegionLoader Loader = new RegionLoader(Acc, Place, MainPlace))
                    {
                        await Loader.Prepare();

                        foreach (ServerData S in Servers)
                            await Loader.Load(S, Cts.Token, Changed => Push("serverRegion", ServerDto(Changed)));
                    }
                }
                catch (BridgeException x) { Failed = x.Message; }
                catch (Exception x)
                {
                    Program.Logger.Warn($"Region lookup stopped: {x.GetType().Name}: {RedactingPatternLayout.Redact(x.Message)}");

                    Failed = "The region lookup stopped because of an error.";
                }
                finally
                {
                    ToolCts = null;
                    Cts.Dispose();

                    Push("serversRegionsDone", new { error = Failed });
                }
            });

            return new { started = true, count = Servers.Count };
        }
    }
}
