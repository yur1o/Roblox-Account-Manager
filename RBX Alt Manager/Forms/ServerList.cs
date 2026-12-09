#pragma warning disable CS4014

using BrightIdeasSoftware;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Forms;
using RBX_Alt_Manager.Properties;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using static RBX_Alt_Manager.Program;

namespace RBX_Alt_Manager
{
    public partial class ServerList : Form
    {
        public ServerList()
        {
            AccountManager.SetDarkBar(Handle);

            InitializeComponent();
            this.Rescale();

            if (ThemeEditor.UseDarkTopBar) Icon = Properties.Resources.server_icon_white;

            RobloxClient = new RestClient("https://roblox.com/");
            ThumbClient = new RestClient("https://thumbnails.roblox.com/");
            GamesClient = new RestClient("https://games.roblox.com/");
            DevelopClient = new RestClient("https://develop.roblox.com/");

            if (!AccountManager.Watcher.Exists("VerifyDataModel")) AccountManager.Watcher.Set("VerifyDataModel", "true");
            if (!AccountManager.Watcher.Exists("IgnoreExistingProcesses")) AccountManager.Watcher.Set("IgnoreExistingProcesses", "true");
            if (!AccountManager.Watcher.Exists("ExpectedWindowTitle")) AccountManager.Watcher.Set("ExpectedWindowTitle", "Roblox");

            RobloxScannerCB.Checked = AccountManager.Watcher.Get<bool>("Enabled");
            ExitIfBetaDetectedCB.Checked = AccountManager.Watcher.Get<bool>("ExitOnBeta");
            ExitIfNoConnectionCB.Checked = AccountManager.Watcher.Get<bool>("ExitIfNoConnection");
            SaveWindowPositionsCB.Checked = AccountManager.Watcher.Get<bool>("SaveWindowPositions");
            VerifyDataModelCB.Checked = AccountManager.Watcher.Get<bool>("VerifyDataModel");
            IgnoreExistingProcesses.Checked = AccountManager.Watcher.Get<bool>("IgnoreExistingProcesses");
            CloseRbxWindowTitleCB.Checked = AccountManager.Watcher.Get<bool>("CloseRbxWindowTitle");
            RbxMemoryCB.Checked = AccountManager.Watcher.Get<bool>("CloseRbxMemory");

            RbxWindowNameTB.Text = AccountManager.Watcher.Get<string>("ExpectedWindowTitle");

            RbxMemoryLTNum.Value = AccountManager.Watcher.Exists("MemoryLowValue") ? Utilities.Clamp(AccountManager.Watcher.Get<decimal>("MemoryLowValue"), RbxMemoryLTNum.Minimum, RbxMemoryLTNum.Maximum) : 200;
            TimeoutNum.Value = AccountManager.Watcher.Exists("NoConnectionTimeout") ? Utilities.Clamp(AccountManager.Watcher.Get<decimal>("NoConnectionTimeout"), TimeoutNum.Minimum, TimeoutNum.Maximum) : 60;

            ScanIntervalN.Value = AccountManager.Watcher.Exists("ScanInterval") ? AccountManager.Watcher.Get<int>("ScanInterval") : 6;
            ReadIntervalN.Value = AccountManager.Watcher.Exists("ReadInterval") ? AccountManager.Watcher.Get<int>("ReadInterval") : 250;
        }

        #region Themes

        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;

            ApplyTheme(Controls);
            //ApplyTheme(Tabs.TabPages);
        }

