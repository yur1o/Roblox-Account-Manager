using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    // The only door between the HTML page and the app. The page sends {id, cmd, args}; every command is on a fixed list and every argument is
    // type- and range-checked here. The page only ever receives DTOs built below: never the cookie, password, tracker id or the internal Fields (saved place, window position). The user's own custom fields are sent: they are shown in the UI.
    public partial class ModernBridge : IDisposable
    {
        private class BridgeException : Exception { public BridgeException(string Message) : base(Message) { } }

        private const int MaxMessage = 1500000;
        private const int MaxIds = 1000;

        private static readonly string[] Themes = { "dark", "light" };
        private static readonly string[] Accents = { "lime", "periwinkle", "orange", "cyan" };

        // Plain on/off options: page key -> INI section and key. These need nothing beyond writing the value, exactly like the classic window.
        private static readonly Dictionary<string, (string Section, string Name)> BoolSettings = new Dictionary<string, (string, string)>
        {
            ["checkForUpdates"] = ("General", "CheckForUpdates"),
            ["asyncJoin"] = ("General", "AsyncJoin"),
            ["disableAgingAlert"] = ("General", "DisableAgingAlert"),
            ["hideMultiAlert"] = ("General", "HideRbxAlert"),
            ["disableImages"] = ("General", "DisableImages"),
            ["shuffleLowest"] = ("General", "ShuffleChoosesLowestServer"),
            ["showPresence"] = ("General", "ShowPresence"),
            ["unlockFps"] = ("General", "UnlockFPS"),
            ["devMode"] = ("Developer", "DevMode"),
            ["webEveryRequest"] = ("WebServer", "EveryRequestRequiresPassword"),
            ["allowGetCookie"] = ("WebServer", "AllowGetCookie"),
            ["allowGetAccounts"] = ("WebServer", "AllowGetAccounts"),
            ["allowLaunch"] = ("WebServer", "AllowLaunchAccount"),
            ["allowEdit"] = ("WebServer", "AllowAccountEditing"),
            ["allowExternal"] = ("WebServer", "AllowExternalConnections"),
            // running clients: the automatic actions are off unless the user turns them on; hideClientCols only hides the table columns
            ["autoRelaunch"] = ("General", "ClientsRelaunch"),
            ["autoRejoin"] = ("General", "ClientsRejoin"),
            ["autoPause"] = ("General", "ClientsPause"),
            ["hideClientCols"] = ("General", "ModernHideClientCols"),
            // Discord alerts: each event is its own opt-in; nothing is sent until a webhook URL is set
            ["webhookExpired"] = ("General", "WebhookOnExpired"),
            ["webhookCrash"] = ("General", "WebhookOnCrash"),
            ["webhookGaveup"] = ("General", "WebhookOnGaveup"),
            ["webhookRun"] = ("General", "WebhookOnRun"),
            ["webhookBackup"] = ("General", "WebhookOnBackup"),
            ["webhookDaily"] = ("General", "WebhookOnDaily")
        };

        // Whole-number options with the same limits as the classic window's number boxes (and the value used when the INI has none).
        private static readonly Dictionary<string, (string Section, string Name, int Min, int Max, int Default)> NumSettings = new Dictionary<string, (string, string, int, int, int)>
        {
            ["launchDelay"] = ("General", "AccountJoinDelay", 0, 60, 8),
            ["maxRecentGames"] = ("General", "MaxRecentGames", 1, 30, 8),
            ["presenceRate"] = ("General", "PresenceUpdateRate", 1, 9999, 5),
            ["maxFps"] = ("General", "MaxFPSValue", ClientLogic.MinFps, ClientLogic.MaxFps, 60),
            ["webPort"] = ("WebServer", "WebServerPort", 1, 65535, 7963),
            ["relaunchDelay"] = ("General", "ClientsRelaunchDelay", 5, 600, 15),
            ["relaunchMax"] = ("General", "ClientsRelaunchMax", 1, ClientLogic.RelaunchMaxPerHourLimit, 3),
            ["webhookHour"] = ("General", "WebhookDailyHour", 0, 23, 9)
        };

        private static readonly Regex ActivityLine = new Regex(@"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)  (\S+)  (-|\S+ \(\d+\))(?:  (.*))?$", RegexOptions.Compiled);

        private readonly CoreWebView2 Core;
        private readonly ModernShell Shell;
        private readonly System.Windows.Forms.Timer Debounce = new System.Windows.Forms.Timer { Interval = 100 };
        private readonly LiveWall Wall;
        private CancellationTokenSource ImportCts;
        private bool BrowserLoginOpen;
        private string RestorePath;
        private bool Disposed;

        public bool PageSeen { get; private set; } // set by the first message from the page, cleared if the page process dies

        private static AccountManager AM => AccountManager.Instance;

        public ModernBridge(CoreWebView2 Core, ModernShell Shell)
        {
            this.Core = Core;
            this.Shell = Shell;

            Core.WebMessageReceived += OnMessage;
            Wall = new LiveWall(Shell, Push);
            Core.ProcessFailed += (s, e) =>
            {
                PageSeen = false;

                // only when the page itself is gone: a helper process (GPU...) restarts on its own and the page would not send its layout again
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) Wall.Release();
            };
            AccountManager.AccountsChanged += OnAccountsChanged;
            AccountManager.StatusChanged += OnStatus;
            Runner.Changed += Snapshot => Push("launchRun", Snapshot);
            ClientTracker.Updated += OnClients;
            MultiRoblox.Changed += OnMulti;
            if (AM.Gate == AccountManager.GateKind.None) StartBackground(); // behind the unlock / setup screen these wait until it is done
            Debounce.Tick += (s, e) => { Debounce.Stop(); PushAccounts(); };
        }

        private static void StartBackground()
        {
            ClientTracker.Start();
            Webhook.Start();
        }

        public void Dispose()
        {
            if (Disposed) return;

            Disposed = true;
            Wall.Dispose(); // puts every parked and spotlight window back where it was

            AccountManager.AccountsChanged -= OnAccountsChanged;
            AccountManager.StatusChanged -= OnStatus;
            ClientTracker.Updated -= OnClients;
            MultiRoblox.Changed -= OnMulti;
            Debounce.Dispose();

            try { ImportCts?.Cancel(); } catch { }
            try { ToolCts?.Cancel(); } catch { }
            Runner.Cancel();
        }

        // ---- transport ----

        public static bool IsTrustedSource(string Source) => Source != null && Source.StartsWith(ModernShell.Origin, StringComparison.Ordinal);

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

            if (Shell.InvokeRequired)
            {
                try { Shell.BeginInvoke((Action)(() => Post(Json))); }
                catch (InvalidOperationException) { } // closing

                return;
            }

            try { Core.PostWebMessageAsJson(Json); }
            catch (Exception x) { Program.Logger.Warn($"Modern UI post failed: {x.Message}"); }
        }

        private void OnAccountsChanged() { if (!Disposed) { Debounce.Stop(); Debounce.Start(); } }

        private void OnStatus(string Text) => Push("status", new { text = Text });
        private void OnClients(object Snapshot) { if (PageSeen) Push("clients", Snapshot); }
        private void OnMulti(string State) { if (PageSeen) Push("multi", new { state = State }); }

        private void PushAccounts() => Push("accounts", new { accounts = Dtos(), hide = AM.HideUsernamesOn });

        // ---- argument checks ----

        private static string Str(JObject A, string Key, int Max, bool Required = false)
        {
            JToken T = A[Key];

            if (T == null || T.Type == JTokenType.Null) { if (Required) throw new BridgeException("Missing value."); return null; }
            if (T.Type != JTokenType.String) throw new BridgeException("Invalid value.");

            string S = (string)T;

            if (S.Length > Max) throw new BridgeException("That value is too long.");
            if (Required && S.Length == 0) throw new BridgeException("Missing value.");

            return S;
        }

        private static bool Bool(JObject A, string Key)
        {
            if (A[Key]?.Type != JTokenType.Boolean) throw new BridgeException("Invalid value.");

            return (bool)A[Key];
        }

        private static List<long> IdList(JObject A, string Key = "userIds")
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
        private static List<Account> Accounts(JObject A, string Key = "userIds")
        {
            HashSet<long> Ids = new HashSet<long>(IdList(A, Key));

            return AccountManager.AccountsList.Where(a => a != null && Ids.Contains(a.UserID)).ToList();
        }

        private static Account One(JObject A)
        {
            if (A["userId"]?.Type != JTokenType.Integer) throw new BridgeException("Invalid account.");

            long Id = (long)A["userId"];

            return AccountManager.AccountsList.FirstOrDefault(a => a != null && a.UserID == Id) ?? throw new BridgeException("That account no longer exists.");
        }

        private static List<Account> NonEmpty(List<Account> L)
        {
            if (L.Count == 0) throw new BridgeException("Select at least one account first.");

            return L;
        }

        // ---- commands ----

        // Everything the page may ask behind a gate: the unlock itself (setEncryption too, at first-run setup only), the window buttons and the dialog replies.
        private static readonly string[] LockedOk = { "lockState", "unlock", "winMinimize", "winToggleMax", "winState", "winClose", "dialogShown", "dialogAnswer" };

        private async Task<object> Dispatch(string Cmd, JObject A, IReadOnlyList<object> Files)
        {
            if (AM.Gate != AccountManager.GateKind.None && !LockedOk.Contains(Cmd) && !(Cmd == "setEncryption" && AM.Gate == AccountManager.GateKind.Setup)) throw new BridgeException(AM.Gate == AccountManager.GateKind.Setup ? "Choose how to protect your accounts first." : "Unlock your accounts first.");

            switch (Cmd)
            {
                // the unlock screen: only the look comes back (theme and accent are not secret); the password goes in and is never returned
                case "lockState":
                    return new { gate = AM.Gate.ToString().ToLowerInvariant(), theme = Pick(AccountManager.General.Get("ModernTheme"), Themes), accent = Pick(AccountManager.General.Get("ModernAccent"), Accents) };

                case "unlock":
                {
                    string Error = await AM.UnlockFromModernAsync(Str(A, "password", 1000, true));

                    if (Error != null) throw new BridgeException(Error);

                    StartBackground();

                    return new { };
                }

                case "getState":
                    return new
                    {
                        accounts = Dtos(),
                        hide = AM.HideUsernamesOn,
                        settings = SettingsDto(),
                        recent = AM.RecentPlaces().Take(6).Select(p => new { placeId = p.PlaceId, name = p.Name }).ToArray(),
                        placeId = AccountManager.CurrentPlaceId,
                        followUser = AM.FollowUserText
                    };

                case "getSettings": return SettingsDto();
                case "setSetting": return SetSetting(Str(A, "key", 40, true), A["value"]);

                case "join":
                {
                    List<Account> Targets = NonEmpty(Accounts(A));
                    string Place = Str(A, "placeId", 500, true), Job = Str(A, "jobId", 1000) ?? string.Empty;

                    if (!AM.JoinAccounts(Targets, ref Place, ref Job)) throw new BridgeException("Enter a game's Place ID or its Roblox link.");

                    AM.PlaceText = Place; // saved with the other settings when the app closes
                    AccountManager.General.Set("SavedPlaceId", Place);

                    return new { placeId = Place, jobId = Job };
                }

                case "follow":
                {
                    List<Account> Targets = NonEmpty(Accounts(A));
                    string Name = Str(A, "username", 50, true).Trim();

                    if (Name.Length == 0) throw new BridgeException("Enter the username to follow.");

                    AM.FollowUserText = Name;
                    Fire(() => AM.FollowUser(Targets, Name));

                    return new { started = true };
                }

                case "remove": return new { removed = AM.RemoveAccounts(NonEmpty(Accounts(A))) };

                case "undoRemove": return new { restored = AM.UndoRemove() };

                case "checkSessions":
                {
                    List<Account> Targets = NonEmpty(Accounts(A));

                    Fire(() => AM.CheckSessionsFor(Targets));

                    return new { started = true };
                }

                case "setFavorite": AM.SetFavorite(NonEmpty(Accounts(A)), Bool(A, "value")); return new { };

                case "setTags":
                {
                    List<Account> Targets = NonEmpty(Accounts(A));

                    if (!(A["tags"] is JArray Arr) || Arr.Count > 20 || Arr.Any(t => t.Type != JTokenType.String || ((string)t).Length > 30)) throw new BridgeException("Tags must be short words (30 characters, at most 20 tags).");

                    AM.SetTags(Targets, Arr.Select(t => (string)t));

                    return new { };
                }

                case "setAlias": AM.ApplyAlias(new[] { One(A) }, Str(A, "text", 50, false) ?? throw new BridgeException("Invalid value.")); return new { };

                case "setDescription": AM.ApplyDescription(new[] { One(A) }, Str(A, "text", 5000, false) ?? throw new BridgeException("Invalid value.")); return new { };

                case "setGroup":
                    AM.MoveToGroup(NonEmpty(Accounts(A)), (Str(A, "name", 50, false) ?? string.Empty).Trim());

                    return new { };

                case "addViaBrowser":
                {
                    if (BrowserLoginOpen) throw new BridgeException("A login window is already open.");

                    BrowserLoginOpen = true;

                    Fire(async () => { try { await AM.AddViaBrowser(); } finally { BrowserLoginOpen = false; } });

                    return new { started = true };
                }

                case "importCookies": return StartImport(Str(A, "text", MaxMessage - 1000, true));

                case "cancelImport": ImportCts?.Cancel(); return new { };

                case "backup": return await Backup(A);
                case "pickRestoreFile": return PickRestoreFile();
                case "dropRestoreFile": return DropRestoreFile(Files);
                case "restore": return await Restore(A);
                case "getBackupInfo": return BackupInfo();

                // the game's name under the Place ID box; a lookup that fails or takes too long is just "no name"
                case "placeName":
                {
                    long PlaceId = Id(A, "placeId");
                    string Name = null, Icon = null;

                    if (PlaceId <= 0) throw new BridgeException("Invalid value.");

                    Task<string> Naming = ServerTools.GameName(PlaceId), Picture = Batch.GetImage(PlaceId, "PlaceIcon", "150x150"); // neither needs a login

                    try { Name = await Naming; }
                    catch (Exception x) { Program.Logger.Warn($"Game name lookup failed: {x.GetType().Name}"); }

                    try { Icon = SafeImage(await Picture); }
                    catch (Exception x) { Program.Logger.Warn($"Game icon lookup failed: {x.GetType().Name}"); }

                    return new { placeId = PlaceId, name = string.IsNullOrWhiteSpace(Name) ? null : Name, icon = Icon };
                }

                case "getActivity": return new { enabled = ActivityLog.Enabled, entries = Activity() };

                case "clearActivity":
                    if (Dialogs.Show("Delete the whole activity history? This can't be undone.", "Clear History", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return new { cleared = false };

                    ActivityLog.Clear();

                    return new { cleared = true };

                case "clearPasswords": AM.ClearSavedPasswords(); return new { };

                case "forceUpdate": AccountManager.ForceUpdate(); return new { };

                // in-page dialogs (Classes/Dialogs.cs): the page confirms it received one, then reports the button pressed
                case "dialogShown": Dialogs.OnShown(Int(A, "id", 1, int.MaxValue)); return new { };
                case "dialogAnswer": return new { accepted = Dialogs.OnAnswer(Int(A, "id", 1, int.MaxValue), Str(A, "button", 10, true), A["remember"]?.Type == JTokenType.Boolean && (bool)A["remember"]) };

                // encryption setup: passwords come in, never go back out (the reply carries only the resulting mode)
                case "setEncryption":
                {
                    string Mode = Str(A, "mode", 10, true);

                    if (Mode != "windows" && Mode != "password") throw new BridgeException("Unknown encryption method.");

                    string Error = AM.ChangeEncryption(Mode, Str(A, "current", 200) ?? string.Empty, Str(A, "password", 200) ?? string.Empty, Str(A, "confirm", 200) ?? string.Empty);

                    if (Error != null) throw new BridgeException(Error);

                    if (AM.Gate == AccountManager.GateKind.Setup) { AM.GateDone(); StartBackground(); } // first run: the choice was the last thing the app waited for

                    return new { mode = AM.EncryptionMode };
                }

                // missing-assets dialog (was MissingAssets): details and purchase always come from Roblox, never from the page's numbers
                case "assetInfo":
                {
                    long AssetId = Id(A, "assetId");
                    AssetDetails D = await AssetPurchase.FetchAsync(AssetId, One(A));
                    string Image = null;

                    try { Image = await Batch.GetImage(AssetId, "Asset"); } catch { }

                    return new { name = D?.Name ?? "Unknown", price = D?.Cost ?? -1, canBuy = D != null && D.Cost >= 0 && AssetPurchase.CanBuy(D.Raw), image = ModernShell.IsRobloxCdnImage(Image) ? Image : null };
                }

                case "assetBuy":
                {
                    Account Acc = One(A);
                    AssetDetails D = await AssetPurchase.FetchAsync(Id(A, "assetId"), Acc);

                    if (D == null || D.Cost < 0 || !AssetPurchase.CanBuy(D.Raw)) throw new BridgeException("This item can't be bought right now.");

                    if (!Dialogs.YesNoRemember($"Purchase {D.Name}", $"Are you sure you want to purchase {D.Name} for R${D.Cost}?", "This action is irreversible.", false)) return new { cancelled = true };

                    var Bought = await AssetPurchase.BuyAsync(Acc, D, $"R${D.Cost}");

                    return new { cancelled = false, ok = Bought.Ok, message = Bought.Message ?? "Could not start the purchase. Try again." };
                }

                default: return await DispatchTools(Cmd, A);
            }
        }

        // Starts long work on the UI thread (like the classic click handlers do) without making the page wait; failures are logged, the work reports its own result.
        private static async void Fire(Func<Task> Work)
        {
            try { await Work(); }
            catch (Exception x) { Program.Logger.Error($"Modern UI background task failed: {RedactingPatternLayout.Redact(x.Message)}"); }
        }

        // ---- DTOs ----

        private static long? Ms(DateTime? T)
        {
            if (T == null || T.Value.Year < 2001) return null;

            DateTime Utc = T.Value.Kind == DateTimeKind.Utc ? T.Value : T.Value.ToUniversalTime();

            return (long)(Utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private static object[] Dtos()
        {
            bool Hide = AM.HideUsernamesOn;

            return AccountManager.AccountsList.Where(a => a != null).Select(a => (object)new
            {
                userId = a.UserID,
                username = Hide ? string.Empty : a.Username,
                alias = a.Alias,
                description = a.Description,
                group = a.Group,
                tags = a.Tags ?? new List<string>(),
                favorite = a.Favorite,
                priority = a.Priority,
                customFields = (a.CustomFields ?? new Dictionary<string, string>()).Select(f => new { name = f.Key, value = f.Value }).ToArray(),
                sessionStatus = a.SessionStatus,
                sessionCheckedAt = Ms(a.SessionCheckedAt),
                lastUse = Ms(a.LastUse),
                presence = a.Presence != null ? a.Presence.userPresenceType.ToString() : "Offline"
            }).ToArray();
        }

        private static IniSection Section(string Name) => Name == "General" ? AccountManager.General : Name == "Developer" ? AccountManager.Developer : AccountManager.WebServer;

        // Everything the page may know about the settings. The web API password is never included, only whether one is set.
        private static object SettingsDto()
        {
            Dictionary<string, object> D = new Dictionary<string, object>
            {
                ["hideUsernames"] = AM.HideUsernamesOn,
                ["activityLog"] = AccountManager.General.Get<bool>("ActivityLog"),
                ["periodicSessionCheck"] = AccountManager.General.Get<bool>("PeriodicSessionCheck"),
                ["autoCookieRefresh"] = AccountManager.General.Get<bool>("AutoCookieRefresh"),
                ["multiRoblox"] = AccountManager.General.Get<bool>("EnableMultiRbx"),
                ["webhookSet"] = Webhook.IsSet, // the URL itself is never sent to the page
                ["webhookHint"] = Webhook.Hint,
                ["multiState"] = MultiRoblox.State, // off | waiting (Roblox holds the mutex) | active
                ["autoCloseLast"] = AccountManager.General.Get<bool>("AutoCloseLastProcess"),
                ["accountControl"] = AccountManager.AccountControl.Get<bool>("Enabled"),
                ["webApi"] = AccountManager.Developer.Get<bool>("EnableWebServer"),
                ["webPasswordSet"] = !string.IsNullOrEmpty(AccountManager.WebServer.Get("Password")),
                ["regionFormat"] = AccountManager.General.Get("ServerRegionFormat") ?? string.Empty,
                ["runOnStartup"] = AccountManager.GetRunOnStartup(),
                ["customClientSettings"] = AccountManager.HasCustomClientSettings(),
                ["modernUI"] = AccountManager.General.Get<bool>("ModernUI"),
                ["theme"] = Pick(AccountManager.General.Get("ModernTheme"), Themes),
                ["accent"] = Pick(AccountManager.General.Get("ModernAccent"), Accents),
                ["encryption"] = AM.EncryptionMode,
                ["customColumn"] = AccountManager.General.Get("ModernCustomColumn") ?? string.Empty, // the custom field shown as a column in the accounts table
                ["sortPriority"] = bool.TryParse(AccountManager.General.Get("ModernSortPriority"), out bool SortPriority) && SortPriority
            };

            // a hand-edited INI can hold anything: read leniently so one bad value can't break the whole page
            foreach (var B in BoolSettings) D[B.Key] = bool.TryParse(Section(B.Value.Section).Get(B.Value.Name), out bool V) && V;
            foreach (var N in NumSettings) D[N.Key] = int.TryParse(Section(N.Value.Section).Get(N.Value.Name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int V) ? Math.Min(Math.Max(V, N.Value.Min), N.Value.Max) : N.Value.Default;

            return D;
        }

        private static string Pick(string Value, string[] Allowed) => Allowed.Contains(Value) ? Value : Allowed[0];

        // Only these keys can be changed from the page. The risky ones go through the same confirmations as the classic window.
        private object SetSetting(string Key, JToken Value)
        {
            string Note = null;

            bool On() => Value?.Type == JTokenType.Boolean ? (bool)Value : throw new BridgeException("Invalid value.");
            string Text(string[] Allowed) => Value?.Type == JTokenType.String && Allowed.Contains((string)Value) ? (string)Value : throw new BridgeException("Invalid value.");
            void Save(string Sec, string Name, string V) { Section(Sec).Set(Name, V); AccountManager.IniSettings.Save("RAMSettings.ini"); }
            int Num(int Min, int Max) => Value?.Type == JTokenType.Integer && (long)Value >= Min && (long)Value <= Max ? (int)(long)Value : throw new BridgeException("Invalid value.");
            string Line(int Max) => Value?.Type == JTokenType.String && ((string)Value).Length <= Max && !((string)Value).Any(char.IsControl) ? (string)Value : throw new BridgeException("Invalid value."); // no line breaks: it is written into the INI

            switch (Key)
            {
                case "hideUsernames": AM.SetHideUsernames(On()); break;
                case "activityLog": Save("General", "ActivityLog", On() ? "true" : "false"); break;
                case "periodicSessionCheck": AM.SetPeriodicSessionCheck(On()); break;
                case "autoCookieRefresh": AM.SetAutoCookieRefresh(On()); break; // declining leaves it off
                case "multiRoblox": AM.SetMultiRoblox(On()); break;
                case "accountControl":
                    if (On()) AM.EnableAccountControl(); else AM.SetAccountControlEnabled(false);
                    break;
                case "webApi": Save("Developer", "EnableWebServer", On() ? "true" : "false"); Note = "Restart the app to apply this."; break;
                case "allowExternal": Save("WebServer", "AllowExternalConnections", On() ? "true" : "false"); Note = "Restart the app to apply this. It also needs admin privileges."; break;
                case "webPort": Save("WebServer", "WebServerPort", Num(1, 65535).ToString(CultureInfo.InvariantCulture)); Note = "Restart the app to apply the new port."; break;
                case "webPassword":
                {
                    // same character rule as the classic box (it strips everything else); the server ignores passwords under 6 characters, so refuse them
                    string Pw = Value?.Type == JTokenType.String ? (string)Value : throw new BridgeException("Invalid value.");

                    if (Pw.Length > 0 && (Pw.Length < 6 || Pw.Length > 100 || !Regex.IsMatch(Pw, "^[0-9a-zA-Z ]+$"))) throw new BridgeException("Use 6 or more letters, numbers or spaces.");

                    Save("WebServer", "Password", Pw);
                    Note = "Restart the app to apply the new password.";
                    break;
                }
                case "regionFormat": Save("General", "ServerRegionFormat", Line(100)); break;
                case "runOnStartup": AccountManager.SetRunOnStartup(On()); break;
                case "customClientSettings":
                    if (On()) PickCustomClientSettings(); else AccountManager.ClearCustomClientSettings();
                    break;
                case "modernUI": Save("General", "ModernUI", On() ? "true" : "false"); Note = "The window changes after you restart the app."; break;
                case "theme": Save("General", "ModernTheme", Text(Themes)); break;
                case "accent": Save("General", "ModernAccent", Text(Accents)); break;
                case "customColumn": Save("General", "ModernCustomColumn", Line(30).Trim()); break;
                case "sortPriority": Save("General", "ModernSortPriority", On() ? "true" : "false"); break;
                default:
                    if (BoolSettings.TryGetValue(Key, out var B)) Save(B.Section, B.Name, On() ? "true" : "false");
                    else if (NumSettings.TryGetValue(Key, out var N)) Save(N.Section, N.Name, Num(N.Min, N.Max).ToString(CultureInfo.InvariantCulture));
                    else throw new BridgeException("That setting can't be changed here.");

                    break;
            }

            return new { settings = SettingsDto(), note = Note };
        }

        // Lets the user pick a ClientAppSettings JSON file (the path never reaches the page). Cancelling leaves the setting off.
        private static void PickCustomClientSettings()
        {
            using (OpenFileDialog Dialog = new OpenFileDialog { Filter = "Json Files|*.json|All Files|*.*", DefaultExt = "json", FileName = "ClientAppSettings.json", Title = "Custom ClientAppSettings" })
            {
                if (Dialog.ShowDialog() != DialogResult.OK) return;

                string Error = AccountManager.SetCustomClientSettings(Dialog.FileName);

                if (Error != null) throw new BridgeException(Error);
            }
        }

        // ---- importing ----

        private object StartImport(string Text)
        {
            if (ImportCts != null) throw new BridgeException("An import is already running.");

            List<string> Lines = Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

            if (Lines.Count == 0) throw new BridgeException("Paste at least one cookie first.");
            if (Lines.Count > 500) throw new BridgeException("Import at most 500 cookies at a time.");
            if (Lines.Any(l => l.Length > 6000)) throw new BridgeException("One of the lines is far too long to be a cookie.");

            CancellationTokenSource Cts = ImportCts = new CancellationTokenSource();

            _ = RunImport(Lines, Cts);

            return new { total = Lines.Count };
        }

        private async Task RunImport(List<string> Lines, CancellationTokenSource Cts)
        {
            int Added = 0, Failed = 0;

            try
            {
                int Done = await AccountManager.ImportCookies(Lines,
                    OnStart: Index => Push("importProgress", new { done = Index, total = Lines.Count }),
                    OnDone: (Index, Added1, Error) =>
                    {
                        if (Added1 != null) Added++; else Failed++;

                        Push("importItem", new
                        {
                            line = Index + 1,
                            ok = Added1 != null,
                            name = Added1 == null || AM.HideUsernamesOn ? string.Empty : Added1.Username,
                            error = Added1 == null ? RedactingPatternLayout.Redact(Error ?? "Could not add this account.") : null,
                            kept = Added1 == null && Error != null && Error.StartsWith("Import cancelled, the saved session was kept")
                        });
                    },
                    Token: Cts.Token);

                Push("importDone", new { done = Done, total = Lines.Count, added = Added, failed = Failed, cancelled = Done < Lines.Count });
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Modern UI import failed: {RedactingPatternLayout.Redact(x.Message)}");
                Push("importDone", new { done = Added + Failed, total = Lines.Count, added = Added, failed = Failed, cancelled = true });
            }
            finally
            {
                ImportCts = null;
                Cts.Dispose();
            }
        }

        // ---- backups ----

        private async Task<object> Backup(JObject A)
        {
            string Scope = Str(A, "scope", 10, true);
            string Password = Str(A, "password", 200, true);

            if (Scope != "all" && Scope != "selected") throw new BridgeException("Invalid value.");
            if (Password.Length < 8) throw new BridgeException("The password must be at least 8 characters.");

            List<Account> Chosen = Scope == "selected" ? NonEmpty(Accounts(A)) : AccountManager.AccountsList.Where(a => a != null).ToList();

            if (Chosen.Count == 0) throw new BridgeException("There are no accounts to back up.");

            var (Saved, Error) = await AM.SaveBackup(Chosen, Password);

            if (Error != null) throw new BridgeException($"The backup could not be written: {Error}");

            return new { saved = Saved, count = Chosen.Count };
        }

        private object PickRestoreFile()
        {
            using (OpenFileDialog Dialog = new OpenFileDialog { Filter = "Account backup (*.rambak)|*.rambak|All files (*.*)|*.*", Title = "Restore Backup" })
            {
                if (Dialog.ShowDialog() != DialogResult.OK) return new { name = (string)null };

                RestorePath = Dialog.FileName;

                return new { name = Path.GetFileName(Dialog.FileName) };
            }
        }

        // A file dropped on the page arrives as a WebView2 file object whose path only the app can see; the page never learns the path.
        private object DropRestoreFile(IReadOnlyList<object> Files)
        {
            string P = Files?.OfType<CoreWebView2File>().Select(f => f.Path).FirstOrDefault();

            if (P == null || !P.EndsWith(".rambak", StringComparison.OrdinalIgnoreCase) || !File.Exists(P)) throw new BridgeException("That isn't a .rambak backup file.");

            RestorePath = P;

            return new { name = Path.GetFileName(P) };
        }

        private async Task<object> Restore(JObject A)
        {
            string Password = Str(A, "password", 200, true), Policy = Str(A, "policy", 10, true);

            if (Policy != "skip" && Policy != "replace") throw new BridgeException("Invalid value.");
            if (RestorePath == null) throw new BridgeException("Choose a backup file first.");

            var Result = await AM.RestoreFromFile(RestorePath, Password, Policy == "replace" ? AccountManager.RestorePolicy.Replace : AccountManager.RestorePolicy.Skip);

            if (Result.Error != null) throw new BridgeException(Result.Error);

            RestorePath = null;

            return new { added = Result.Added, replaced = Result.Replaced, skipped = Result.Skipped };
        }

        private static object BackupInfo()
        {
            foreach (string Line in ActivityLog.ReadNewestFirst())
            {
                Match M = ActivityLine.Match(Line);

                if (M.Success && M.Groups[2].Value == "backup-created" && DateTime.TryParseExact(M.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime When))
                {
                    Match Count = Regex.Match(M.Groups[4].Value, @"^(\d+) accounts");

                    return new { when = Ms(When), count = Count.Success ? int.Parse(Count.Groups[1].Value) : (int?)null };
                }
            }

            return new { when = (long?)null, count = (int?)null };
        }

        // ---- activity ----

        private static object[] Activity()
        {
            bool Hide = AM.HideUsernamesOn;
            List<object> Entries = new List<object>();

            foreach (string Line in ActivityLog.ReadNewestFirst().Take(600))
            {
                Match M = ActivityLine.Match(Line);

                if (!M.Success || !DateTime.TryParseExact(M.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime When)) continue;

                string Who = M.Groups[3].Value;
                string Name = Who == "-" ? string.Empty : Who.Substring(0, Who.IndexOf(' '));

                Entries.Add(new { when = Ms(When), @event = M.Groups[2].Value, user = Hide ? string.Empty : Name, detail = RedactingPatternLayout.Redact(M.Groups[4].Value) });
            }

            return Entries.ToArray();
        }
    }
}
