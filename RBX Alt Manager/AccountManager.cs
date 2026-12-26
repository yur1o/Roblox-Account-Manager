using BrightIdeasSoftware;
using ICSharpCode.SharpZipLib.Zip;
using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Classes;
using RBX_Alt_Manager.Forms;
using RBX_Alt_Manager.Properties;
using RestSharp;
using Sodium;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using WebSocketSharp;

#pragma warning disable CS0618 // parameter warnings

namespace RBX_Alt_Manager
{
    public partial class AccountManager : Form
    {
        public static AccountManager Instance;
        public static List<Account> AccountsList;
        public static List<Account> SelectedAccounts;
        public static List<Game> RecentGames;
        public static Account SelectedAccount;
        public static Account LastValidAccount; // this is used for the Batch class since getting place details requires authorization, auto updates whenever an account is used
        public static RestClient MainClient;
        public static RestClient AvatarClient;
        public static RestClient FriendsClient;
        public static RestClient UsersClient;
        public static RestClient AuthClient;
        public static RestClient EconClient;
        public static RestClient AccountClient;
        public static RestClient GameJoinClient;
        public static RestClient Web13Client;
        public static string CurrentPlaceId { get => Instance.PlaceID.Text; }
        public static string CurrentJobId { get => Instance.JobID.Text; }
        private ArgumentsForm afform;
        private ServerList ServerListForm;
        private AccountUtils UtilsForm;
        private ImportForm ImportAccountsForm;
        private AccountFields FieldsForm;
        private ThemeEditor ThemeForm;
        private AccountControl ControlForm;
        private SettingsForm SettingsForm;
        private RecentGamesForm RGForm;
        private readonly static DateTime startTime = DateTime.Now;
        public static bool IsTeleport = false;
        public static bool UseOldJoin = false;
        public static bool ShuffleJobID = false;
        public static string CurrentVersion;
        public OLVListItem SelectedAccountItem { get; private set; }
        private WebServer AltManagerWS;
        private string WSPassword { get; set; }
        public System.Timers.Timer AutoCookieRefresh { get; private set; }

        public static IniFile IniSettings;
        public static IniSection General;
        public static IniSection Developer;
        public static IniSection WebServer;
        public static IniSection AccountControl;
        public static IniSection Watcher;
        public static IniSection Prompts;

        private readonly static object saveLock = new object();
        private readonly static object rgSaveLock = new object();
        public event EventHandler<GameArgs> RecentGameAdded;

        private bool IsResettingPassword;
        private readonly System.Windows.Forms.Timer StatusTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        private int CookieRefreshRunning;
        private int PresenceRunning;
        private int SessionCheckRunning;
        private const int SessionCheckIntervalMs = 6 * 60 * 60 * 1000;
        private readonly System.Windows.Forms.Timer SessionCheckTimer = new System.Windows.Forms.Timer { Interval = SessionCheckIntervalMs };
        private static readonly HashSet<long> ExpiryNotified = new HashSet<long>(); // one expiry notice per account per run
        private static volatile bool SuppressSave; // set while a backup is parsed: the Account setters would otherwise save the whole list once per field
        private bool FavoritesOnlyOn;
        private DateTime PresenceNextAllowed;
        private TimeSpan PresenceBackoff;
        private bool LaunchNext;
        private CancellationTokenSource LauncherToken;

        private static readonly byte[] Entropy = new byte[] { 0x52, 0x4f, 0x42, 0x4c, 0x4f, 0x58, 0x20, 0x41, 0x43, 0x43, 0x4f, 0x55, 0x4e, 0x54, 0x20, 0x4d, 0x41, 0x4e, 0x41, 0x47, 0x45, 0x52, 0x20, 0x7c, 0x20, 0x3a, 0x29, 0x20, 0x7c, 0x20, 0x42, 0x52, 0x4f, 0x55, 0x47, 0x48, 0x54, 0x20, 0x54, 0x4f, 0x20, 0x59, 0x4f, 0x55, 0x20, 0x42, 0x55, 0x59, 0x20, 0x69, 0x63, 0x33, 0x77, 0x30, 0x6c, 0x66 };

        [DllImport("DwmApi")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, int[] attrValue, int attrSize);

        public static void SetDarkBar(IntPtr Handle)
        {
            if (ThemeEditor.UseDarkTopBar && DwmSetWindowAttribute(Handle, 19, new[] { 1 }, 4) != 0)
                DwmSetWindowAttribute(Handle, 20, new[] { 1 }, 4);
        }