        public void ApplyTheme(Control.ControlCollection _Controls)
        {
            foreach (Control control in _Controls)
            {
                if (control is Button || control is CheckBox)
                {
                    if (control is Button)
                    {
                        Button b = control as Button;
                        b.FlatStyle = ThemeEditor.ButtonStyle;
                        b.FlatAppearance.BorderColor = ThemeEditor.ButtonsBorder;
                    }

                    if (!(control is CheckBox)) control.BackColor = ThemeEditor.ButtonsBackground;
                    control.ForeColor = ThemeEditor.ButtonsForeground;
                }
                else if (control is TextBox || control is RichTextBox)
                {
                    if (control is Classes.BorderedTextBox)
                    {
                        Classes.BorderedTextBox b = control as Classes.BorderedTextBox;
                        b.BorderColor = ThemeEditor.TextBoxesBorder;
                    }

                    if (control is Classes.BorderedRichTextBox)
                    {
                        Classes.BorderedRichTextBox b = control as Classes.BorderedRichTextBox;
                        b.BorderColor = ThemeEditor.TextBoxesBorder;
                    }

                    control.BackColor = ThemeEditor.TextBoxesBackground;
                    control.ForeColor = ThemeEditor.TextBoxesForeground;
                }
                else if (control is Label)
                {
                    control.BackColor = ThemeEditor.LabelTransparent ? Color.Transparent : ThemeEditor.LabelBackground;
                    control.ForeColor = ThemeEditor.LabelForeground;
                }
                else if (control is ListBox || control is ObjectListView)
                {
                    if (control is ObjectListView view) view.HeaderStyle = ThemeEditor.ShowHeaders ? ColumnHeaderStyle.Clickable : ColumnHeaderStyle.None;
                    control.BackColor = ThemeEditor.ButtonsBackground;
                    control.ForeColor = ThemeEditor.ButtonsForeground;
                }
                else if (control is TabPage)
                {
                    ApplyTheme(control.Controls);

                    control.BackColor = ThemeEditor.ButtonsBackground;
                    control.ForeColor = ThemeEditor.ButtonsForeground;
                }
                else if (control is FastColoredTextBoxNS.FastColoredTextBox)
                    control.ForeColor = Color.Black;
                else if (control is FlowLayoutPanel || control is Panel || control is TabControl)
                    ApplyTheme(control.Controls);
            }
        }

        #endregion

        public static RestClient RobloxClient;
        public static RestClient ThumbClient;
        public static RestClient DevelopClient;
        public static RestClient GamesClient;
        private int Page = 0;
        private List<FavoriteGame> Favorites;
        public static List<ServerData> servers = new List<ServerData>();
        public static long CurrentPlaceID = 0;
        private readonly object RLLock = new object();

        private bool IsBusy;
        private Dictionary<FavoriteGame, GameControl> FavoriteControls = new Dictionary<FavoriteGame, GameControl>(); // NOTE: dont forget to remove from dict when a favorite is removed

        public bool Busy
        {
            get => IsBusy;
            set
            {
                IsBusy = value;
                Utilities.InvokeIfRequired(RefreshServers, () => { RefreshServers.Text = value ? "Cancel" : "Refresh"; });
            }
        }

        private void ServerList_Load(object sender, EventArgs e)
        {
            try
            {
                Favorites = FavoritesStore.Load();

                FavoritesListView.SetObjects(Favorites);

                foreach (FavoriteGame game in Favorites)
                    AddFavoriteControl(game);
            }
            catch (Exception x)
            {
                Dialogs.Show("Failed to load favorite games!\n" + x);
            }

            foreach (PropertyInfo prop in typeof(PageGame).GetProperties()) // was 2lazy to add em all manually : |
            {
                if (GamesListView.AllColumns.Find(x => x.AspectName == prop.Name) == null)
                    GamesListView.AllColumns.Add(new OLVColumn
                    {
                        Text = prop.Name,
                        AspectName = prop.Name,
                        IsVisible = false
                    });
            }
        }

        private void ServerList_FormClosing(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            Hide();
        }

        private void RefreshServers_Click(object sender, EventArgs e)
        {
            if (!long.TryParse(AccountManager.Instance.PlaceID.Text, out long PlaceId))
                return;

            if (Busy)
            {
                Busy = false;

                return;
            }

            if (OtherPlaceId.Text.Length > 3 && Int64.TryParse(OtherPlaceId.Text, out long OPI))
                PlaceId = OPI;

            CurrentPlaceID = PlaceId;

            servers.Clear();
            ServerListView.Items.Clear();
            RestResponse response;

            ServersInfo publicInfo = new ServersInfo();
            ServersInfo vipInfo = new ServersInfo();

            Task.Factory.StartNew(async () =>
            {
                Busy = true;

                while (publicInfo.nextPageCursor != null && Busy)
                {
                    (ServersInfo Page, string Error) = await ServerTools.PublicServers(PlaceId, publicInfo.nextPageCursor);

                    if (Error != null) break; // the old loop retried forever; Roblox rate limits that

                    if (Page != null && Busy)
                    {
                        publicInfo = Page;

                        List<ServerData> sservers = new List<ServerData>();

                        foreach (ServerData data in publicInfo.data)
                        {
                            data.type = "Public";
                            servers.Add(data);
                            sservers.Add(data);
                        }

                        ServerListView.AddObjects(sservers);
                    }
                }

                Busy = false;

                if (AccountManager.SelectedAccount != null)
                {
                    while (vipInfo.nextPageCursor != null)
                    {
                        RestRequest request = AccountManager.SelectedAccount.MakeRequest("v1/games/" + PlaceId + "/servers/VIP?sortOrder=Asc&limit=25" + (vipInfo.nextPageCursor == "_" ? "" : "&cursor=" + vipInfo.nextPageCursor), Method.Get).AddHeader("Accept", "application/json");
                        response = AccountManager.SelectedAccount.Execute(GamesClient, request);

                        if (response.StatusCode == HttpStatusCode.OK)
                        {
                            vipInfo = JsonConvert.DeserializeObject<ServersInfo>(response.Content);

                            foreach (ServerData data in vipInfo.data)
                            {
                                data.id = data.name;
                                data.type = "VIP";
                                servers.Add(data);
                            }
                        }
                    }
                }
            });
        }