        public AccountManager()
        {
            Instance = this;

            ThemeEditor.LoadTheme();

            SetDarkBar(Handle);

            IniSettings = File.Exists(Path.Combine(Environment.CurrentDirectory, "RAMSettings.ini")) ? new IniFile("RAMSettings.ini") : new IniFile();

            General = IniSettings.Section("General");
            Developer = IniSettings.Section("Developer");
            WebServer = IniSettings.Section("WebServer");
            AccountControl = IniSettings.Section("AccountControl");
            Watcher = IniSettings.Section("Watcher");
            Prompts = IniSettings.Section("Prompts");

            if (!General.Exists("CheckForUpdates")) General.Set("CheckForUpdates", "true");
            if (!General.Exists("AccountJoinDelay")) General.Set("AccountJoinDelay", "8");
            if (!General.Exists("AsyncJoin")) General.Set("AsyncJoin", "false");
            if (!General.Exists("DisableAgingAlert")) General.Set("DisableAgingAlert", "false");
            if (!General.Exists("ServerRegionFormat")) General.Set("ServerRegionFormat", "<city>, <countryCode>", "Visit http://ip-api.com/json/1.1.1.1 to see available format options");
            if (!General.Exists("MaxRecentGames")) General.Set("MaxRecentGames", "8");
            if (!General.Exists("ShuffleChoosesLowestServer")) General.Set("ShuffleChoosesLowestServer", "false");
            if (!General.Exists("ShufflePageCount")) General.Set("ShufflePageCount", "5");
            if (!General.Exists("IPApiLink")) General.Set("IPApiLink", "http://ip-api.com/json/<ip>");
            if (!General.Exists("WindowScale"))
            {
                General.Set("WindowScale", Screen.PrimaryScreen.Bounds.Height <= Screen.PrimaryScreen.Bounds.Width /*scuffed*/ ? Math.Max(Math.Min(Screen.PrimaryScreen.Bounds.Height / 1080f, 2f), 1f).ToString(".0#", CultureInfo.InvariantCulture) : "1.0");

                if (Program.Scale > 1)
                    if (!Utilities.YesNoPrompt("Roblox Account Manager", "RAM has detected you have a monitor larger than average", $"Would you like to keep the WindowScale setting of {Program.Scale:F2}?", false))
                        General.Set("WindowScale", "1.0");
                    else
                        Dialogs.Show("In case the font scaling is incorrect, open RAMSettings.ini and change \"ScaleFonts=true\" to \"ScaleFonts=false\" without the quotes.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            if (!General.Exists("ScaleFonts")) General.Set("ScaleFonts", "true");
            if (!General.Exists("AutoCookieRefresh")) General.Set("AutoCookieRefresh", "false");
            if (!General.Exists("AutoCloseLastProcess")) General.Set("AutoCloseLastProcess", "true");
            if (!General.Exists("ShowPresence")) General.Set("ShowPresence", "true");
            if (!General.Exists("PresenceUpdateRate")) General.Set("PresenceUpdateRate", "5");
            if (!General.Exists("UnlockFPS")) General.Set("UnlockFPS", "false");
            if (!General.Exists("MaxFPSValue")) General.Set("MaxFPSValue", "120");
            if (!General.Exists("ActivityLog")) General.Set("ActivityLog", "true");
            if (!General.Exists("PeriodicSessionCheck")) General.Set("PeriodicSessionCheck", "false");
            if (!General.Exists("ModernUI")) General.Set("ModernUI", "true", "true = the HTML window (needs the Microsoft WebView2 Runtime), false = the classic window; applied after a restart");
            if (!General.Exists("ModernTheme")) General.Set("ModernTheme", "dark");
            if (!General.Exists("ModernAccent")) General.Set("ModernAccent", "lime");

            if (!Developer.Exists("DevMode")) Developer.Set("DevMode", "false");
            if (!Developer.Exists("EnableWebServer")) Developer.Set("EnableWebServer", "false");

            if (!WebServer.Exists("WebServerPort")) WebServer.Set("WebServerPort", "7963");
            if (!WebServer.Exists("AllowGetCookie")) WebServer.Set("AllowGetCookie", "false");
            if (!WebServer.Exists("AllowGetAccounts")) WebServer.Set("AllowGetAccounts", "false");
            if (!WebServer.Exists("AllowLaunchAccount")) WebServer.Set("AllowLaunchAccount", "false");
            if (!WebServer.Exists("AllowAccountEditing")) WebServer.Set("AllowAccountEditing", "false");
            if (!WebServer.Exists("Password")) WebServer.Set("Password", ""); else WSPassword = WebServer.Get("Password");
            if (!WebServer.Exists("EveryRequestRequiresPassword")) WebServer.Set("EveryRequestRequiresPassword", "false");
            if (!WebServer.Exists("AllowExternalConnections")) WebServer.Set("AllowExternalConnections", "false");

            if (!AccountControl.Exists("Enabled")) AccountControl.Set("Enabled", "false");
            if (!AccountControl.Exists("AllowExternalConnections")) AccountControl.Set("AllowExternalConnections", "false");
            if (!AccountControl.Exists("RelaunchDelay")) AccountControl.Set("RelaunchDelay", "60");
            if (!AccountControl.Exists("LauncherDelayNumber")) AccountControl.Set("LauncherDelayNumber", "9");
            if (!AccountControl.Exists("NexusPort")) AccountControl.Set("NexusPort", "5242");

            InitializeComponent();
            MakeRoomForSearch();
            this.Rescale();

            AccountsList = new List<Account>();
            SelectedAccounts = new List<Account>();

            AccountsView.SetObjects(AccountsList);

            if (ThemeEditor.UseDarkTopBar) Icon = Properties.Resources.team_KX4_icon_white; // this has to go after or icon wont actually change

            AccountsView.UnfocusedHighlightBackgroundColor = Color.FromArgb(0, 150, 215);
            AccountsView.UnfocusedHighlightForegroundColor = Color.FromArgb(240, 240, 240);

            SimpleDropSink sink = AccountsView.DropSink as SimpleDropSink;
            sink.CanDropBetween = true;
            sink.CanDropOnItem = true;
            sink.CanDropOnBackground = false;
            sink.CanDropOnSubItem = false;
            sink.CanDrop += Sink_CanDrop;
            sink.Dropped += Sink_Dropped;
            sink.FeedbackColor = Color.FromArgb(33, 33, 33);

            AccountsView.AlwaysGroupByColumn = Group;

            Group.GroupKeyGetter = delegate (object account)
            {
                return ((Account)account).Group;
            };

            Group.GroupKeyToTitleConverter = delegate (object Key)
            {
                string GroupName = Key as string;
                Match match = Regex.Match(GroupName, @"\d{1,3}\s?");

                if (match.Success)
                    return GroupName.Substring(match.Length);
                else
                    return GroupName;
            };

            SetupListFeatures();

            PrepareModern();
        }

        private void CheckVCRuntime()
        {
            var VCKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\X86");

            if (Prompts.Exists("VCPrompted") || !(VCKey == null || (VCKey is RegistryKey && VCKey.GetValue("Bld") is int VCVersion && VCVersion < 32532))) return;

            bool Install = Utilities.YesNoPrompt("Roblox Account Manager", "The Visual C++ 2015-2022 runtime is missing or outdated", "Download and install it from Microsoft now?\nIt is only needed if the browser login or other features fail to start.", false);

            Prompts.Set("VCPrompted", "1");
            IniSettings.Save("RAMSettings.ini");

            if (Install)
                Task.Run(async () =>
                {
                    try
                    {
                        using HttpClient Client = new HttpClient();
                        byte[] bs = await Client.GetByteArrayAsync("https://aka.ms/vs/17/release/vc_redist.x86.exe");
                        string FN = Path.Combine(Path.GetTempPath(), "vcredist.tmp");

                        File.WriteAllBytes(FN, bs);

                        Process.Start(new ProcessStartInfo(FN) { UseShellExecute = false, Arguments = "/q /norestart" }).WaitForExit();
                    }
                    catch (Exception x) { Program.Logger.Error($"Failed to install the VC++ runtime: {x.Message}"); }
                });
        }

        // Cookie auto-refresh signs the account out everywhere else, so installs that had it on by default must confirm once.
        private void ConfirmAutoCookieRefresh()
        {
            if (!General.Get<bool>("AutoCookieRefresh") || General.Exists("AutoCookieRefreshConfirmed")) return;

            bool Keep = Utilities.YesNoPrompt("Roblox Account Manager", "Keep automatic cookie refresh enabled?", "To renew its cookie, this signs the account out of all other devices when it has not been used for 20+ days.", false);

            General.Set("AutoCookieRefresh", Keep ? "true" : "false");
            General.Set("AutoCookieRefreshConfirmed", "true");
            IniSettings.Save("RAMSettings.ini");

            if (AutoCookieRefresh != null) AutoCookieRefresh.Enabled = Keep;
        }

        public void ClearSavedPasswords()
        {
            int Count = AccountsList.Count(acc => !string.IsNullOrEmpty(acc.Password));

            if (Count == 0)
            {
                Dialogs.Show("No accounts have a saved password.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!Utilities.YesNoPrompt("Roblox Account Manager", "Clear saved passwords?", $"{Count} of {Utilities.Count(AccountsList.Count, "account")} {(Count == 1 ? "has" : "have")} a saved password. Saved passwords are deleted from the account file and cannot be recovered from here.", false)) return;

            foreach (Account acc in AccountsList)
                acc.ClearPassword();

            SaveAccounts(true);
        }

        private void Sink_CanDrop(object sender, OlvDropEventArgs e)
        {
            if (e.DataObject.GetType() != typeof(OLVDataObject) && e.DragEventArgs.Data.GetDataPresent(DataFormats.Text))
                e.Effect = DragDropEffects.Copy;
        }

        private async void Sink_Dropped(object sender, OlvDropEventArgs e)
        {
            if (e.Effect == DragDropEffects.Copy)
            {
                string Text = (string)e.DragEventArgs.Data.GetData(DataFormats.Text);
                Regex RSecRegex = new Regex(@"(_\|WARNING:-DO-NOT-SHARE-THIS\.--Sharing-this-will-allow-someone-to-log-in-as-you-and-to-steal-your-ROBUX-and-items\.\|\w+)");
                MatchCollection RSecMatches = RSecRegex.Matches(Text);

                bool First = true;

                foreach (Match match in RSecMatches)
                {
                    if (!First) await Task.Delay(400); // don't hammer Roblox when many cookies are dropped at once

                    First = false;

                    var (Added, Error) = await AddAccountAsync(match.Value, ExistingAccountPolicy.Ask);

                    if (Added == null && Error != null)
                        Dialogs.Show(Error, "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private readonly static string SaveFilePath = Path.Combine(Environment.CurrentDirectory, "AccountData.json");
        private readonly static string RecentGamesFilePath = Path.Combine(Environment.CurrentDirectory, "RecentGames.json"); // i shouldve combined everything that isnt accountdata into one file but oh well im too lazy : |

        private void RefreshView(object obj = null)
        {
            AccountsView.InvokeIfRequired(() =>
            {
                AccountsView.BuildList();
                if (AccountsView.ShowGroups) AccountsView.BuildGroups();

                if (obj != null)
                {
                    AccountsView.RefreshObject(obj);
                    AccountsView.EnsureModelVisible(obj);
                }

                NotifyAccountsChanged();
            });
        }

        private static ReadOnlyMemory<byte> PasswordHash; // Store the hash after the data is successfully decrypted so we can encrypt again.

        private void ShowClassicUnlock()
        {
            EncryptionSelectionPanel.Visible = false;
            PasswordSelectionPanel.Visible = false;
            PasswordLayoutPanel.Visible = true;
            PasswordPanel.Visible = true;
            PasswordPanel.BringToFront();
            PasswordTextBox.Focus();
        }

        // The hash the unlock paths (classic panel and modern screen) decrypt with; throws when the password is too short to be one.
        private byte[] PasswordToHash(string Password)
        {
            byte[] Hash = CryptoHash.Hash(Password);

            if (Password.Length < 4)
                Error("Invalid password, your password must contain 4 or more characters");

            return Hash;
        }

        private void LoadAccounts(byte[] Hash = null)
        {
            bool EnteredPassword = false;
            List<Account> Initial = AccountsList;
            byte[] Data = File.Exists(SaveFilePath) ? File.ReadAllBytes(SaveFilePath) : Array.Empty<byte>();

            if (Data.Length > 0)
            {
                if (Cryptography.IsLocked(Data))
                {
                    if (Hash == null)
                    {
                        if (ModernWanted) Gate = GateKind.Unlock; // the modern window shows its own unlock screen (see AccountManager.Modern.cs)
                        else ShowClassicUnlock();

                        return;
                    }

                    Data = Cryptography.Decrypt(Data, Hash);
                    AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(Data));
                    PasswordHash = new ReadOnlyMemory<byte>(ProtectedData.Protect(Hash, Array.Empty<byte>(), DataProtectionScope.CurrentUser));

                    PasswordPanel.Visible = false;
                    EnteredPassword = true;
                }
                else
                    try { AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(ProtectedData.Unprotect(Data, Entropy, DataProtectionScope.CurrentUser))); }
                    catch (CryptographicException e)
                    {
                        try { AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(Data)); }
                        catch
                        {
                            File.WriteAllBytes(SaveFilePath + ".bak", Data);

                            Dialogs.Show($"Failed to load accounts!\nA backup file was created in case the data can be recovered.\n\n{e.Message}");
                        }
                    }
            }

            bool Parsed = AccountsList != null && !ReferenceEquals(AccountsList, Initial); // a successfully read (even empty) file is not a failed load

            AccountsList ??= new List<Account>();

            if (!EnteredPassword && !Parsed && AccountsList.Count == 0 && File.Exists($"{SaveFilePath}.backup") && File.ReadAllBytes($"{SaveFilePath}.backup") is byte[] BackupData && BackupData.Length > 0)
            {
                if (Cryptography.IsLocked(BackupData) && Dialogs.Show("The existing backup file is password-locked, would you like to attempt to load it?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    if (File.Exists(SaveFilePath))
                    {
                        if (File.Exists($"{SaveFilePath}.old")) File.Delete($"{SaveFilePath}.old");

                        File.Move(SaveFilePath, $"{SaveFilePath}.old");
                    }

                    File.Move($"{SaveFilePath}.backup", SaveFilePath);

                    LoadAccounts();

                    return;
                }

                if (Dialogs.Show("No accounts were loaded but there is a backup file, would you like to load the backup file?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation) == DialogResult.Yes)
                {
                    try
                    {
                        string Decoded = Encoding.UTF8.GetString(ProtectedData.Unprotect(BackupData, Entropy, DataProtectionScope.CurrentUser));

                        AccountsList = JsonConvert.DeserializeObject<List<Account>>(Decoded);
                    }
                    catch
                    {
                        try { AccountsList = JsonConvert.DeserializeObject<List<Account>>(Encoding.UTF8.GetString(BackupData)); }
                        catch { Dialogs.Show("Failed to load backup file!", "Roblox Account Manager", MessageBoxButtons.OKCancel, MessageBoxIcon.Error); }
                    }
                }
            }

            AccountsView.SetObjects(AccountsList);
            RefreshView();

            if (IsHandleCreated) BeginInvoke((Action)ShowExpiredSummary); // after the window is up

            if (AccountsList.Count > 0)
            {
                LastValidAccount = AccountsList[0];

                foreach (Account account in AccountsList)
                    if (account.LastUse > LastValidAccount.LastUse)
                        LastValidAccount = account;
            }
        }

        public static void SaveAccounts(bool BypassRateLimit = false, bool BypassCountCheck = false)
        {
            if (SuppressSave || (!BypassRateLimit && (DateTime.Now - startTime).TotalSeconds < 2) || (!BypassCountCheck && AccountsList.Count == 0)) return;

            lock (saveLock)
            {
                // Callers may be off the UI thread while it edits the list; serialize a copy (ToArray can throw if an Add resizes mid-copy, a Remove can leave a null slot).
                Account[] Snapshot = null;

                for (int Try = 0; Snapshot == null; Try++)
                    try { Snapshot = AccountsList.ToArray().Where(a => a != null).ToArray(); }
                    catch (ArgumentException) when (Try < 10) { }

                if (!BypassCountCheck && Snapshot.Length == 0) return;

                byte[] OldInfo = File.Exists(SaveFilePath) ? File.ReadAllBytes(SaveFilePath) : Array.Empty<byte>();
                string SaveData = JsonConvert.SerializeObject(Snapshot);

                FileInfo OldFile = new FileInfo(SaveFilePath);
                FileInfo Backup = new FileInfo($"{SaveFilePath}.backup");

                if (!Backup.Exists || (Backup.Exists && (DateTime.Now - Backup.LastWriteTime).TotalMinutes > 60 * 8))
                    File.WriteAllBytes(Backup.FullName, OldInfo);

                byte[] NewData;

                if (!PasswordHash.IsEmpty)
                    NewData = Cryptography.Encrypt(SaveData, ProtectedData.Unprotect(PasswordHash.ToArray(), Array.Empty<byte>(), DataProtectionScope.CurrentUser));
                else if (File.Exists(Path.Combine(Environment.CurrentDirectory, "NoEncryption.IUnderstandTheRisks.iautamor")))
                    NewData = Encoding.UTF8.GetBytes(SaveData);
                else // CurrentUser so other Windows users can't decrypt it; old LocalMachine files still load because Unprotect reads either scope.
                    NewData = ProtectedData.Protect(Encoding.UTF8.GetBytes(SaveData), Entropy, DataProtectionScope.CurrentUser);

                // Write beside the file and swap, so a crash mid-write can't leave a truncated AccountData.json.
                string TempPath = $"{SaveFilePath}.tmp";

                File.WriteAllBytes(TempPath, NewData);

                if (File.Exists(SaveFilePath))
                    File.Replace(TempPath, SaveFilePath, null);
                else
                    File.Move(TempPath, SaveFilePath);
            }
        }

        public void ResetEncryption(bool ManualReset = false)
        {
            foreach (var Form in Application.OpenForms.OfType<Form>())
                if (Form != this)
                    Form.Hide();

            IsResettingPassword = true;

            PasswordLayoutPanel.Visible = !PasswordHash.IsEmpty && ManualReset;
            PasswordSelectionPanel.Visible = false;
            EncryptionSelectionPanel.Visible = PasswordHash.IsEmpty || !ManualReset;

            PasswordPanel.Visible = true;
            PasswordPanel.BringToFront();
        }

        private void PasswordTextBox_KeyPress(object sender, KeyPressEventArgs e)
        {
            if (e.KeyChar == (char)Keys.Return)
            {
                UnlockButton.PerformClick();

                e.Handled = true;
            }
        }

        private void Error(string Message)
        {
            Program.Logger.Error(Message);

            throw new Exception(Message);
        }

        private void UnlockButton_Click(object sender, EventArgs e)
        {
            try
            {
                byte[] Hash = PasswordToHash(PasswordTextBox.Text);

                if (IsResettingPassword)
                {
                    byte[] Data = File.Exists(SaveFilePath) ? File.ReadAllBytes(SaveFilePath) : Array.Empty<byte>();

                    if (Data.Length > 0)
                    {
                        if (Cryptography.IsLocked(Data))
                        {
                            if (Hash == null)
                            {
                                EncryptionSelectionPanel.Visible = false;
                                PasswordSelectionPanel.Visible = false;
                                PasswordLayoutPanel.Visible = true;
                                PasswordPanel.Visible = true;
                                PasswordPanel.BringToFront();
                                PasswordTextBox.Focus();

                                return;
                            }

                            Cryptography.Decrypt(Data, Hash);

                            PasswordLayoutPanel.Visible = false;
                            EncryptionSelectionPanel.Visible = true;
                            IsResettingPassword = false;
                        }
                    }
                }
                else
                    LoadAccounts(Hash);
            }
            catch (Exception exception)
            {
                Dialogs.Show($"Incorrect Password!\n\n{exception.Message}", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { PasswordTextBox.Text = string.Empty; PasswordTextBox.Focus(); }
        }

        private void DefaultEncryptionButton_Click(object sender, EventArgs e)
        {
            PasswordHash = Array.Empty<byte>();
            SaveAccounts(true, true);

            PasswordPanel.Visible = false;
        }

        private void PasswordEncryptionButton_Click(object sender, EventArgs e)
        {
            EncryptionSelectionPanel.Visible = false;
            PasswordLayoutPanel.Visible = false;
            PasswordSelectionPanel.Visible = true;
        }

        public const int MinNewPasswordLength = 8; // new passwords only; unlocking still accepts the old 4+ so existing passwords keep working

        private ReadOnlyMemory<byte> LastHash = null;

        private void SetPasswordButton_Click(object sender, EventArgs e)
        {
            if (PasswordSelectionTB.Text.Length < MinNewPasswordLength)
            {
                Dialogs.Show("Invalid password, your password must contain 8 or more characters", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            byte[] Hash = CryptoHash.Hash(PasswordSelectionTB.Text);

            PasswordHash = new ReadOnlyMemory<byte>(ProtectedData.Protect(Hash, Array.Empty<byte>(), DataProtectionScope.CurrentUser));

            if (LastHash.IsEmpty)
            {
                LastHash = new ReadOnlyMemory<byte>(PasswordHash.ToArray());
                PasswordSelectionTB.Text = string.Empty;
                Dialogs.Show("Please confirm your password.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Asterisk);
            }
            else
            {
                if (ProtectedData.Unprotect(LastHash.ToArray(), Array.Empty<byte>(), DataProtectionScope.CurrentUser).SequenceEqual(Hash.ToArray()))
                {
                    SaveAccounts(true, true);

                    PasswordSelectionTB.Text = string.Empty;
                    PasswordPanel.Visible = false;

                    LastHash = null;
                }
                else
                    Dialogs.Show("You have entered the wrong password, please try again.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        CancellationTokenSource PasswordSelectionCancellationToken;

        private void PasswordSelectionTB_TextChanged(object sender, EventArgs e)
        {
            PasswordSelectionCancellationToken?.Cancel();

            SetPasswordButton.Enabled = false;

            PasswordSelectionCancellationToken = new CancellationTokenSource();
            var Token = PasswordSelectionCancellationToken.Token;

            Task.Run(async () =>
            {
                await Task.Delay(500); // Wait until the user has stopped typing to enable the continue button

                if (Token.IsCancellationRequested)
                    return;

                AccountsView.InvokeIfRequired(() => SetPasswordButton.Enabled = true);
            }, PasswordSelectionCancellationToken.Token);
        }

        private void PasswordPanel_VisibleChanged(object sender, EventArgs e)
        {
            OnPasswordPanelChanged();

            foreach (Control Control in Controls)
                if (Control != PasswordPanel)
                    Control.Enabled = !PasswordPanel.Visible;
        }

        public static bool GetUserID(string Username, out long UserId, out RestResponse response)
        {
            RestRequest request = LastValidAccount?.MakeRequest("v1/usernames/users", Method.Post) ?? new RestRequest("v1/usernames/users", Method.Post);
            request.AddJsonBody(new { usernames = new string[] { Username } });

            response = UsersClient.Execute(request);

            LastValidAccount?.ApplyRotatedCookie(response);

            if (response.StatusCode == HttpStatusCode.OK && response.Content.TryParseJson(out JObject UserData) && UserData.ContainsKey("data") && UserData["data"].Count() >= 1)
            {
                UserId = UserData["data"]?[0]?["id"].Value<long>() ?? -1;

                return true;
            }

            UserId = -1;

            return false;
        }

        public void UpdateAccountView(Account account) =>
            AccountsView.InvokeIfRequired(() => { AccountsView.UpdateObject(account); NotifyAccountsChanged(); });

        public enum ExistingAccountPolicy { Replace, Ask, Refuse }

        // Returns null and sets Error when nothing was added. OnExisting decides what happens when the cookie belongs to an account we already have under a different session.
        // Blocks on the network, so only call it from a non-UI thread (web API, browser login); the list change itself is marshalled to the UI thread.
        public static Account AddAccount(string SecurityToken, out string Error, ExistingAccountPolicy OnExisting = ExistingAccountPolicy.Replace, string AccountJSON = null) =>
            CommitAccount(new Account(SecurityToken, AccountJSON), OnExisting, out Error);

        // For the UI thread: validation runs off-thread, the prompt/list/save part runs back on it.
        public static async Task<(Account Account, string Error)> AddAccountAsync(string SecurityToken, ExistingAccountPolicy OnExisting, CancellationToken Token = default)
        {
            Account Added = CommitAccount(await Account.CreateAsync(SecurityToken, Token), OnExisting, out string Error);

            return (Added, Error);
        }

        // Shared by the classic import window and the modern UI: one cookie per entry, one at a time and gently (Roblox rate-limits). Returns how many were processed;
        // cancelling stops after the current entry. Accounts that are already saved ask Replace / Keep.
        public static async Task<int> ImportCookies(IList<string> Cookies, Action<int> OnStart, Action<int, Account, string> OnDone, CancellationToken Token)
        {
            int Done = 0;

            try
            {
                foreach (string Cookie in Cookies)
                {
                    OnStart?.Invoke(Done);

                    try
                    {
                        if (Done > 0) await Task.Delay(400, Token); // be gentle with Roblox during bulk imports

                        var (NewAccount, Error) = await AddAccountAsync(Cookie, ExistingAccountPolicy.Ask, Token);

                        OnDone?.Invoke(Done, NewAccount, Error);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception x)
                    {
                        Program.Logger.Error($"Importing an account failed: {x.Message}");

                        OnDone?.Invoke(Done, null, x.Message);
                    }

                    Done++;

                    if (Token.IsCancellationRequested) break;
                }
            }
            catch (OperationCanceledException) { }

            return Done;
        }

        private static Account CommitAccount(Account account, ExistingAccountPolicy OnExisting, out string Error)
        {
            Account Result = null;
            string Err = null;

            Instance.InvokeIfRequired(() => Result = CommitAccountOnUI(account, OnExisting, out Err));

            Error = Err;

            return Result;
        }

        private static Account CommitAccountOnUI(Account account, ExistingAccountPolicy OnExisting, out string Error)
        {
            Error = null;

            if (account.Valid)
            {
                Account exists = AccountsList.AsReadOnly().FirstOrDefault(acc => acc.UserID == account.UserID);

                if (exists != null)
                {
                    if (OnExisting != ExistingAccountPolicy.Replace && exists.SecurityToken != account.SecurityToken)
                    {
                        if (OnExisting == ExistingAccountPolicy.Refuse)
                            Error = $"{exists.Username} is already saved with a different session, replacing it is not allowed here.";
                        else if (!Utilities.YesNoPrompt("Roblox Account Manager", $"Replace the saved session for {exists.Username}?", "This account is already saved. Replacing it overwrites the stored cookie with the one you are importing.", false))
                            Error = "Import cancelled, the saved session was kept.";

                        if (Error != null) return null;
                    }

                    exists.SecurityToken = account.SecurityToken;
                    exists.LastUse = DateTime.Now;

                    ActivityLog.Write("replaced", exists, "saved session replaced");

                    if (account.SessionStatus != null) exists.SetSession(account.SessionStatus, false);
                    account = exists;

                    Instance.RefreshView(exists);
                }
                else
                {
                    AccountsList.Add(account);

                    ActivityLog.Write(OnExisting == ExistingAccountPolicy.Ask ? "imported" : "added", account);

                    Instance.ClearFilter(); // otherwise the new account could be hidden by the current search

                    Instance.RefreshView(account);
                }

                SaveAccounts(true);

                return account;
            }

            Error = account.ValidationError;

            return null;
        }

        public static string ShowDialog(string text, string caption, string defaultText = "", bool big = false) // tbh pasted from stackoverflow
        {
            Form prompt = new Form()
            {
                Width = 340,
                Height = big ? 420 : 125,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                Text = caption,
                StartPosition = FormStartPosition.CenterScreen
            };

            Label textLabel = new Label() { Left = 15, Top = 10, Text = text, AutoSize = true };
            Control textBox;
            Button confirmation = new Button() { Text = "OK", Left = 15, Width = 100, Top = big ? 350 : 50, DialogResult = DialogResult.OK };

            if (big) textBox = new RichTextBox() { Left = 15, Top = 15 + textLabel.Size.Height, Width = 295, Height = 330 - textLabel.Size.Height, Text = defaultText };
            else textBox = new TextBox() { Left = 15, Top = 25, Width = 295, Text = defaultText };

            confirmation.Click += (sender, e) => { prompt.Close(); };
            prompt.Controls.Add(textBox);
            prompt.Controls.Add(confirmation);
            prompt.Controls.Add(textLabel);
            if (!big) prompt.AcceptButton = confirmation;

            prompt.Rescale();

            return prompt.ShowDialog() == DialogResult.OK ? textBox.Text : "/UC";
        }

        // Non-blocking replacement for success-only message boxes; clears itself after 5 seconds.
        public static void SetStatus(string Text) => Instance?.InvokeIfRequired(() =>
        {
            Instance.StatusLabel.Text = Text;
            Instance.StatusTimer.Stop();
            Instance.StatusTimer.Start();

            StatusChanged?.Invoke(Text);
        });

        private void AccountManager_Load(object sender, EventArgs e)
        {
            StatusTimer.Tick += (s, ev) => { StatusTimer.Stop(); StatusLabel.Text = string.Empty; StatusChanged?.Invoke(string.Empty); };

            FormClosed += (s, ev) => { MultiRoblox.Shutdown(); ServerHistory.Flush(); Webhook.Stop(); Dashboard?.Quit(); Shell?.Quit(); };

            SessionCheckTimer.Tick += (s, ev) =>
            {
                if (AccountsList.Count == 0) return;

                ActivityLog.Write("periodic-check", null, 0, Utilities.Count(AccountsList.Count, "account"));
                _ = CheckSessions(AccountsList.ToList());
            };
            SessionCheckTimer.Enabled = General.Get<bool>("PeriodicSessionCheck");

            PasswordPanel.Dock = DockStyle.Fill;

            string AFN = Path.Combine(Directory.GetCurrentDirectory(), "Auto Update.exe");
            string AU2FN = Path.Combine(Directory.GetCurrentDirectory(), "AU.exe");

            if (File.Exists(AFN)) File.Delete(AFN);
            if (File.Exists(AU2FN)) File.Delete(AU2FN);

            DirectoryInfo UpdateDir = new DirectoryInfo(Path.Combine(Environment.CurrentDirectory, "Update"));

            if (UpdateDir.Exists)
                UpdateDir.RecursiveDelete();

            afform = new ArgumentsForm();
            ServerListForm = new ServerList();
            UtilsForm = new AccountUtils();
            ImportAccountsForm = new ImportForm();
            FieldsForm = new AccountFields();
            ThemeForm = new ThemeEditor();
            RGForm = new RecentGamesForm();

            MainClient = new RestClient("https://www.roblox.com/");
            AvatarClient = new RestClient("https://avatar.roblox.com/");
            AuthClient = new RestClient("https://auth.roblox.com/");
            EconClient = new RestClient("https://economy.roblox.com/");
            AccountClient = new RestClient("https://accountsettings.roblox.com/");
            GameJoinClient = new RestClient(new RestClientOptions("https://gamejoin.roblox.com/") { UserAgent = "Roblox/WinInet" });
            UsersClient = new RestClient("https://users.roblox.com");
            FriendsClient = new RestClient("https://friends.roblox.com");
            Web13Client = new RestClient("https://web.roblox.com/");

            if (File.Exists(SaveFilePath))
                LoadAccounts();
            else
                if (ModernWanted) Gate = GateKind.Setup; // first run: the modern window asks how to protect the data
                else ResetEncryption();

            ApplyTheme();

            RGForm.RecentGameSelected += (sender, e) => { PlaceID.Text = e.Game.Details?.placeId.ToString(); };

            PlaceID.Text = General.Exists("SavedPlaceId") ? General.Get("SavedPlaceId") : "5315046213";
            UserID.Text = General.Exists("SavedFollowUser") ? General.Get("SavedFollowUser") : string.Empty;

            if (!Developer.Get<bool>("DevMode"))
            {
                AccountsStrip.Items.Remove(viewFieldsToolStripMenuItem);
                AccountsStrip.Items.Remove(getAuthenticationTicketToolStripMenuItem);
                AccountsStrip.Items.Remove(copyRbxplayerLinkToolStripMenuItem);
                AccountsStrip.Items.Remove(copySecurityTokenToolStripMenuItem);
                AccountsStrip.Items.Remove(copyAppLinkToolStripMenuItem);
            }
            else
                ArgumentsB.Visible = true;

            if (General.Get<bool>("HideUsernames"))
                HideUsernamesCheckbox.Checked = true;

            if (General.Get<bool>("CheckForUpdates"))
            {
                Task.Run(() =>
                {
                    try
                    {
                        ServicePointManager.Expect100Continue = true;
                        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls12 | SecurityProtocolType.Ssl3;

                        WebClient WC = new WebClient();
                        Assembly assembly = Assembly.GetExecutingAssembly();
                        FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(assembly.Location);
                        WC.Headers["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/95.0.4638.54 Safari/537.36";
                        string Releases = WC.DownloadString($"https://api.github.com/repos/{Program.RepoSlug}/releases/latest");
                        Match match = Regex.Match(Releases, @"""tag_name"":\s*""?([^""]+)");

                        if (match.Success)
                        {
                            string Current = fvi.FileVersion.TrimEnd('.', '0').Replace(".", string.Empty);
                            string New = match.Groups[1].Value.TrimEnd('.', '0').Replace(".", string.Empty);

                            if (Current.Length > New.Length)
                                New = New.PadRight(Current.Length, '0');
                            else if (New.Length > Current.Length)
                                Current = Current.PadRight(New.Length, '0');

                            if (double.TryParse(New, out double NV) && double.TryParse(Current, out double CV) && NV > CV)
                            {
                                WaitForModernReady(); // so the prompt is an in-page dialog, and not over the unlock screen

                                bool ShouldUpdate = Utilities.YesNoPrompt("Roblox Account Manager", "An update is available", "Would you like to update now?");

                                if (ShouldUpdate)
                                {
                                    File.WriteAllBytes(AFN, File.ReadAllBytes(Application.ExecutablePath));
                                    Process.Start(AFN, "-update");
                                    Environment.Exit(1);
                                    //if (File.Exists(AFN))
                                    //{
                                    //    Process.Start(AFN, "skip");
                                    //    Environment.Exit(1);
                                    //}
                                    //else
                                    //{
                                    //    Dialogs.Show("You do not have the auto updater downloaded, go to the github page and download the latest release.");
                                    //    Process.Start($"https://github.com/{Program.RepoSlug}/releases");
                                    //}
                                }
                            }
                        }
                    }
                    catch { }
                });
            }

            if (!General.Get<bool>("DisableAgingAlert"))
                Username.Renderer = new AccountRenderer();

            try
            {
                if (Developer.Get<bool>("EnableWebServer"))
                {
                    string Port = WebServer.Exists("WebServerPort") ? WebServer.Get("WebServerPort") : "7963";

                    List<string> Prefixes = new List<string>() { $"http://localhost:{Port}/" };

                    if (WebServer.Get<bool>("AllowExternalConnections"))
                        if (Program.Elevated)
                            Prefixes.Add($"http://*:{Port}/");
                        else
                            using (Process proc = new Process() { StartInfo = new ProcessStartInfo(AppDomain.CurrentDomain.FriendlyName, "-adminRequested") { Verb = "runas" } })
                                try
                                {
                                    proc.Start();
                                    Environment.Exit(1);
                                }
                                catch { }


                    AltManagerWS = new WebServer(SendResponse, Prefixes.ToArray());
                    AltManagerWS.Run();
                }
            }
            catch (Exception x) { Dialogs.Show($"Failed to start webserver!\n\n{x}", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Error); }

            Task.Run(() =>
            {
                WebClient WC = new WebClient();
                string VersionJSON = WC.DownloadString("https://clientsettings.roblox.com/v1/client-version/WindowsPlayer");

                if (JObject.Parse(VersionJSON).TryGetValue("clientVersionUpload", out JToken token))
                    CurrentVersion = token.Value<string>();
            });

            IniSettings.Save("RAMSettings.ini");

            PlaceID.AutoCompleteCustomSource = new AutoCompleteStringCollection();
            PlaceID.AutoCompleteMode = AutoCompleteMode.Suggest;
            PlaceID.AutoCompleteSource = AutoCompleteSource.CustomSource;

            Task.Run(LoadRecentGames);

            if (General.Get<bool>("ShuffleJobId"))
                ShuffleIcon_Click(null, EventArgs.Empty);

            // Always created so the settings checkbox can switch it on later; it only runs when the (confirmed) setting is on.
            AutoCookieRefresh = new System.Timers.Timer(60000 * 5) { Enabled = General.Get<bool>("AutoCookieRefresh") };
            AutoCookieRefresh.Elapsed += async (s, e) =>
            {
                if (Interlocked.Exchange(ref CookieRefreshRunning, 1) == 1) return; // a slow pass must not overlap the next tick

                try
                {
                    int Count = 0;
                    Account[] Snapshot = null;

                    AccountsView.InvokeIfRequired(() => Snapshot = AccountsList.ToArray()); // the UI thread owns the list

                    foreach (var Account in Snapshot)
                    {
                        if (Account.GetField("NoCookieRefresh") != "true" && (DateTime.Now - Account.LastUse).TotalDays > 20 && (DateTime.Now - Account.LastAttemptedRefresh).TotalDays >= 7)
                        {
                            Program.Logger.Info($"Attempting cookie refresh for account {Account.UserID} | Last Use: {Account.LastUse}");

                            Account.LastAttemptedRefresh = DateTime.Now;

                            bool Refreshed = Account.LogOutOfOtherSessions(true);

                            if (Refreshed) Count++;

                            ActivityLog.Write("cookie-refresh", Account, Refreshed ? "ok" : "failed");

                            await Task.Delay(5000);
                        }
                    }
                }
                catch (Exception x) { Program.Logger.Error($"Automatic cookie refresh failed: {x.Message}"); }
                finally { Volatile.Write(ref CookieRefreshRunning, 0); }
            };

            var PresenceTimer = new System.Timers.Timer(60000 * 2) { Enabled = true };
            PresenceTimer.Elapsed += (s, e) => AccountsView.InvokeIfRequired(async () => await UpdatePresence());
        }

        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;

            if (AccountsView.BackColor != ThemeEditor.AccountBackground || AccountsView.ForeColor != ThemeEditor.AccountForeground)
            {
                AccountsView.BackColor = ThemeEditor.AccountBackground;
                AccountsView.ForeColor = ThemeEditor.AccountForeground;

                RefreshView();
            }

            AccountsView.HeaderStyle = ThemeEditor.ShowHeaders ? (AccountsView.ShowGroups ? ColumnHeaderStyle.Nonclickable : ColumnHeaderStyle.Clickable) : ColumnHeaderStyle.None;
            AccountsView.CellEditActivation = ObjectListView.CellEditActivateMode.DoubleClick;

            Controls.ApplyTheme();

            UpdateFavoritesOnlyButton();

            if (AccountsView.EmptyListMsgOverlay is TextOverlay Overlay) // the default overlay is white on white-ish in a dark theme
            {
                Overlay.BackColor = ThemeEditor.AccountBackground;
                Overlay.TextColor = ThemeEditor.AccountForeground;
                Overlay.BorderColor = ThemeEditor.AccountBackground;
                Overlay.Transparency = 255;
            }

            afform.ApplyTheme();
            ServerListForm.ApplyTheme();
            UtilsForm.ApplyTheme();
            ImportAccountsForm.ApplyTheme();
            FieldsForm.ApplyTheme();
            ThemeForm.ApplyTheme();
            RGForm.ApplyTheme();

            ControlForm?.ApplyTheme();
            SettingsForm?.ApplyTheme();
        }

        private async void LoadRecentGames()
        {
            RecentGames = new List<Game>();

            if (File.Exists(RecentGamesFilePath))
            {
                List<Game> Games = JsonConvert.DeserializeObject<List<Game>>(File.ReadAllText(RecentGamesFilePath));

                RGForm.LoadGames(Games);

                foreach (Game RG in Games.Where(g => g?.Details?.placeId > 0))
                    await AddRecentGame(RG, true);

                // saved without a name by an older version: look it up again
                foreach (Game RG in RecentGames.Where(g => g.Details.name == "Unknown").ToArray())
                    await AddRecentGame(new Game(RG.Details.placeId));
            }
        }

        private async Task AddRecentGame(Game RG, bool Loading = false)
        {
            await RG.WaitForDetails();

            RecentGames.RemoveAll(g => g?.Details?.placeId == RG.Details?.placeId);

            while (RecentGames.Count > General.Get<int>("MaxRecentGames"))
            {
                this.InvokeIfRequired(() => PlaceID.AutoCompleteCustomSource.Remove(RecentGames[0].Details?.filteredName));
                RecentGames.RemoveAt(0);
            }

            RecentGames.Add(RG);

            this.InvokeIfRequired(() => PlaceID.AutoCompleteCustomSource.Add(RG.Details.filteredName));

            if (!Loading)
            {
                this.InvokeIfRequired(() => RecentGameAdded?.Invoke(this, new GameArgs(RG)));

                lock (rgSaveLock)
                    File.WriteAllText(RecentGamesFilePath, JsonConvert.SerializeObject(RecentGames));
            }
        }

        private readonly List<ServerData> AttemptedJoins = new List<ServerData>();

        private string WebServerResponse(object Message, bool Success) => JsonConvert.SerializeObject(new { Success, Message });

        private bool IsWebPasswordValid(string Password)
        {
            if (WSPassword == null || WSPassword.Length < 6 || Password == null || Password.Length != WSPassword.Length) return false;

            int Diff = 0; // constant-time compare so the password can't be guessed by timing

            for (int i = 0; i < Password.Length; i++) Diff |= Password[i] ^ WSPassword[i];

            return Diff == 0;
        }

        private string SendResponse(HttpListenerContext Context)
        {
            HttpListenerRequest request = Context.Request;

            bool V2 = request.Url.AbsolutePath.StartsWith("/v2/");
            string AbsolutePath = V2 ? request.Url.AbsolutePath.Substring(3) : request.Url.AbsolutePath;

            string Reply(string Response, bool Success = false, int Code = -1, string Raw = null)
            {
                Context.Response.StatusCode = Code > 0 ? Code : (Success ? 200 : 400);

                return V2 ? WebServerResponse(Response, Success) : (Raw ?? Response);
            }

            if (!request.IsLocal && !WebServer.Get<bool>("AllowExternalConnections")) return Reply("External connections are not allowed", false, 401, string.Empty);
            // Browsers always send one of these; scripts and executors don't. Stops websites you visit from driving the API.
            if (request.Headers["Origin"] != null || request.Headers["Sec-Fetch-Site"] != null) return Reply("Browser requests are not allowed", false, 403, string.Empty);
            if (AbsolutePath == "/favicon.ico") return ""; // always return nothing

            if (AbsolutePath == "/Running") return Reply("Roblox Account Manager is running", true, Raw: "true");

            string Body = new StreamReader(request.InputStream).ReadToEnd();
            string Method = AbsolutePath.Substring(1);
            string Account = request.QueryString["Account"];
            string Password = request.QueryString["Password"];

            bool PasswordOk = IsWebPasswordValid(Password);

            if (WebServer.Get<bool>("EveryRequestRequiresPassword") && !PasswordOk) return Reply("Invalid Password, make sure your password contains 6 or more characters", false, 401, "Invalid Password");

            if ((Method == "GetCookie" || Method == "GetAccounts" || Method == "LaunchAccount" || Method == "FollowUser" || Method == "ImportCookie") && !PasswordOk) return Reply("Invalid Password, make sure your password contains 6 or more characters", false, 401, "Invalid Password");

            if (Method == "GetAccounts")
            {
                if (!WebServer.Get<bool>("AllowGetAccounts")) return Reply("Method `GetAccounts` not allowed", false, 401, "Method not allowed");

                string Names = "";
                string GroupFilter = request.QueryString["Group"];

                foreach (Account acc in AccountsList)
                {
                    if (!string.IsNullOrEmpty(GroupFilter) && acc.Group != GroupFilter) continue;

                    Names += acc.Username + ",";
                }

                return Reply(Names.Remove(Names.Length - 1), true, Raw: Names.Remove(Names.Length - 1));
            }

            if (Method == "GetAccountsJson")
            {
                if (!WebServer.Get<bool>("AllowGetAccounts")) return Reply("Method `GetAccountsJson` not allowed", false, 401, "Method not allowed");

                string GroupFilter = request.QueryString["Group"];
                bool ShowCookies = PasswordOk && request.QueryString["IncludeCookies"] == "true" && WebServer.Get<bool>("AllowGetCookie");

                List<object> Objects = new List<object>();

                foreach (Account acc in AccountsList)
                {
                    if (!string.IsNullOrEmpty(GroupFilter) && acc.Group != GroupFilter) continue;

                    object AccountObject = new
                    {
                        acc.Username,
                        acc.UserID,
                        acc.Alias,
                        acc.Description,
                        acc.Group,
                        acc.CSRFToken,
                        LastUsed = acc.LastUse.ToRobloxTick(),
                        Cookie = ShowCookies ? acc.SecurityToken : null,
                        acc.Fields,
                    };

                    Objects.Add(AccountObject);
                }

                return Reply(JsonConvert.SerializeObject(Objects), true);
            }

            if (Method == "ImportCookie")
            {
                Account New = AddAccount(request.QueryString["Cookie"], out string ImportError, ExistingAccountPolicy.Refuse);

                bool Success = New != null;

                return Reply(Success ? "Cookie successfully imported" : $"[ImportCookie] {ImportError}", Success, Raw: Success ? "true" : "false");
            }

            if (string.IsNullOrEmpty(Account)) return Reply("Empty Account", false);

            Account account = AccountsList.FirstOrDefault(x => x.Username == Account || x.UserID.ToString() == Account);

            if (account == null || !account.GetCSRFToken(out string Token)) return Reply("Invalid Account, the account's cookie may have expired and resulted in the account being logged out", false, Raw: "Invalid Account");

            if (Method == "GetCookie")
            {
                if (!WebServer.Get<bool>("AllowGetCookie")) return Reply("Method `GetCookie` not allowed", false, 401, "Method not allowed");

                return Reply(account.SecurityToken, true);
            }

            if (Method == "LaunchAccount")
            {
                if (!WebServer.Get<bool>("AllowLaunchAccount")) return Reply("Method `LaunchAccount` not allowed", false, 401, "Method not allowed");

                bool ValidPlaceId = long.TryParse(request.QueryString["PlaceId"], out long PlaceId) && PlaceId > 0; if (!ValidPlaceId) return Reply("Invalid PlaceId provided", false, Raw: "Invalid PlaceId");

                string JobID = !string.IsNullOrEmpty(request.QueryString["JobId"]) ? request.QueryString["JobId"] : "";
                string FollowUser = request.QueryString["FollowUser"];
                string JoinVIP = request.QueryString["JoinVIP"];

                account.JoinServer(PlaceId, JobID, FollowUser == "true", JoinVIP == "true");

                return Reply($"Launched {Account} to {PlaceId}", true);
            }

            if (Method == "FollowUser") // https://github.com/ic3w0lf22/Roblox-Account-Manager/pull/52
            {
                if (!WebServer.Get<bool>("AllowLaunchAccount")) return Reply("Method `FollowUser` not allowed", false, 401, "Method not allowed");

                string User = request.QueryString["Username"]; if (string.IsNullOrEmpty(User)) return Reply("Invalid Username Parameter", false);

                if (!GetUserID(User, out long UserId, out var Response))
                    return Reply($"[{Response.StatusCode} {Response.StatusDescription}] Failed to get UserId: {Response.Content}", false);

                account.JoinServer(UserId, "", true);

                return Reply($"Joining {User}'s game on {Account}", true);
            }

            if (Method == "GetCSRFToken") return Reply(Token, true);
            if (Method == "GetAlias") return Reply(account.Alias, true);
            if (Method == "GetDescription") return Reply(account.Description, true);

            if (Method == "BlockUser" && !string.IsNullOrEmpty(request.QueryString["UserId"]))
                try
                {
                    var Res = account.BlockUserId(request.QueryString["UserId"], Context: Context);

                    return Reply(Res.Content, Res.IsSuccessful, (int)Res.StatusCode);
                }
                catch (Exception x) { return Reply(x.Message, false, 500); }
            if (Method == "UnblockUser" && !string.IsNullOrEmpty(request.QueryString["UserId"]))
                try
                {
                    var Res = account.UnblockUserId(request.QueryString["UserId"], Context: Context);

                    return Reply(Res.Content, Res.IsSuccessful, (int)Res.StatusCode);
                }
                catch (Exception x) { return Reply(x.Message, false, 500); }
            if (Method == "GetBlockedList") try
                {
                    var Res = account.GetBlockedList(Context);

                    return Reply(Res.Content, Res.IsSuccessful, (int)Res.StatusCode);
                }
                catch (Exception x) { return Reply(x.Message, false, 500); }
            if (Method == "UnblockEveryone" && account.UnblockEveryone(out string UbRes) is bool UbSuccess) return Reply(UbRes, UbSuccess);

            if (Method == "SetServer" && !string.IsNullOrEmpty(request.QueryString["PlaceId"]) && !string.IsNullOrEmpty(request.QueryString["JobId"]))
            {
                string RSP = account.SetServer(Convert.ToInt64(request.QueryString["PlaceId"]), request.QueryString["JobId"], out bool Success);

                return Reply(RSP, Success);
            }

            if (Method == "SetRecommendedServer")
            {
                int attempts = 0;
                string res = "-1";

                for (int i = RBX_Alt_Manager.ServerList.servers.Count - 1; i > 0; i--)
                {
                    if (attempts > 10)
                        return Reply("Too many failed attempts", false);

                    ServerData server = RBX_Alt_Manager.ServerList.servers[i];

                    if (AttemptedJoins.FirstOrDefault(x => x.id == server.id) != null) continue;
                    if (server.type != "VIP" && ServerHistory.Allowed(!string.IsNullOrEmpty(request.QueryString["PlaceId"]) ? Convert.ToInt64(request.QueryString["PlaceId"]) : RBX_Alt_Manager.ServerList.CurrentPlaceID, new[] { server.id }).Count == 0) continue; // blacklisted or just failed
                    if (AttemptedJoins.Count > 100) AttemptedJoins.Clear();

                    AttemptedJoins.Add(server);

                    attempts++;

                    res = account.SetServer(!string.IsNullOrEmpty(request.QueryString["PlaceId"]) ? Convert.ToInt64(request.QueryString["PlaceId"]) : RBX_Alt_Manager.ServerList.CurrentPlaceID, server.id, out bool iSuccess);

                    if (iSuccess)
                        return Reply(res, iSuccess);
                }

                bool Success = !string.IsNullOrEmpty(res);

                return Reply(Success ? "Failed" : res, Success);
            }

            if (Method == "GetField" && !string.IsNullOrEmpty(request.QueryString["Field"])) return Reply(account.GetField(request.QueryString["Field"]), true);

            if (Method == "SetField" && !string.IsNullOrEmpty(request.QueryString["Field"]) && !string.IsNullOrEmpty(request.QueryString["Value"]))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `SetField` not allowed", false, 401, "Method not allowed");

                account.SetField(request.QueryString["Field"], request.QueryString["Value"]);

                return Reply($"Set Field {request.QueryString["Field"]} to {request.QueryString["Value"]} for {account.Username}", true);
            }
            if (Method == "RemoveField" && !string.IsNullOrEmpty(request.QueryString["Field"]))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `RemoveField` not allowed", false, 401, "Method not allowed");

                account.RemoveField(request.QueryString["Field"]);

                return Reply($"Removed Field {request.QueryString["Field"]} from {account.Username}", true);
            }

            if (Method == "SetAvatar" && Body.TryParseJson(out object _))
            {
                account.SetAvatar(Body);

                return Reply($"Attempting to set avatar of {account.Username} to {Body}", true);
            }

            if (Method == "SetAlias" && !string.IsNullOrEmpty(Body))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return Reply("Method `SetAlias` not allowed", false, Raw: "Method not allowed");

                account.Alias = Body;
                UpdateAccountView(account);

                return Reply($"Set Alias of {account.Username} to {Body}", true);
            }
            if (Method == "SetDescription" && !string.IsNullOrEmpty(Body))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) Reply("Method `SetDescription` not allowed", false, Raw: "Method not allowed");

                account.Description = Body;
                UpdateAccountView(account);

                return Reply($"Set Description of {account.Username} to {Body}", true);
            }
            if (Method == "AppendDescription" && !string.IsNullOrEmpty(Body))
            {
                if (!WebServer.Get<bool>("AllowAccountEditing")) return V2 ? WebServerResponse("Method `AppendDescription` not allowed", false) : "Method not allowed";

                account.Description += Body;
                UpdateAccountView(account);

                return Reply($"Appended Description of {account.Username} with {Body}", true);
            }

            return Reply("404 not found", false, 404);
        }

        private void AccountManager_Shown(object sender, EventArgs e)
        {
            StartModern();

            // Behind the modern unlock / setup screen they wait until it is done (GateDone). Otherwise they wait for the modern window, so their dialogs are in-page ones.
            if (Gate == GateKind.None) { if (ModernWanted) _ = RunStartupWhenReadyAsync(); else RunStartupTasks(); }
        }

        // What starts once the window is up (and, with a password, unlocked): Multi Roblox, Account Control, the runtime and cookie-refresh checks.
        private bool StartupRan;

        private void RunStartupTasks()
        {
            if (StartupRan) return; // GateDone, the fallback and the page-ready wait can each ask

            StartupRan = true;

            if (!UpdateMultiRoblox() && !General.Get<bool>("HideRbxAlert"))
                Dialogs.Show("Roblox is currently running. Multi-Roblox will activate by itself once Roblox is closed.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

            if (AccountControl.Get<bool>("StartOnLaunch") && AccountControl.Get<bool>("Enabled"))
                LaunchNexus.PerformClick();

            CheckVCRuntime();
            ConfirmAutoCookieRefresh();
        }

        // Starts or stops holding the Roblox mutex/event (see MultiRoblox). Returns false while it is still waiting for a running Roblox to close.
        public bool UpdateMultiRoblox()
        {
            MultiRoblox.Set(General.Get<bool>("EnableMultiRbx"));

            return MultiRoblox.State != MultiRoblox.Waiting;
        }

        private void Remove_Click(object sender, EventArgs e) => RemoveAccounts(SelectedList());

        // the last removal, kept in memory only (never written) so it can be undone for a few seconds
        private List<(int Index, Account Account)> Removed;
        private readonly System.Windows.Forms.Timer ForgetRemoved = new System.Windows.Forms.Timer { Interval = 15000 };

        // Puts the last removed accounts back where they were. Returns how many came back.
        public int UndoRemove()
        {
            ForgetRemoved.Stop();

            var Back = Removed?.Where(r => !AccountsList.Any(a => a.UserID == r.Account.UserID)).ToList(); // one may have been added again since
            Removed = null;

            if (Back == null || Back.Count == 0) return 0;

            foreach (var r in Back) // ascending, so every index is the original one again
            {
                AccountsList.Insert(Math.Min(r.Index, AccountsList.Count), r.Account);
                ActivityLog.Write("added", r.Account, "undo");
            }

            RefreshView();
            SaveAccounts(true, true);

            return Back.Count;
        }

        // Shared by the classic Remove button / context menu and the modern UI. Asks first; returns true when the accounts were removed.
        public bool RemoveAccounts(List<Account> Targets)
        {
            Targets = Targets.Where(a => a != null).ToList();

            if (Targets.Count == 0) return false;

            bool One = Targets.Count == 1;
            // the same names the list shows, so "Hide usernames" holds here too
            string Names = string.Join("\n", Targets.Take(5).Select(a => !string.IsNullOrEmpty(a.Alias) ? a.Alias : HideUsernamesOn ? "Hidden account" : a.Username));

            if (Targets.Count > 5) Names += $"\nand {Targets.Count - 5} more";

            DialogResult result = Dialogs.Ask(new Dialogs.Request
            {
                Title = One ? "Remove Account" : "Remove Accounts",
                Text = (One ? "Remove this account?" : $"Remove {Targets.Count} accounts?") + $"\n\n{Names}\n\n" +
                    (One ? "Its saved login is deleted from this PC. The Roblox account itself is not affected." : "Their saved logins are deleted from this PC. The Roblox accounts themselves are not affected."),
                Buttons = MessageBoxButtons.YesNo,
                Icon = MessageBoxIcon.Warning,
                DefaultNo = true
            }).Result;

            if (result != DialogResult.Yes) return false;

            ForgetRemoved.Stop();
            ForgetRemoved.Tick -= Forget;
            ForgetRemoved.Tick += Forget;
            Removed = Targets.Select(a => (Index: AccountsList.IndexOf(a), Account: a)).Where(r => r.Index >= 0).OrderBy(r => r.Index).ToList();
            ForgetRemoved.Start();

            foreach (Account acc in Targets)
            {
                AccountsList.Remove(acc);
                ActivityLog.Write("removed", acc);
            }

            RefreshView();

            SaveAccounts(false, true); // the list may now be empty, which must still be saved

            return true;
        }

        private void Forget(object sender, EventArgs e)
        {
            ForgetRemoved.Stop();
            Removed = null;
        }

        private async void Add_Click(object sender, EventArgs e)
        {
            Add.Enabled = false;

            await AddViaBrowser();

            Add.Enabled = true;
        }

        // Shared by the classic Add button and the modern UI. The user logs in themselves in a WebView2 window, which adds the account when they are done.
        public Task AddViaBrowser() => BrowserWindow.Launch(Login: true);

        private void manualToolStripMenuItem_Click(object sender, EventArgs e) => Add.PerformClick();

        private void addAccountsToolStripMenuItem_Click(object sender, EventArgs e) => Add.PerformClick();

        private void byCookieToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ImportAccountsForm.Show();
            ImportAccountsForm.WindowState = FormWindowState.Normal;
            ImportAccountsForm.BringToFront();
        }

        private void AccountsView_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (AccountsView.SelectedItems.Count != 1)
            {
                SelectedAccount = null;
                SelectedAccountItem = null;

                if (AccountsView.SelectedObjects.Count > 1)
                    SelectedAccounts = AccountsView.SelectedObjects.Cast<Account>().ToList();

                return;
            }

            SelectedAccount = AccountsView.SelectedObject as Account;
            SelectedAccountItem = AccountsView.SelectedItem;

            if (SelectedAccount == null) return;

            AccountsView.HideSelection = false;

            Alias.Text = SelectedAccount.Alias;
            DescriptionBox.Text = SelectedAccount.Description;

            if (!string.IsNullOrEmpty(SelectedAccount.GetField("SavedPlaceId"))) PlaceID.Text = SelectedAccount.GetField("SavedPlaceId");
            if (!string.IsNullOrEmpty(SelectedAccount.GetField("SavedJobId"))) JobID.Text = SelectedAccount.GetField("SavedJobId");
        }

        private void SetAlias_Click(object sender, EventArgs e) => ApplyAlias(SelectedList(), Alias.Text);

        private void SetDescription_Click(object sender, EventArgs e) => ApplyDescription(SelectedList(), DescriptionBox.Text);

        // The Account setters ignore values that are too long (50 / 5000 characters); callers that take user input should check that first.
        public void ApplyAlias(IEnumerable<Account> Targets, string Text)
        {
            foreach (Account account in Targets) account.Alias = Text;

            RefreshView();
        }

        public void ApplyDescription(IEnumerable<Account> Targets, string Text)
        {
            foreach (Account account in Targets) account.Description = Text;

            RefreshView();
        }

        private void JoinServer_Click(object sender, EventArgs e)
        {
            string Place = PlaceID.Text, Job = JobID.Text;

            if (!JoinAccounts(SelectedList(), ref Place, ref Job, !PlaceTimer.Enabled)) { Dialogs.Show("Enter a game's Place ID or its Roblox link."); return; }

            PlaceID.Text = Place;
            if (JobID.Text != Job) JobID.Text = Job;
        }

        public void RememberGame(long PlaceId) => _ = Task.Run(() => AddRecentGame(new Game(PlaceId)));

        // Shared by the classic Join button and the modern UI. Normalizes the Place/Job text (links, "VIP:" prefix) the way the old handler did;
        // returns false when there is no usable Place ID.
        public bool JoinAccounts(List<Account> Targets, ref string PlaceText, ref string JobText, bool RememberGame = true)
        {
            string Typed = PlaceText;
            Game G = RecentGames?.FirstOrDefault(RG => RG?.Details?.filteredName == Typed); // the classic box suggests recent games by name
            long PlaceId = G != null ? G.Details.placeId : LaunchPlanner.ParsePlace(PlaceText);

            if (PlaceId <= 0) return false;
            if (LaunchPlanner.HasPrivateCode(PlaceText)) JobText = PlaceText;

            JobText = LaunchPlanner.PrivateLink(JobText) ?? JobText;

            PlaceText = PlaceId.ToString();

            bool VIPServer = JobText.Length > 4 && JobText.Substring(0, 4) == "VIP:";

            if (RememberGame)
                this.RememberGame(PlaceId);

            CancelLaunching();

            string Job = VIPServer ? JobText.Substring(4) : JobText;
            List<Account> Accounts = Targets.Where(a => a != null).ToList();

            if (Accounts.Count == 0) return true;

            new Thread(async () => // finally fixing an ancient bug in a dumb way, p.s. i do not condone this.
            {
                if (Accounts.Count > 1)
                {
                    LauncherToken = new CancellationTokenSource();

                    await LaunchAccounts(Accounts, PlaceId, Job, false, VIPServer);
                }
                else
                {
                    string res = await Accounts[0].JoinServer(PlaceId, Job, false, VIPServer);

                    if (!res.Contains("Success"))
                        ShowLaunchError(Accounts[0], res);
                }
            }).Start();

            return true;
        }

        private async void Follow_Click(object sender, EventArgs e) => await FollowUser(SelectedList(), UserID.Text);

        // Shared by the classic Follow button and the modern UI.
        public async Task FollowUser(List<Account> Targets, string FollowName)
        {
            long UserId = 0;            RestResponse Response = null;

            if (!await Task.Run(() => { bool Found = GetUserID(FollowName, out long Id, out var Res); UserId = Id; Response = Res; return Found; }))
            {
                Dialogs.Show(Response.StatusCode == 0 ? "Couldn't reach Roblox (network error or timeout) to look up that user." : $"[{Response.StatusCode} {Response.StatusDescription}] Failed to get UserId: {Response.Content}");
                return;
            }
    
            if (!(await Presence.GetPresenceSingular(UserId) is UserPresence Status && Status.userPresenceType == UserPresenceType.InGame && Status.placeId is long FollowPlaceID && FollowPlaceID > 0) &&
                !Utilities.YesNoPrompt("Warning", "The user you are trying to follow is not in game or has their joins off", "Do you want to attempt to join anyways?")) return;

            CancelLaunching();

            Targets = Targets.Where(a => a != null).ToList();

            if (Targets.Count > 1)
            {
                LauncherToken = new CancellationTokenSource();

                await LaunchAccounts(Targets, UserId, "", true);
            }
            else if (Targets.Count == 1)
            {
                string res = await Targets[0].JoinServer(UserId, "", true);

                if (!res.Contains("Success"))
                    ShowLaunchError(Targets[0], res);
            }
        }

        // The classic window shows JoinServer's text as it is. The modern window words it for players and offers "Log in again" for an expired login.
        private void ShowLaunchError(Account Acc, string Result)
        {
            ModernShell Host = ModernHost;

            if (Host == null) Dialogs.Show(Result);
            else if (Result.Contains("already being launched")) Dialogs.Show("That account is already being launched."); // JoinServer's text has the username in it
            else if (LaunchPlanner.Classify(Result) == LaunchPlanner.Outcome.AccountProblem) Host.PostEvent("needsLogin", new { userId = Acc.UserID });
            else Dialogs.Show(LaunchPlanner.Reason(Result));
        }

        private void ServerList_Click(object sender, EventArgs e)
        {
            Form Host = HostForm;

            if (AccountsList.Count == 0 || LastValidAccount == null)
                Dialogs.Show("Some features may not work unless there is a valid account", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            if (ServerListForm.Visible)
            {
                ServerListForm.WindowState = FormWindowState.Normal;
                ServerListForm.BringToFront();
            }
            else
                ServerListForm.Show();

            ServerListForm.Busy = false; // incase it somehow bugs out

            ServerListForm.StartPosition = FormStartPosition.Manual;
            ServerListForm.Top = Host.Top;
            ServerListForm.Left = Host.Right;
        }

        private void HideUsernamesCheckbox_CheckedChanged(object sender, EventArgs e)
        {
            General.Set("HideUsernames", HideUsernamesCheckbox.Checked ? "true" : "false");

            AccountsView.BeginUpdate();

            Username.Width = HideUsernamesCheckbox.Checked ? 0 : (int)(120 * Program.Scale);

            AccountsView.EndUpdate();

            if (FilterActive) UpdateFilter(); // username matching depends on this checkbox
        }

        private void removeAccountToolStripMenuItem_Click(object sender, EventArgs e) => RemoveAccounts(SelectedList());

        private void AccountManager_FormClosing(object sender, FormClosingEventArgs e)
        {
            AltManagerWS?.Stop();

            if (PlaceID == null || string.IsNullOrEmpty(PlaceID.Text)) return;

            General.Set("SavedPlaceId", PlaceID.Text);
            General.Set("SavedFollowUser", UserID.Text);
            IniSettings.Save("RAMSettings.ini");
        }

        private void BrowserButton_Click(object sender, EventArgs e)
        {
            if (SelectedAccount == null)
            {
                Dialogs.Show("No Account Selected!");
                return;
            }

            UtilsForm.Show();
            UtilsForm.WindowState = FormWindowState.Normal;
            UtilsForm.BringToFront();
        }

        private void getAuthenticationTicketToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedAccount != null)
            {
                if (SelectedAccount.GetAuthTicket(out string STicket))
                    Utilities.SetSensitiveClipboard(STicket);

                return;
            }

            if (SelectedAccounts.Count < 1) return;

            List<string> Tickets = new List<string>();

            foreach (Account acc in SelectedAccounts)
            {
                if (acc.GetAuthTicket(out string Ticket))
                    Tickets.Add($"{acc.Username}:{Ticket}");
            }

            if (Tickets.Count > 0)
                Utilities.SetSensitiveClipboard(string.Join("\n", Tickets));
        }

        private void copyRbxplayerLinkToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedAccount == null) return;

            if (SelectedAccount.GetAuthTicket(out string Ticket))
            {
                bool HasJobId = string.IsNullOrEmpty(JobID.Text);
                double LaunchTime = Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds * 1000);

                Random r = new Random();
                Utilities.SetSensitiveClipboard(string.Format("<roblox-player://1/1+launchmode:play+gameinfo:{0}+launchtime:{4}+browsertrackerid:{5}+placelauncherurl:https://assetgame.roblox.com/game/PlaceLauncher.ashx?request=RequestGame{3}&placeId={1}{2}+robloxLocale:en_us+gameLocale:en_us>", Ticket, PlaceID.Text, HasJobId ? "" : ("&gameId=" + JobID.Text), HasJobId ? "" : "Job", LaunchTime, r.Next(100000, 130000).ToString() + r.Next(100000, 900000).ToString()));
            }
        }

        private void ArgumentsB_Click(object sender, EventArgs e)
        {
            if (afform != null)
                if (afform.Visible)
                    afform.HideForm();
                else
                    afform.ShowForm();
        }

        private void copySecurityTokenToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<string> Tokens = new List<string>();

            foreach (Account account in AccountsView.SelectedObjects)
                Tokens.Add(account.SecurityToken);

            Utilities.SetSensitiveClipboard(string.Join("\n", Tokens));
        }

        private void copyUsernameToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<string> Usernames = new List<string>();

            foreach (Account account in AccountsView.SelectedObjects)
                Usernames.Add(account.Username);

            Clipboard.SetText(string.Join("\n", Usernames));
        }

        private void copyPasswordToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<string> Passwords = new List<string>();

            foreach (Account account in AccountsView.SelectedObjects)
                Passwords.Add($"{account.Password}");

            Utilities.SetSensitiveClipboard(string.Join("\n", Passwords));
        }

        private void copyUserPassComboToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<string> Combos = new List<string>();

            foreach (Account account in AccountsView.SelectedObjects)
                Combos.Add($"{account.Username}:{account.Password}");

            Utilities.SetSensitiveClipboard(string.Join("\n", Combos));
        }

        private void copyUserIdToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<string> UserIds = new List<string>();

            foreach (Account account in AccountsView.SelectedObjects)
                UserIds.Add(account.UserID.ToString());

            Clipboard.SetText(string.Join("\n", UserIds));
        }

        private void PlaceID_TextChanged(object sender, EventArgs e)
        {
            if (PlaceTimer.Enabled) PlaceTimer.Stop();

            PlaceTimer.Start();
        }

        private async void PlaceTimer_Tick(object sender, EventArgs e)
        {
            if (EconClient == null) return;

            PlaceTimer.Stop();

            RestRequest request = new RestRequest($"v2/assets/{PlaceID.Text}/details", Method.Get);
            request.AddHeader("Accept", "application/json");
            RestResponse response = await EconClient.ExecuteAsync(request);

            if (response.IsSuccessful && response.StatusCode == HttpStatusCode.OK && response.Content.StartsWith("{") && response.Content.EndsWith("}"))
            {
                ProductInfo placeInfo = JsonConvert.DeserializeObject<ProductInfo>(response.Content);

                Utilities.InvokeIfRequired(this, () => CurrentPlace.Text = placeInfo.Name);
            }
        }

        private void moveToToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (AccountsView.SelectedObjects.Count == 0) return;

            string GroupName = ShowDialog("Group Name", "Move Account to Group", SelectedAccount != null ? SelectedAccount.Group : string.Empty);

            if (GroupName == "/UC") return; // User Cancelled

            MoveToGroup(SelectedList(), GroupName);
        }

        public void MoveToGroup(List<Account> Targets, string GroupName)
        {
            if (string.IsNullOrEmpty(GroupName)) GroupName = "Default";

            foreach (Account acc in Targets) acc.Group = GroupName;

            RefreshView();
            SaveAccounts();
        }

        private void copyGroupToolStripMenuItem_Click(object sender, EventArgs e) => Clipboard.SetText(SelectedAccount?.Group ?? "No Account Selected");

        private void copyAppLinkToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedAccount == null) return;

            if (SelectedAccount.GetAuthTicket(out string Ticket))
            {
                double LaunchTime = Math.Floor((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds * 1000);

                Random r = new Random();
                Utilities.SetSensitiveClipboard(string.Format("<roblox-player://1/1+launchmode:app+gameinfo:{0}+launchtime:{1}+browsertrackerid:{2}+robloxLocale:en_us+gameLocale:en_us>", Ticket, LaunchTime, r.Next(500000, 600000).ToString() + r.Next(10000, 90000).ToString()));
            }
        }

        private void JoinDiscord_Click(object sender, EventArgs e) => Process.Start("https://discord.gg/MsEH7smXY8");

        private void OpenBrowser_Click(object sender, EventArgs e)
        {
            foreach (Account account in AccountsView.SelectedObjects)
                _ = BrowserWindow.Launch(account);
        }

        private void customURLToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (Uri.TryCreate(ShowDialog("URL", "Open Browser"), UriKind.Absolute, out Uri Link))
                foreach (Account account in AccountsView.SelectedObjects)
                    _ = BrowserWindow.Launch(account, Link.ToString());
        }

        private void URLJSToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (!Utilities.YesNoPrompt("Warning", "Your accounts may be at risk using this feature", "Do not paste in javascript unless you know what it does, your account's cookies can easily be logged through javascript.\n\nPress Yes to continue", true)) return;

            if (Uri.TryCreate(ShowDialog("URL", "Open Browser"), UriKind.Absolute, out Uri Link))
            {
                string Script = ShowDialog("Javascript", "Open Browser", big: true);

                foreach (Account account in AccountsView.SelectedObjects)
                    _ = BrowserWindow.Launch(account, Link.ToString(), Script);
            }
        }

        // Waits up to 12 s for the page's join button, then presses it.
        private const string GroupJoinScript = "(function(){var t=Date.now(),i=setInterval(function(){var b=document.querySelector('#group-join-button');if(b){clearInterval(i);b.click()}else if(Date.now()-t>12000)clearInterval(i)},250)})()";

        private void joinGroupToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (Uri.TryCreate(ShowDialog("Group Link", "Open Browser"), UriKind.Absolute, out Uri Link))
            {
                foreach (Account account in AccountsView.SelectedObjects)
                    _ = BrowserWindow.Launch(account, Link.ToString(), GroupJoinScript);
            }
        }

        private void customURLJSToolStripMenuItem_Click(object sender, EventArgs e)
        {
            int Count = 1;

            if (ModifierKeys == Keys.Shift)
                int.TryParse(ShowDialog("Amount (Limited to 15)", "Launch Browser", "1"), out Count);

            if (Uri.TryCreate(ShowDialog("URL", "Launch Browser", "https://roblox.com/"), UriKind.Absolute, out Uri Link))
            {
                string Script = ShowDialog("Javascript", "Launch Browser", big: true);

                var Size = new System.Drawing.Size(550, 440);
                BrowserWindow.CreateGrid(Size);

                for (int i = 0; i < Math.Min(Count, 15); i++) {
                    _ = BrowserWindow.Launch(Url: Link.ToString(), Script: Script, Login: true, Size: Size, Index: i);
                }
            }
        }

        private void copyProfileToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<string> Profiles = new List<string>();

            foreach (Account account in AccountsView.SelectedObjects)
                Profiles.Add($"https://www.roblox.com/users/{account.UserID}/profile");

            Clipboard.SetText(string.Join("\n", Profiles));
        }

        private void viewFieldsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedAccount == null) return;

            FieldsForm.View(SelectedAccount);
        }

        private void SaveToAccount_Click(object sender, EventArgs e)
        {
            if (ModifierKeys == Keys.Shift)
            {
                List<Account> HasSaved = new List<Account>();

                foreach (Account account in AccountsList)
                    if (account.Fields.ContainsKey("SavedPlaceId") || account.Fields.ContainsKey("SavedJobId"))
                        HasSaved.Add(account);

                if (HasSaved.Count > 0 && Dialogs.Show($"Are you sure you want to remove {HasSaved.Count} saved Place Ids?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.OK)
                    foreach (Account account in HasSaved)
                    {
                        account.RemoveField("SavedPlaceId");
                        account.RemoveField("SavedJobId");
                    }
            }

            foreach (Account account in AccountsView.SelectedObjects)
            {
                if (string.IsNullOrEmpty(PlaceID.Text) && string.IsNullOrEmpty(JobID.Text))
                {
                    account.RemoveField("SavedPlaceId");
                    account.RemoveField("SavedJobId");

                    return;
                }

                string PlaceId = CurrentPlaceId;

                if (JobID.Text.Contains("privateServerLinkCode") && Regex.IsMatch(JobID.Text, @"\/games\/(\d+)\/"))
                    PlaceId = Regex.Match(CurrentJobId, @"\/games\/(\d+)\/").Groups[1].Value;

                account.SetField("SavedPlaceId", PlaceId);
                account.SetField("SavedJobId", JobID.Text);
            }
        }

        private void AccountsView_ModelCanDrop(object sender, ModelDropEventArgs e)
        {
            if (FilterActive) { e.Effect = DragDropEffects.None; e.InfoMessage = "Clear the search to reorder accounts"; return; } // drop indexes refer to the filtered view, not the saved order

            if (e.SourceModels[0] != null && e.SourceModels[0] is Account) e.Effect = DragDropEffects.Move;
        }

        private void AccountsView_ModelDropped(object sender, ModelDropEventArgs e)
        {
            if (FilterActive || e.TargetModel == null || e.SourceModels.Count == 0) return;

            Account droppedOn = e.TargetModel as Account;

            int Index = e.DropTargetIndex;

            for (int i = e.SourceModels.Count; i > 0; i--)
            {
                if (!(e.SourceModels[i - 1] is Account dragged)) continue;

                dragged.Group = droppedOn.Group;

                AccountsList.Remove(dragged);
                AccountsList.Insert(Index, dragged);
            }

            RefreshView(e.SourceModels[e.SourceModels.Count - 1]);
            SaveAccounts();
        }

        private void sortAlphabeticallyToolStripMenuItem_Click(object sender, EventArgs e)
        {
            DialogResult result = Dialogs.Show($"Are you sure you want to sort every account alphabetically?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (result == DialogResult.Yes)
            {
                AccountsList = AccountsList.OrderByDescending(x => x.Username.All(char.IsDigit)).ThenByDescending(x => x.Username.Any(char.IsLetter)).ThenBy(x => x.Username).ToList();

                AccountsView.SetObjects(AccountsList);
                AccountsView.BuildGroups();
            }
        }

        private async void quickLogInToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedAccount == null) return;

            if (!Utilities.YesNoPrompt("Quick Log In", "Only enter codes that you requested\nNever enter another user's code", $"Do you understand?", SaveIfNo: false))
                return;

            if (Clipboard.ContainsText() && Clipboard.GetText() is string ClipCode && ClipCode.Length == 6 && await SelectedAccount.QuickLogIn(ClipCode))
                return;

            string Code = ShowDialog("Code", "Quick Log In");

            if (Code.Length != 6) { Dialogs.Show("Quick Log In codes requires 6 characters", "Quick Log In", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }

            await SelectedAccount.QuickLogIn(Code);
        }

        private void toggleToolStripMenuItem_Click(object sender, EventArgs e)
        {
            AccountsView.ShowGroups = !AccountsView.ShowGroups;

            if (AccountsView.HeaderStyle != ColumnHeaderStyle.None) AccountsView.HeaderStyle = AccountsView.ShowGroups ? ColumnHeaderStyle.Nonclickable : ColumnHeaderStyle.Clickable;

            AccountsView.BuildGroups();
        }

        private void EditTheme_Click(object sender, EventArgs e)
        {
            if (ThemeForm != null && ThemeForm.Visible)
            {
                ThemeForm.Hide();
                return;
            }

            ThemeForm.Show();
        }

        private void LaunchNexus_Click(object sender, EventArgs e)
        {
            if (!EnableAccountControl()) return;

            if (ControlForm != null)
            {
                ControlForm.Top = Bottom;
                ControlForm.Left = Left;
                ControlForm.Show();
                ControlForm.BringToFront();
            }
            else
            {
                ControlForm = new AccountControl
                {
                    StartPosition = FormStartPosition.Manual,
                    Top = Bottom,
                    Left = Left
                };
                ControlForm.Show();
                ControlForm.ApplyTheme();
            }
        }

        // Shared by the classic Account Control button and the modern Settings screen: turning it on needs an explicit yes.
        public bool EnableAccountControl()
        {
            if (AccountControl.Get<bool>("Enabled")) return true;

            if (!Utilities.YesNoPrompt("Account Control", "Account Control needs a script executor running inside Roblox", "It runs a third-party script inside the Roblox client. Roblox treats that as a modified client and may ban the accounts you use it with.\n\nEnable Account Control anyway?", false)) return false;

            AccountControl.Set("Enabled", "true");
            IniSettings.Save("RAMSettings.ini");

            return true;
        }

        private async Task LaunchAccounts(List<Account> Accounts, long PlaceID, string JobID, bool FollowUser = false, bool VIPServer = false)
        {
            int Delay = General.Exists("AccountJoinDelay") ? General.Get<int>("AccountJoinDelay") : 8;

            bool AsyncJoin = General.Get<bool>("AsyncJoin");
            CancellationTokenSource Token = LauncherToken;

            foreach (Account account in Accounts)
            {
                if (Token.IsCancellationRequested) break;

                long PlaceId = PlaceID;
                string JobId = JobID;

                if (!FollowUser)
                {
                    if (!string.IsNullOrEmpty(account.GetField("SavedPlaceId")) && long.TryParse(account.GetField("SavedPlaceId"), out long PID)) PlaceId = PID;
                    if (!string.IsNullOrEmpty(account.GetField("SavedJobId"))) JobId = account.GetField("SavedJobId");
                }

                await account.JoinServer(PlaceId, JobId, FollowUser, VIPServer);

                if (AsyncJoin)
                {
                    while (!LaunchNext)
                        await Task.Delay(50);
                }
                else
                    await Task.Delay(Delay * 1000);

                LaunchNext = false;
            }

            LaunchNext = false;

            Token.Cancel();
            Token.Dispose();
        }

        public void NextAccount() => LaunchNext = true;
        public void CancelLaunching()
        {
            if (LauncherToken != null && !LauncherToken.IsCancellationRequested)
                LauncherToken.Cancel();
        }

        private void infoToolStripMenuItem1_Click(object sender, EventArgs e) =>
            Dialogs.Show("Roblox Account Manager created by ic3w0lf under the GNU GPLv3 license.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void groupsToolStripMenuItem_Click(object sender, EventArgs e) =>
            Dialogs.Show("Groups can be sorted by naming them a number then whatever you want.\nFor example: You can put Group Apple on top by naming it '001 Apple' or '1Apple'.\nThe numbers will be hidden from the name but will be correctly sorted depending on the number.\nAccounts can also be dragged into groups.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Information);

        private void DonateButton_Click(object sender, EventArgs e) =>
            Process.Start("https://ic3w0lf22.github.io/donate.html");

        private void ConfigButton_Click(object sender, EventArgs e)
        {
            SettingsForm ??= new SettingsForm();

            if (SettingsForm.Visible)
            {
                SettingsForm.WindowState = FormWindowState.Normal;
                SettingsForm.BringToFront();
            }
            else
                SettingsForm.Show();

            SettingsForm.StartPosition = FormStartPosition.Manual;
            SettingsForm.Top = HostForm.Top;
            SettingsForm.Left = HostForm.Right;
        }

        private void HistoryIcon_MouseHover(object sender, EventArgs e) => RGForm.ShowForm();

        private void ShuffleIcon_Click(object sender, EventArgs e)
        {
            ShuffleJobID = !ShuffleJobID;

            if (sender != null)
            {
                General.Set("ShuffleJobId", ShuffleJobID ? "true" : "false");
                IniSettings.Save("RAMSettings.ini");
            }

            if (ShuffleJobID)
                if (ThemeEditor.LightImages)
                    ShuffleIcon.ColorImage(87, 245, 102);
                else
                    ShuffleIcon.ColorImage(57, 152, 22);
            else
            {
                if (BackColor.GetBrightness() < 0.5)
                    ShuffleIcon.ColorImage(255, 255, 255);
                else
                    ShuffleIcon.ColorImage(0, 0, 0);
            }
        }

        private void ShowDetailsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (!Directory.Exists(Path.Combine(Environment.CurrentDirectory, "AccountDumps")))
                Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, "AccountDumps"));

            foreach (Account Account in AccountsView.SelectedObjects)
            {
                Task.Run(async () =>
                {
                    var UserInfo = await Account.GetUserInfo();
                    double AccountAge = -1;

                    if (DateTime.TryParse(UserInfo["created"].Value<string>(), out DateTime CreationTime))
                        AccountAge = (DateTime.UtcNow - CreationTime).TotalDays;

                    StringBuilder builder = new StringBuilder();

                    builder.AppendLine($"Username: {Account.Username}");
                    builder.AppendLine($"UserId: {Account.UserID}");
                    builder.AppendLine($"Robux: {await Account.GetRobux()}");
                    builder.AppendLine($"Account Age: {(AccountAge >= 0 ? $"{AccountAge:F1}" : "UNKNOWN")}");
                    builder.AppendLine($"Email Status: {await Account.GetEmailJSON()}");
                    builder.AppendLine($"User Info: {UserInfo}");
                    builder.AppendLine($"Other: {await Account.GetMobileInfo()}");
                    builder.AppendLine($"Fields: {JsonConvert.SerializeObject(Account.Fields)}");

                    string FileName = Path.Combine(Environment.CurrentDirectory, "AccountDumps", Account.Username + ".txt");

                    File.WriteAllText(FileName, builder.ToString());

                    Process.Start(FileName);
                });
            }
        }

        CancellationTokenSource PresenceCancellationToken;

        private void AccountsView_Scroll(object sender, ScrollEventArgs e)
        {
            PresenceCancellationToken?.Cancel();

            if (!General.Get<bool>("ShowPresence")) return;

            PresenceCancellationToken = new CancellationTokenSource();
            var Token = PresenceCancellationToken.Token;

            Task.Run(async () =>
            {
                await Task.Delay(3500); // Wait until the user has stopped scrolling before updating account presence

                if (Token.IsCancellationRequested)
                    return;

                AccountsView.InvokeIfRequired(async () => await UpdatePresence());
            }, PresenceCancellationToken.Token);
        }

        // Runs on the UI thread (it reads the list view) but only one update at a time; the request is awaited, not blocking.
        private async Task UpdatePresence()
        {
            if (!General.Get<bool>("ShowPresence") || DateTime.Now < PresenceNextAllowed) return;
            if (Interlocked.Exchange(ref PresenceRunning, 1) == 1) return;

            try
            {
                List<Account> VisibleAccounts = new List<Account>();

                var Bounds = AccountsView.ClientRectangle;
                int Padding = (int)(AccountsView.HeaderStyle == ColumnHeaderStyle.None ? 4f * Program.Scale : 20f * Program.Scale);

                for (int Y = Padding; Y < Bounds.Height - (Padding / 2); Y += (int)(6f * Program.Scale))
                {
                    var Item = AccountsView.GetItemAt(4, Y);

                    if (Item != null && AccountsView.GetModelObject(Item.Index) is Account account && !VisibleAccounts.Contains(account))
                        VisibleAccounts.Add(account);
                }

                if (VisibleAccounts.Count == 0) return;

                // One request covers every visible account.
                int Status = (int)await Presence.UpdatePresence(VisibleAccounts.Select(account => account.UserID).ToArray());

                if (Status == 429)
                {
                    PresenceBackoff = PresenceBackoff == TimeSpan.Zero ? TimeSpan.FromMinutes(2) : TimeSpan.FromTicks(Math.Min(PresenceBackoff.Ticks * 2, TimeSpan.FromMinutes(10).Ticks));
                    PresenceNextAllowed = DateTime.Now + PresenceBackoff;

                    Program.Logger.Warn($"Presence rate-limited by Roblox, pausing updates for {PresenceBackoff.TotalMinutes:0.#} min");
                    SetStatus($"Roblox is rate-limiting presence updates, pausing for {PresenceBackoff.TotalMinutes:0.#} min");
                }
                else if (Status >= 200 && Status < 300)
                    PresenceBackoff = TimeSpan.Zero;
            }
            catch (Exception x) { Program.Logger.Error($"Presence update failed: {x.Message}"); }
            finally { Volatile.Write(ref PresenceRunning, 0); }
        }

        // ---- Search, favorites, tags, session status, shortcuts ----

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, string lParam);

        private const int SearchRowHeight = 27;
        private const string NoAccountsMessage = "No accounts yet \u2014 click Add Account or drop a cookie here";
        private const string NoMatchesMessage = "No accounts match your search";

        private bool FilterActive => FavoritesOnlyOn || SearchBox.Text.Trim().Length > 0;
        private bool DarkList => ThemeEditor.AccountBackground.GetBrightness() < 0.5f;

        // The search row sits above the list: grow the window by its height (before Rescale, so it scales with everything else).
        private void MakeRoomForSearch()
        {
            ClientSize = new Size(ClientSize.Width, ClientSize.Height + SearchRowHeight);
            MinimumSize = new Size(MinimumSize.Width, MinimumSize.Height + SearchRowHeight);

            AccountsView.Top += SearchRowHeight;
            AccountsView.Height -= SearchRowHeight;
        }

        private void SetupListFeatures()
        {
            FavoriteColumn.AspectGetter = x => (x as Account)?.Favorite == true ? "\u2605" : "";
            TagsColumn.AspectGetter = x => string.Join(", ", (x as Account)?.Tags ?? new List<string>());
            SessionColumn.AspectGetter = x => (x as Account)?.SessionStatus ?? "Unknown";

            FavoriteColumn.Renderer = new CellColorRenderer(a => DarkList ? Color.FromArgb(255, 200, 60) : Color.FromArgb(200, 120, 0));
            SessionColumn.Renderer = new CellColorRenderer(SessionColor);
            AccountsView.CellToolTipGetter = (Column, x) => Column == SessionColumn && x is Account a ? SessionTip(a) : null;
            AccountsView.UseFiltering = true;
            AccountsView.EmptyListMsg = NoAccountsMessage;

            SearchBox.HandleCreated += (s, e) => SendMessage(SearchBox.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, "Search (Ctrl+F)");
            if (SearchBox.IsHandleCreated) SendMessage(SearchBox.Handle, 0x1501, (IntPtr)1, "Search (Ctrl+F)");

            SaveTooltip.SetToolTip(SearchBox, "Filter by username, alias, description, group or tag (Ctrl+F). Esc clears.");
            SaveTooltip.SetToolTip(FavoritesOnly, "Show only favorite accounts");
            SaveTooltip.SetToolTip(Add, "Log in with the browser to add an account (Ctrl+N)");
            SaveTooltip.SetToolTip(Remove, "Remove the selected account(s) (Del)");
            SaveTooltip.SetToolTip(JoinServer, "Launch the selected account(s) into the Place ID / Job ID (Enter in the list)");
            SaveTooltip.SetToolTip(SetAlias, "Set the alias of the selected account(s)");
            SaveTooltip.SetToolTip(SetDescription, "Set the description of the selected account(s)");
            SaveTooltip.SetToolTip(BrowserButton, "Open account utilities for the selected account");
            SaveTooltip.SetToolTip(OpenBrowser, "Open a browser logged in as the selected account(s)");
            SaveTooltip.SetToolTip(ArgumentsB, "Edit launch arguments");
            SaveTooltip.SetToolTip(JoinDiscord, "Open the Discord invite");
            SaveTooltip.SetToolTip(EditTheme, "Open the theme editor");
            SaveTooltip.SetToolTip(LaunchNexus, "Open Account Control");
            SaveTooltip.SetToolTip(ConfigButton, "Open settings");
            SaveTooltip.SetToolTip(DonateButton, "Open the donation page");
            SaveTooltip.SetToolTip(HideUsernamesCheckbox, "Hide usernames in the list");
        }

        private static string SessionTip(Account a)
        {
            string When = a.SessionCheckedAt is DateTime T ? $"last checked {T:g}" : "not checked yet";

            return a.SessionStatus == Account.SessionValid ? $"Roblox accepted the saved session ({When})"
                 : a.SessionStatus == Account.SessionExpired ? $"Roblox rejected the saved session, log in again ({When})"
                 : "Session not checked yet. Press F5 to check the selected accounts";
        }

        private Color SessionColor(Account a) => DarkList
            ? (a.SessionStatus == Account.SessionValid ? Color.FromArgb(90, 200, 110) : a.SessionStatus == Account.SessionExpired ? Color.FromArgb(240, 100, 100) : Color.FromArgb(150, 150, 150))
            : (a.SessionStatus == Account.SessionValid ? Color.FromArgb(20, 130, 50) : a.SessionStatus == Account.SessionExpired ? Color.FromArgb(190, 30, 30) : Color.FromArgb(110, 110, 110));

        private static bool Has(string Text, string Query) => Text != null && Text.IndexOf(Query, StringComparison.OrdinalIgnoreCase) >= 0;

        // View-only: the filter hides rows, AccountsList (saving, presence, refresh) is untouched.
        private void UpdateFilter()
        {
            string Query = SearchBox.Text.Trim();

            AccountsView.ModelFilter = !FilterActive ? null : new ModelFilter(x => x is Account a
                && (!FavoritesOnlyOn || a.Favorite)
                && (Query.Length == 0 || (!HideUsernamesCheckbox.Checked && Has(a.Username, Query)) || Has(a.Alias, Query) || Has(a.Description, Query) || Has(a.Group, Query) || (a.Tags != null && a.Tags.Any(t => Has(t, Query)))));

            AccountsView.EmptyListMsg = FilterActive && AccountsList.Count > 0 ? NoMatchesMessage : NoAccountsMessage;
            RefreshView(); // BuildList + BuildGroups: the list alone loses its groups after a filter change
        }

        private void ClearFilter()
        {
            FavoritesOnlyOn = false;
            SearchBox.Text = string.Empty; // TextChanged updates the filter
            UpdateFilter();
            UpdateFavoritesOnlyButton();
        }

        private void SearchBox_TextChanged(object sender, EventArgs e) => UpdateFilter();

        private void FavoritesOnly_Click(object sender, EventArgs e)
        {
            FavoritesOnlyOn = !FavoritesOnlyOn;
            UpdateFilter();
            UpdateFavoritesOnlyButton();
        }

        private void UpdateFavoritesOnlyButton()
        {
            if (FavoritesOnlyOn)
            {
                FavoritesOnly.BackColor = Color.FromArgb(255, 200, 60);
                FavoritesOnly.ForeColor = Color.Black;
                FavoritesOnly.FlatAppearance.BorderColor = Color.FromArgb(200, 120, 0);
            }
            else
            {
                FavoritesOnly.BackColor = ThemeEditor.ButtonsBackground;
                FavoritesOnly.ForeColor = ThemeEditor.ButtonsForeground;
                FavoritesOnly.FlatAppearance.BorderColor = ThemeEditor.ButtonsBorder;
            }
        }

        private List<Account> SelectedList() => AccountsView.SelectedObjects.OfType<Account>().ToList();

        private void ToggleFavorite()
        {
            List<Account> Selected = SelectedList();

            if (Selected.Count == 0) return;

            SetFavorite(Selected, !Selected.All(a => a.Favorite)); // mixed selection favorites everything, a fully favorite one un-favorites
        }

        public void SetFavorite(List<Account> Targets, bool Value)
        {
            foreach (Account a in Targets) a.Favorite = Value;

            RefreshView();
            SaveAccounts();
        }

        private void favoriteToolStripMenuItem_Click(object sender, EventArgs e) => ToggleFavorite();

        private void editTagsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<Account> Selected = SelectedList();

            if (Selected.Count == 0) return;

            string Caption = Selected.Count == 1 ? "Edit Tags" : $"Edit Tags (replaces the tags of all {Selected.Count} accounts)";
            string Input = ShowDialog("Comma-separated tags:", Caption, Selected.Count == 1 ? string.Join(", ", Selected[0].Tags ?? new List<string>()) : string.Empty);

            if (Input == "/UC") return; // User Cancelled

            SetTags(Selected, Input.Split(','));
        }

        // Replaces the tags of every target: trimmed, empty ones dropped, case-insensitive duplicates merged. A tag other accounts already have keeps their spelling.
        public void SetTags(List<Account> Targets, IEnumerable<string> NewTags)
        {
            Dictionary<string, string> Known = AccountsList.Except(Targets).SelectMany(a => a.Tags ?? new List<string>()).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.GroupBy(t => t).OrderByDescending(s => s.Count()).First().Key, StringComparer.OrdinalIgnoreCase);
            List<string> Tags = NewTags.Select(t => t.Trim()).Where(t => t.Length > 0).Select(t => Known.TryGetValue(t, out string Spelling) ? Spelling : t).GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

            foreach (Account a in Targets) a.Tags = new List<string>(Tags);

            RefreshView();
            SaveAccounts();
        }

        private void checkSessionsToolStripMenuItem_Click(object sender, EventArgs e) => _ = CheckSessions();

        public void SetPeriodicSessionCheck(bool On)
        {
            General.Set("PeriodicSessionCheck", On ? "true" : "false");
            IniSettings.Save("RAMSettings.ini");
            SessionCheckTimer.Enabled = On;
        }

        private Task CheckSessions()
        {
            List<Account> Targets = SelectedList();

            if (Targets.Count == 0) { SetStatus("Select the accounts to check first"); return Task.CompletedTask; }

            return CheckSessions(Targets);
        }

        // Sequential on purpose (Roblox rate-limits), never refreshes or signs out, and a second request while one runs is ignored.
        private async Task CheckSessions(List<Account> Targets)
        {
            if (Interlocked.Exchange(ref SessionCheckRunning, 1) == 1) return;

            int Done = 0, Valid = 0, Expired = 0, Unknown = 0;

            try
            {
                foreach (Account a in Targets)
                {
                    SetStatus($"Checking sessions {Done + 1}/{Targets.Count}");

                    int Status = await a.CheckSessionAsync();

                    Done++;

                    if (a.SessionStatus == Account.SessionValid && Status == 200) Valid++;
                    else if (Status == 401) Expired++;
                    else Unknown++;

                    ActivityLog.Write("session-check", a, Status == 200 && a.SessionStatus == Account.SessionValid ? "valid" : Status == 401 ? "expired" : $"unknown (http {Status})");

                    if (Status == 429) { SetStatus($"Roblox is rate-limiting, stopped after {Done}/{Targets.Count}. Try again in a few minutes"); return; }

                    if (Done < Targets.Count) await Task.Delay(400);
                }

                SetStatus($"Checked {Done}: {Valid} valid, {Expired} expired" + (Unknown > 0 ? $", {Unknown} unknown (could not reach Roblox)" : ""));
            }
            catch (Exception x) { Program.Logger.Error($"Session check failed: {x.Message}"); SetStatus("Session check failed, see the log"); }
            finally
            {
                SaveAccounts();
                Volatile.Write(ref SessionCheckRunning, 0);
            }
        }

        public static void NotifySessionExpired(Account a)
        {
            ActivityLog.Write("session-expired", a);

            lock (ExpiryNotified)
                if (!ExpiryNotified.Add(a.UserID)) return;

            Webhook.Event(WebhookLogic.Expired, a, "session expired, log in again");

            bool Hide = false;

            Instance?.InvokeIfRequired(() => Hide = Instance.HideUsernamesCheckbox.Checked);

            SetStatus($"{(!string.IsNullOrEmpty(a.Alias) ? a.Alias : Hide ? "An account" : a.Username)}'s session expired \u2014 log in again");
        }

        private void ShowExpiredSummary()
        {
            int N = AccountsList.Count(a => a.SessionStatus == Account.SessionExpired);

            if (N > 0) SetStatus($"{Utilities.Count(N, "account")} {(N == 1 ? "needs" : "need")} a new login");
        }

        // ---- Backup / restore ----

        private static string PromptPassword(string Title, bool Confirm)
        {
            using (Form F = new Form { Text = Title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen, Width = 340, Height = Confirm ? 185 : 135 })
            {
                TextBox P1 = new TextBox { Left = 15, Top = 28, Width = 295, UseSystemPasswordChar = true };
                TextBox P2 = new TextBox { Left = 15, Top = 72, Width = 295, UseSystemPasswordChar = true };
                Button Ok = new Button { Text = "OK", Left = 15, Top = Confirm ? 105 : 62, Width = 100 };

                F.Controls.Add(new Label { Left = 15, Top = 10, AutoSize = true, Text = Confirm ? "Backup password (at least 8 characters):" : "Backup password:" });
                F.Controls.Add(P1);

                if (Confirm)
                {
                    F.Controls.Add(new Label { Left = 15, Top = 55, AutoSize = true, Text = "Repeat the password:" });
                    F.Controls.Add(P2);
                }

                F.Controls.Add(Ok);
                F.AcceptButton = Ok;

                Ok.Click += (s, e) =>
                {
                    if (Confirm && P1.Text.Length < 8) { Dialogs.Show(F, "The password must be at least 8 characters.", Title, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                    if (Confirm && P1.Text != P2.Text) { Dialogs.Show(F, "The two passwords don't match.", Title, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                    if (P1.Text.Length == 0) return;

                    F.DialogResult = DialogResult.OK;
                };

                F.Rescale();

                return F.ShowDialog() == DialogResult.OK ? P1.Text : null;
            }
        }

        public async void BackUpAccounts()
        {
            if (AccountsList.Count == 0) { Dialogs.Show("There are no accounts to back up.", "Back Up Accounts", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }

            List<Account> Chosen = AccountsList.ToList();
            List<Account> Selected = SelectedList();

            if (Selected.Count > 0)
            {
                DialogResult Which = Dialogs.Show($"Back up only the {Selected.Count} selected account(s)?\n\nYes = selected accounts only\nNo = all {AccountsList.Count} accounts", "Back Up Accounts", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

                if (Which == DialogResult.Cancel) return;
                if (Which == DialogResult.Yes) Chosen = Selected;
            }

            string Password = PromptPassword("Back Up Accounts", true);

            if (Password == null) return;

            if (Dialogs.Show("This file contains your login sessions. Anyone with the file and password can use these accounts. Keep it private.", "Back Up Accounts", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            string Error = (await SaveBackup(Chosen, Password)).Error;

            if (Error != null) Dialogs.Show($"The backup could not be written: {Error}", "Back Up Accounts", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        // Shared by the classic Settings button and the modern UI: asks for the file, encrypts, writes. Saved is false when the file dialog was cancelled or it failed.
        public async Task<(bool Saved, string Error)> SaveBackup(List<Account> Chosen, string Password)
        {
            using (SaveFileDialog Dialog = new SaveFileDialog { Filter = "Account backup (*.rambak)|*.rambak", DefaultExt = "rambak", FileName = $"RAM-backup-{DateTime.Now:yyyyMMdd}.rambak", OverwritePrompt = true })
            {
                if (Dialog.ShowDialog() != DialogResult.OK) return (false, null);

                try
                {
                    SetStatus("Encrypting backup...");
                    await Task.Run(() => AccountBackup.Write(Dialog.FileName, Chosen, Password));
                }
                catch (Exception x)
                {
                    Program.Logger.Error($"Backup failed: {x.Message}");
                    Webhook.Event(WebhookLogic.Backup, null, "Backup failed.");

                    return (false, x.Message);
                }
            }

            ActivityLog.Write("backup-created", null, 0, Utilities.Count(Chosen.Count, "account"));
            Webhook.Event(WebhookLogic.Backup, null, $"Backup finished: {Utilities.Count(Chosen.Count, "account")}.");
            SetStatus($"Backed up {Utilities.Count(Chosen.Count, "account")}");

            return (true, null);
        }

        public async void RestoreBackup()
        {
            string Path;

            using (OpenFileDialog Dialog = new OpenFileDialog { Filter = "Account backup (*.rambak)|*.rambak|All files (*.*)|*.*", Title = "Restore Backup" })
            {
                if (Dialog.ShowDialog() != DialogResult.OK) return;

                Path = Dialog.FileName;
            }

            string Password = PromptPassword("Restore Backup", false);

            if (Password == null) return;

            RestoreResult Result = await RestoreFromFile(Path, Password, RestorePolicy.Ask);

            if (Result.Error != null) Dialogs.Show(Result.Error, "Restore Backup", MessageBoxButtons.OK, Result.Info ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        public enum RestorePolicy { Ask, Replace, Skip }

        public class RestoreResult { public bool Cancelled, Info; public string Error; public int Added, Replaced, Skipped; }

        // Shared by the classic Settings button and the modern UI. Ask prompts once about accounts that are already saved; Replace / Skip decide up front.
        public async Task<RestoreResult> RestoreFromFile(string Path, string Password, RestorePolicy Policy)
        {
            List<Account> Backup;

            SuppressSave = true;

            try
            {
                SetStatus("Decrypting backup...");
                Backup = await Task.Run(() => AccountBackup.Read(Path, Password));
            }
            catch (AccountBackup.BackupException x) { return new RestoreResult { Error = x.Message }; }
            catch (Exception x) { Program.Logger.Error($"Restore failed: {x.Message}"); return new RestoreResult { Error = "The backup could not be read." }; }
            finally { SuppressSave = false; }

            if (Backup.Count == 0) return new RestoreResult { Error = "The backup contains no accounts.", Info = true };

            // Merge on the UI thread, no network. Existing accounts are never removed.
            int Duplicates = Backup.Count(b => AccountsList.Any(a => a.UserID == b.UserID));
            bool Replace = Policy == RestorePolicy.Replace;

            if (Duplicates > 0 && Policy == RestorePolicy.Ask)
            {
                DialogResult Choice = Dialogs.Show($"{Duplicates} of the {Utilities.Count(Backup.Count, "account")} in this backup {(Duplicates == 1 ? "is" : "are")} already saved.\n\nYes = Replace all of them with the backup's version\nNo = Skip all of them (keep what you have)\nCancel = stop, nothing changes", "Restore Backup", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

                if (Choice == DialogResult.Cancel) return new RestoreResult { Cancelled = true };

                Replace = Choice == DialogResult.Yes;
            }

            int Added = 0, Replaced = 0, Skipped = 0;
            HashSet<long> Seen = new HashSet<long>();

            foreach (Account b in Backup)
            {
                if (!Seen.Add(b.UserID)) { Skipped++; continue; }

                b.Valid = true;

                int Index = AccountsList.FindIndex(a => a.UserID == b.UserID);

                if (Index < 0) { AccountsList.Add(b); Added++; }
                else if (Replace) { AccountsList[Index] = b; Replaced++; }
                else Skipped++;
            }

            if (Added > 0) ClearFilter(); // restored accounts must not be hidden by a leftover search

            RefreshView();
            SaveAccounts(true);

            ActivityLog.Write("backup-restored", null, 0, $"added {Added}, replaced {Replaced}, skipped {Skipped}");
            SetStatus($"Restored {Added}, replaced {Replaced}, skipped {Skipped}");

            return new RestoreResult { Added = Added, Replaced = Replaced, Skipped = Skipped };
        }

        // Shortcuts never fire while text is being typed (a text box or a list cell editor has focus), except Ctrl+F/Esc which are about the search box itself.
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (PasswordPanel.Visible || !ContainsFocus) return base.ProcessCmdKey(ref msg, keyData);

            bool Editing = AccountsView.IsCellEditing;
            bool InTextBox = ActiveControl is TextBoxBase || Editing;
            bool ListFocused = AccountsView.ContainsFocus && !Editing;

            switch (keyData)
            {
                case Keys.Control | Keys.F:
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                    return true;

                case Keys.Escape when SearchBox.Focused && SearchBox.TextLength > 0:
                    SearchBox.Clear();
                    return true;

                case Keys.Control | Keys.D when !InTextBox:
                    ToggleFavorite();
                    return true;

                case Keys.F5 when !InTextBox:
                    _ = CheckSessions();
                    return true;

                case Keys.Control | Keys.N when !InTextBox:
                    if (Add.Enabled) Add.PerformClick();
                    return true;

                case Keys.Control | Keys.I when !InTextBox:
                    byCookieToolStripMenuItem_Click(this, EventArgs.Empty);
                    return true;

                case Keys.Delete when ListFocused && AccountsView.SelectedObjects.Count > 0:
                    Remove.PerformClick(); // same confirmation as the button
                    return true;

                case Keys.Enter when ListFocused && AccountsView.SelectedObjects.Count > 0:
                    JoinServer.PerformClick();
                    return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void JobID_Click( object sender, EventArgs e )
        {
            JobID.SelectAll(); // Allows quick replacing of the JobID with a click and ctrl-v.
        }

        private void PlaceID_Click( object sender, EventArgs e )
        {
            PlaceID.SelectAll(); // Allows quick replacing of the PlaceID with a click and ctrl-v.
        }
    }
}