        private void ServerListView_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            if (ServerListView.SelectedObject is ServerData server)
                AccountManager.Instance.JobID.Text = server.type == "VIP" ? "VIP:" + server.accessCode : server.id;
        }

        private async void joinServerToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (AccountManager.SelectedAccount == null) return;

            if (OtherPlaceId.Text.Length > 3)
            {
                string res = AccountManager.SelectedAccount.SetServer(Convert.ToInt64(OtherPlaceId.Text), ServerListView.SelectedItem.Text, out bool Success);

                if (!Success)
                    Dialogs.Show(res);
                else
                    Console.Beep();
            }
            else
            {
                string res = await AccountManager.SelectedAccount.JoinServer(Convert.ToInt64(AccountManager.Instance.PlaceID.Text), ServerListView.SelectedItem.Text, false, false);

                if (!res.Contains("Success"))
                    Dialogs.Show(res);
            }
        }

        private async void SearchPlayer_Click(object sender, EventArgs e)
        {
            if (Busy)
            {
                Dialogs.Show("Server List is currently busy", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (!AccountManager.GetUserID(Username.Text, out long UserID, out _))
            {
                Dialogs.Show($"Failed to get UserID of {Username.Text}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            (string AvatarUrl, string AvatarError) = await ServerTools.Headshot(UserID);

            if (AvatarUrl == null)
            {
                Dialogs.Show($"Failed to get AvatarUrl of {Username.Text}\n\n{AvatarError}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (Busy || !Int64.TryParse(AccountManager.Instance.PlaceID.Text, out long PlaceId)) return;

            if (OtherPlaceId.Text.Length > 3 && Int64.TryParse(OtherPlaceId.Text, out long OPI))
                PlaceId = OPI;

            ServersInfo publicInfo = new ServersInfo();
            ServersInfo vipInfo = new ServersInfo();

            Task.Factory.StartNew(async () =>
            {
                Busy = true;

                while (!string.IsNullOrEmpty(publicInfo.nextPageCursor) && Busy)
                {
                    (ServersInfo Page, string Error) = await ServerTools.PublicServers(PlaceId, publicInfo.nextPageCursor, false);

                    if (Error != null) break;

                    if (Page != null && Busy)
                    {
                        publicInfo = Page;

                        foreach (ServerData server in publicInfo.data)
                        {
                            if (!Busy) break;

                            if (await ServerTools.ServerHasAvatar(server, AvatarUrl))
                            {
                                Busy = false;
                                ServerListView.ClearObjects();
                                ServerListView.SetObjects(new List<ServerData> { server });
                            }
                        }

                        await Task.Delay(750);
                    }
                }

                Busy = false;
            });
        }

        private void copyJobIdToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (ServerListView.SelectedItem != null)
                Clipboard.SetText(ServerListView.SelectedItem.Text);
        }

        private async void Search_Click(object sender, EventArgs e)
        {
            if (Busy || !int.TryParse(PageNum.Text, out Page)) return;

            GamesListView.ClearObjects();
            GameListPanel.Controls.Clear();

            bool NoTerm = string.IsNullOrEmpty(Term.Text);
            RestResponse Response = await ServerTools.SearchGamesRaw(Term.Text, Page);

            lock (RLLock)
            {
                List<GameControl> GControls = new List<GameControl>();

                if (Response.StatusCode == HttpStatusCode.OK)
                {
                    List<PageGame> gamesList = NoTerm ? new List<PageGame>() : JsonConvert.DeserializeObject<List<PageGame>>(Response.Content);

                    if (NoTerm)
                    {
                        dynamic Result = JObject.Parse(Response.Content);

                        foreach (dynamic game in Result?.games)
                            gamesList.Add(new PageGame((long)game.placeId, (string)game.name));
                    }

                    foreach (PageGame game in gamesList)
                    {
                        game.LikeRatio = ServerTools.LikeRatio(game.TotalUpVotes, game.TotalDownVotes);

                        GamesListView.AddObject(game);

                        GameControl RControl = new GameControl(game);

                        RControl.Selected += (s, args) => AccountManager.Instance.PlaceID.Text = $"{args.Game.Details?.placeId}";

                        GControls.Add(RControl);
                    }
                }

                if (GControls != null && GControls.Count > 0)
                    GameListPanel.InvokeIfRequired(() => GameListPanel.Controls.AddRange(GControls.ToArray()));

                Busy = false;
            }
        }

        private void Term_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (e.KeyChar == (char)Keys.Return)
                Search.PerformClick();
        }

        private void GamesListView_MouseClick(object sender, MouseEventArgs e)
        {
            if (GamesListView.SelectedObject is PageGame game)
                AccountManager.Instance.PlaceID.Text = game.PlaceID.ToString();
        }

        private void FavoritesListView_MouseClick(object sender, MouseEventArgs e)
        {
            if (FavoritesListView.SelectedObject is FavoriteGame game)
            {
                AccountManager.Instance.PlaceID.Text = game.Details.placeId.ToString();
                AccountManager.Instance.JobID.Text = !string.IsNullOrEmpty(game.PrivateServer) ? game.PrivateServer.ToString() : "";
            }
        }

        private void SaveFavorites() => FavoritesStore.Save();

        public void AddFavoriteToList(FavoriteGame game)
        {
            this.InvokeIfRequired(() =>
            {
                if (!FavoritesStore.Add(game)) return;

                FavoritesListView.AddObject(game);

                AddFavoriteControl(game);
            });
        }

        private void AddFavoriteControl(FavoriteGame game)
        {
            GameControl RControl = new GameControl(game) { Favorite = game };

            if (game.Details != null) game.Details.name = game.Name;

            RControl.Selected += (s, args) =>
            {
                AccountManager.Instance.PlaceID.Text = $"{args.Game.Details.placeId}";
                AccountManager.Instance.JobID.Text = AccountManager.Instance.JobID.Text = !string.IsNullOrEmpty(RControl.Favorite?.PrivateServer) ? RControl.Favorite?.PrivateServer : string.Empty;
            };

            RControl.SetContext(FavoritesStrip);

            FavoriteGamesPanel.Controls.Add(RControl);
            FavoriteControls.Add(game, RControl);
        }

        private async void joinGameToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (GamesListView.SelectedObject is PageGame game)
            {
                if (AccountManager.SelectedAccount == null) return;

                string res = await AccountManager.SelectedAccount.JoinServer(game.PlaceID);

                if (!res.Contains("Success"))
                    Dialogs.Show(res);
            }
        }

        private void addToFavoritesToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (GamesListView.SelectedObject is PageGame game)
                AddFavoriteToList(new FavoriteGame(game.Name, game.PlaceID, SaveFavorites));
        }

        private async void toolStripMenuItem1_Click(object sender, EventArgs e)
        {
            if (((ToolStripMenuItem)sender).GetSource()?.Parent is GameControl gc && (gc?.Favorite ?? FavoritesListView?.SelectedObject) is FavoriteGame game)
            {
                if (AccountManager.SelectedAccount == null) return;

                string res;

                if (string.IsNullOrEmpty(game.PrivateServer))
                    res = await AccountManager.SelectedAccount.JoinServer(game.Details.placeId);
                else
                    res = await AccountManager.SelectedAccount.JoinServer(game.Details.placeId, game.PrivateServer);

                if (res != "Success")
                    Dialogs.Show(res);
            }
        }

        private void toolStripMenuItem2_Click(object sender, EventArgs e)
        {
            if (((ToolStripMenuItem)sender).GetSource()?.Parent is GameControl gc && (gc?.Favorite ?? FavoritesListView?.SelectedObject) is FavoriteGame game)
            {
                string Result = AccountManager.ShowDialog("Rename", "Name");

                if (!string.IsNullOrEmpty(Result))
                {
                    game.Name = Result;

                    SaveFavorites();

                    if (FavoriteControls.TryGetValue(game, out GameControl GC)) GC.Rename(Result);
                }
            }
        }

        private void removeToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (((ToolStripMenuItem)sender).GetSource()?.Parent is GameControl gc && (gc?.Favorite ?? FavoritesListView?.SelectedObject) is FavoriteGame game)
            {
                DialogResult res = Dialogs.Show("Are you sure?", "Remove Favorite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

                if (res == DialogResult.Yes)
                {
                    FavoritesListView.RemoveObject(game);
                    Favorites.Remove(game);
                    SaveFavorites();

                    if (FavoriteControls.TryGetValue(game, out GameControl GC))
                    {
                        FavoriteGamesPanel.Controls.Remove(GC);
                        FavoriteControls.Remove(game);
                    }
                }
            }
        }

        private async void Favorite_Click(object sender, EventArgs e)
        {
            (FavoriteGame Game, string Error) = await ServerTools.NewFavorite(AccountManager.CurrentPlaceId, AccountManager.CurrentJobId, SaveFavorites);

            if (Game != null)
                AddFavoriteToList(Game);
            else
                Dialogs.Show(Error, "Can't add to favorites!", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void copyPlaceIDToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (((ToolStripMenuItem)sender).GetSource()?.Parent is GameControl gc && (gc?.Favorite ?? FavoritesListView?.SelectedObject) is FavoriteGame game)
                Clipboard.SetText(game.Details.placeId.ToString());
        }

        private void loadRegionToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Account acc = AccountManager.SelectedAccount ?? AccountManager.LastValidAccount;

            if (acc == null) return;
            if (!acc.GetCSRFToken(out string Token)) return;

            int Index = ServerListView.SelectedIndex;
            List<ServerData> Servers = new List<ServerData>();

            for (int i = Index; i < Index + 16; i++) // only attempt to load 16. during testing, i was being ratelimited (?)
            {
                ServerData server = (ServerData)ServerListView.GetItem(i)?.RowObject;

                if (server == null) break;

                Servers.Add(server);

                if (server.regionLoaded) continue;

                server.region = "Loading";
            }

            ServerListView.RefreshObjects(Servers);

            long MainPlace = long.TryParse(AccountManager.Instance.PlaceID.Text, out long P) ? P : 0;

            Task.Run(async () =>
            {
                using (RegionLoader Loader = new RegionLoader(acc, CurrentPlaceID, MainPlace))
                {
                    await Loader.Prepare();

                    foreach (ServerData server in Servers)
                        await Loader.Load(server, default, s => ServerListView.InvokeIfRequired(() => ServerListView.RefreshObject(s)));
                }
            });
        }

        private void copyPlaceIdToolStripMenuItem1_Click(object sender, EventArgs e)
        {
            List<long> Ids = new List<long>();

            foreach (PageGame game in GamesListView.SelectedObjects)
                Ids.Add(game.PlaceID);

            if (Ids.Count > 0)
                Clipboard.SetText(string.Join("\n", Ids));
        }

        private void GetUniverseID_Click(object sender, EventArgs e)
        {
            Account acc = AccountManager.LastValidAccount ?? AccountManager.SelectedAccount;

            if (acc == null) return;

            if (long.TryParse(PlaceIDUniTB.Text, out long Place))
                UniverseIDTB.Text = ServerTools.UniverseIdOf(acc, Place) ?? UniverseIDTB.Text;
        }

        private async void ViewUniverse_Click(object sender, EventArgs e)
        {
            UniverseGamesPanel.SuspendLayout();
            UniverseGamesPanel.Controls.Clear();

            (List<(long Id, string Name)> Places, string Error) = await ServerTools.UniversePlaces(UniverseIDTB.Text);

            foreach ((long Id, string Name) in Places ?? new List<(long, string)>())
            {
                GameControl RControl = new GameControl(new Game(Id, Name));

                RControl.Selected += (s, args) => AccountManager.Instance.PlaceID.Text = $"{args.Game.Details.placeId}";

                UniverseGamesPanel.Controls.Add(RControl);
            }

            UniverseGamesPanel.ResumeLayout();
        }

        private void ListViewCB_CheckedChanged(object sender, EventArgs e)
        {
            GameListPanel.Visible = !ListViewCB.Checked;
            GamesListView.Visible = ListViewCB.Checked;
        }

        private void FavoriteListViewCB_CheckedChanged(object sender, EventArgs e)
        {
            FavoriteGamesPanel.Visible = !FavoriteListViewCB.Checked;
            FavoritesListView.Visible = FavoriteListViewCB.Checked;
        }

        private void RobloxScannerCB_CheckedChanged(object sender, EventArgs e)
        {
            if (!RobloxScannerCB.Checked)
            {
                WatcherTimer.Enabled = false;
                RobloxWatcher.ReadTimer.Enabled = false;

                AccountManager.Watcher.Set("Enabled", "false");
                AccountManager.IniSettings.Save("RAMSettings.ini");

                return;
            }

            if (!File.Exists(RobloxWatcher.HandlePath))
                File.WriteAllBytes(RobloxWatcher.HandlePath, Resources.handle);

            if (!RobloxWatcher.IsHandleEulaAccepted() && Utilities.YesNoPrompt("Roblox Watcher", "This feature uses SysInternals Handle which requires you to accept a EULA.", "Do you want to continue?"))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = RobloxWatcher.HandlePath,
                    Arguments = "-p 99999",
                    UseShellExecute = false,
                }).WaitForExit();
            }

            if (RobloxWatcher.IsHandleEulaAccepted())
            {
                WatcherTimer.Enabled = RobloxScannerCB.Checked;

                RobloxWatcher.ReadTimer.Enabled = true;
            }
            else
                RobloxScannerCB.Checked = false;

            AccountManager.Watcher.Set("Enabled", RobloxScannerCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void ScanIntervalN_ValueChanged(object sender, EventArgs e)
        {
            WatcherTimer.Interval = (int)(ScanIntervalN.Value * 1000);

            AccountManager.Watcher.Set("ScanInterval", ScanIntervalN.Value.ToString());
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void ReadIntervalN_ValueChanged(object sender, EventArgs e)
        {
            RobloxWatcher.ReadTimer.Interval = (double)Math.Max(ReadIntervalN.Value, 50);

            AccountManager.Watcher.Set("ReadInterval", ReadIntervalN.Value.ToString());
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void WatcherTimer_Tick(object sender, EventArgs e) => RobloxWatcher.CheckProcesses();

        private void ExitIfBetaDetectedCB_CheckedChanged(object sender, EventArgs e)
        {
            AccountManager.Watcher.Set("ExitOnBeta", ExitIfBetaDetectedCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void ExitIfNoConnectionCB_CheckedChanged(object sender, EventArgs e)
        {
            AccountManager.Watcher.Set("ExitIfNoConnection", ExitIfNoConnectionCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void TimeoutNum_ValueChanged(object sender, EventArgs e)
        {
            AccountManager.Watcher.Set("NoConnectionTimeout", TimeoutNum.Value.ToString());
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private async void ViewOutfits_Click(object sender, EventArgs e)
        {
            if (!AccountManager.GetUserID(OutfitUsernameTB.Text, out long UserId, out _)) return;

            OutfitsPanel.SuspendLayout();
            OutfitsPanel.Controls.Clear();

            (List<(long Id, string Name)> Outfits, string Error) = await ServerTools.Outfits(UserId);

            foreach ((long Id, string Name) in Outfits ?? new List<(long, string)>())
                OutfitsPanel.Controls.Add(new AvatarControl(Name, Id));

            OutfitsPanel.ResumeLayout();
        }

        private void WearCustomButton_Click(object sender, EventArgs e)
        {
            if (AccountManager.SelectedAccount == null) return;

            string AvatarJSON = AccountManager.ShowDialog("Avatar JSON", "Wear Avatar");

            if (AvatarJSON.TryParseJson(out object _))
                AccountManager.SelectedAccount.SetAvatar(AvatarJSON);
        }

        private void SaveWindowPositionsCB_CheckedChanged(object sender, EventArgs e)
        {
            RobloxWatcher.RememberWindowPositions = SaveWindowPositionsCB.Checked;

            AccountManager.Watcher.Set("SaveWindowPositions", SaveWindowPositionsCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void VerifyDataModelCB_CheckedChanged(object sender, EventArgs e)
        {
            RobloxWatcher.VerifyDataModel = VerifyDataModelCB.Checked;

            AccountManager.Watcher.Set("VerifyDataModel", VerifyDataModelCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void IgnoreExistingProcesses_CheckedChanged(object sender, EventArgs e)
        {
            RobloxWatcher.IgnoreExistingProcesses = IgnoreExistingProcesses.Checked;

            AccountManager.Watcher.Set("IgnoreExistingProcesses", IgnoreExistingProcesses.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void RbxMemoryCB_CheckedChanged(object sender, EventArgs e)
        {
            RobloxWatcher.CloseIfMemoryLow = RbxMemoryCB.Checked;

            AccountManager.Watcher.Set("CloseRbxMemory", RbxMemoryCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void RbxMemoryLTNum_ValueChanged(object sender, EventArgs e)
        {
            RobloxWatcher.MemoryLowValue = (int)RbxMemoryLTNum.Value;

            AccountManager.Watcher.Set("MemoryLowValue", RbxMemoryLTNum.Value.ToString());
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void CloseRbxWindowTitleCB_CheckedChanged(object sender, EventArgs e)
        {
            RobloxWatcher.CloseIfWindowTitle = CloseRbxWindowTitleCB.Checked;

            AccountManager.Watcher.Set("CloseRbxWindowTitle", CloseRbxWindowTitleCB.Checked ? "true" : "false");
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void RbxWindowNameTB_TextChanged(object sender, EventArgs e)
        {
            RobloxWatcher.ExpectedWindowTitle = RbxWindowNameTB.Text;

            AccountManager.Watcher.Set("ExpectedWindowTitle", RbxWindowNameTB.Text);
            AccountManager.IniSettings.Save("RAMSettings.ini");
        }

        private void Tabs_SelectedIndexChanged(object sender, EventArgs e)
        {
            OpenLogsButton.Visible = Tabs.SelectedIndex == 5;

            if (Tabs.SelectedIndex == 5)
                OpenLogsButton.BringToFront();
        }

        private void OpenLogsButton_Click(object sender, EventArgs e) => OpenRobloxLogs();

        public static void OpenRobloxLogs() => Process.Start("explorer.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs"));

        #region Watcher tab, for the modern UI

        // The modern page drives the Watcher through these two methods, which read and set the very controls the classic tab uses,
        // so every handler (settings file, timers, RobloxWatcher fields) runs exactly as for a click.
        public object WatcherState() => new
        {
            enabled = RobloxScannerCB.Checked,
            exitOnBeta = ExitIfBetaDetectedCB.Checked,
            exitIfNoConnection = ExitIfNoConnectionCB.Checked,
            timeout = (int)TimeoutNum.Value,
            saveWindowPositions = SaveWindowPositionsCB.Checked,
            verifyDataModel = VerifyDataModelCB.Checked,
            ignoreExisting = IgnoreExistingProcesses.Checked,
            closeWindowTitle = CloseRbxWindowTitleCB.Checked,
            windowTitle = RbxWindowNameTB.Text,
            closeMemory = RbxMemoryCB.Checked,
            memoryLow = (int)RbxMemoryLTNum.Value,
            scanInterval = (int)ScanIntervalN.Value,
            readInterval = (int)ReadIntervalN.Value
        };

        // Value is a bool, an int or a string, already checked by the caller; numbers are clamped to the same limits the classic boxes have.
        public bool SetWatcherOption(string Key, object Value)
        {
            decimal Num(NumericUpDown N) => Utilities.Clamp(Convert.ToDecimal(Value), N.Minimum, N.Maximum);

            switch (Key)
            {
                case "enabled": RobloxScannerCB.Checked = (bool)Value; break;
                case "exitOnBeta": ExitIfBetaDetectedCB.Checked = (bool)Value; break;
                case "exitIfNoConnection": ExitIfNoConnectionCB.Checked = (bool)Value; break;
                case "timeout": TimeoutNum.Value = Num(TimeoutNum); break;
                case "saveWindowPositions": SaveWindowPositionsCB.Checked = (bool)Value; break;
                case "verifyDataModel": VerifyDataModelCB.Checked = (bool)Value; break;
                case "ignoreExisting": IgnoreExistingProcesses.Checked = (bool)Value; break;
                case "closeWindowTitle": CloseRbxWindowTitleCB.Checked = (bool)Value; break;
                case "windowTitle": RbxWindowNameTB.Text = (string)Value; break;
                case "closeMemory": RbxMemoryCB.Checked = (bool)Value; break;
                case "memoryLow": RbxMemoryLTNum.Value = Num(RbxMemoryLTNum); break;
                case "scanInterval": ScanIntervalN.Value = Num(ScanIntervalN); break;
                case "readInterval": ReadIntervalN.Value = Num(ReadIntervalN); break;
                default: return false;
            }

            return true;
        }

        #endregion
    }
}