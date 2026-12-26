using RBX_Alt_Manager.Forms;
using Microsoft.Win32;
using RBX_Alt_Manager.Classes;
using Sodium;
using System.Security.Cryptography;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager
{
    // The parts of AccountManager that exist for the HTML window (ModernShell): showing/hiding the two windows and the helpers the bridge calls.
    // AccountManager always stays the main form and the owner of all state; when the modern window is up it is only hidden.
    public partial class AccountManager
    {
        public const string WebViewMissingMessage = "Modern UI needs the Microsoft WebView2 Runtime — using the classic window.";

        private ModernShell Shell;
        public DashboardWindow Dashboard { get; private set; }
        private bool ModernWanted;
        private bool ModernStarting;
        private bool ClassicParked; // the classic window is parked off-screen until we know whether the HTML window works

        // What the modern window must finish before the app proper starts (the classic panel is not shown meanwhile):
        // Unlock = password-locked data, Setup = first run, the encryption choice. While a gate is up the bridge refuses everything but that step and the
        // window buttons, sends the page nothing, and background work waits, so no account data reaches the page.
        public enum GateKind { None, Unlock, Setup }

        public GateKind Gate { get; private set; }

        // The gate is passed: the page now shows the normal UI, and the startup work that waited can run (after the page has its answer, so any dialog it opens appears over the normal UI).
        public void GateDone()
        {
            Gate = GateKind.None;

            BeginInvoke((Action)RunStartupTasks);
        }

        private int UnlockFailures;
        private DateTime NextUnlockAt;

        public static event Action AccountsChanged;
        public static event Action<string> StatusChanged;

        // The server list / Utilities form owns the Watcher controls and timers; the modern page drives them through it.
        public ServerList Servers => ServerListForm;

        // The window the secondary classic forms (server list, settings) line up next to.
        public Form HostForm => Shell != null && Shell.Visible ? (Form)Shell : this;

        public bool ModernShown => Shell != null && Shell.Visible;

        // The modern window when it is up and usable, else null (Dialogs.cs then falls back to classic message boxes).
        public ModernShell ModernHost => Shell != null && Shell.Ready && Shell.Visible && !Shell.IsDisposed ? Shell : null;

        // The avatar change found assets that can't be worn: lists them in the modern window. False when the classic MissingAssets window must be used.
        public bool ShowMissingAssetsModern(Account Target, long[] AssetIds)
        {
            ModernShell Host = ModernHost;

            if (Host == null || !Host.PageReady) return false;

            Host.PostEvent("missingAssets", new { userId = Target.UserID, assetIds = AssetIds.Take(100).ToArray() });

            return true;
        }

        // Safe from any thread; subscribers run on the UI thread.
        public static void NotifyAccountsChanged()
        {
            AccountManager I = Instance;

            if (I == null || !I.IsHandleCreated || AccountsChanged == null) return;

            try { I.BeginInvoke((Action)(() => AccountsChanged?.Invoke())); }
            catch (InvalidOperationException) { } // closing
        }

        // Called at the end of the constructor: with the modern window on, the classic one starts parked off-screen so it never flashes.
        private void PrepareModern()
        {
            ModernWanted = General.Get<bool>("ModernUI");

            if (!ModernWanted) return;

            ClassicParked = true;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
        }

        private bool ShownDone;

        private void StartModern()
        {
            ShownDone = true;

            if (!ModernWanted) return;

            if (PasswordPanel.Visible) ShowClassic(); // the classic unlock panel; the modern window opens once it is unlocked
            else _ = EnterModernAsync(); // also when locked: the modern window then shows its own unlock screen
        }

        private void OnPasswordPanelChanged()
        {
            if (!ModernWanted || !ShownDone) return;

            if (PasswordPanel.Visible)
            {
                Dashboard?.Quit();

                if (Shell != null && Shell.Visible) Shell.Hide();

                ShowClassic();
            }
            else _ = EnterModernAsync();
        }

        private async Task EnterModernAsync()
        {
            if (ModernStarting) return;

            ModernStarting = true;

            try
            {
                if (Shell == null)
                {
                    if (ModernShell.RuntimeVersion() == null) { FallBackToClassic("WebView2 runtime not found"); return; }

                    Shell = new ModernShell(Gate == GateKind.Unlock ? new Size(420, 520) : Gate == GateKind.Setup ? SetupSize : Size.Empty);
                    Shell.Show();

                    if (!await Shell.InitializeAsync())
                    {
                        Shell.Quit();
                        Shell = null;

                        FallBackToClassic("WebView2 failed to initialize");

                        return;
                    }
                }

                Shell.Show();
                Shell.Activate();

                ClassicParked = false;
                Hide(); // stays the main form, just not visible

                if (Gate != GateKind.None) _ = WatchGatePageAsync();
            }
            finally { ModernStarting = false; }
        }

        private void FallBackToClassic(string Reason)
        {
            Program.Logger.Warn($"Modern UI unavailable ({Reason}); using the classic window.");

            ModernWanted = false; // for this run only, the setting stays as the user left it

            GateKind Was = Gate;

            Gate = GateKind.None;

            if (Was == GateKind.Unlock) ShowClassicUnlock(); // never lock the user out: the classic panel takes over
            else if (Was == GateKind.Setup) ResetEncryption();

            ShowClassic();
            SetStatus(WebViewMissingMessage);

            if (Was != GateKind.None) RunStartupTasks(); // the classic flow runs these while its panel is up
        }

        // The startup work (see RunStartupTasks) once the modern window shows dialogs in-page; at most 15 s, then it goes ahead (classic boxes) rather than never.
        private async Task RunStartupWhenReadyAsync()
        {
            for (int i = 0; i < 30 && ModernWanted && Shell?.PageReady != true; i++) await Task.Delay(500);

            RunStartupTasks();
        }

        // For prompts raised on a worker thread at startup: waits until the modern window can show them in-page (and no unlock / setup screen is up).
        // Gives up after 30 s without the window, so the prompt falls back to the classic box instead of never appearing.
        private void WaitForModernReady()
        {
            for (int Waited = 0; ModernWanted && IsHandleCreated;)
            {
                bool Ready = false, Gated = false;

                try { Invoke((Action)(() => { Gated = Gate != GateKind.None; Ready = !Gated && ModernHost?.PageReady == true; })); }
                catch (Exception) { return; } // closing

                if (Ready || (!Gated && ++Waited >= 60)) return;

                System.Threading.Thread.Sleep(500);
            }
        }

        // The "Dashboard" button: opens the Game Dashboard, or brings it back. Not behind a gate.
        public async Task OpenDashboard()
        {
            if (Gate != GateKind.None || Shell == null) return;

            if (Dashboard != null) { Dashboard.BringBack(); return; }

            DashboardWindow Window = Dashboard = new DashboardWindow(Shell);

            Window.FormClosed += (s, e) => { if (Dashboard == Window) Dashboard = null; };
            Window.Show();

            if (await Window.InitializeAsync() || Window.IsDisposed) return;

            Window.Quit();
            Dialogs.Error("The Game Dashboard could not open. See the log for details.");
        }

        private static readonly Size SetupSize = new Size(440, 660);

        // Gated and the page never came up (or died): drop the modern window and use the classic panel.
        private async Task WatchGatePageAsync()
        {
            DateTime LastSeen = DateTime.UtcNow;

            while (Gate != GateKind.None)
            {
                await Task.Delay(1000);

                if (Gate == GateKind.None) return;

                if (Shell != null && Shell.PageReady) { LastSeen = DateTime.UtcNow; continue; }

                if ((DateTime.UtcNow - LastSeen).TotalSeconds < 15) continue;

                Shell?.Quit();
                Shell = null;
                ClassicParked = true; // so ShowClassic puts the window back on screen
                FallBackToClassic("the unlock / setup page did not load");

                return;
            }
        }

        // The modern unlock screen's attempt. Same hash, length rule and LoadAccounts(Hash) as the classic Unlock button. Returns an error text, or null once unlocked.
        // The password is only read here: never logged, stored or sent back. After a failure the answer is held back (0.5 s, 1 s, 2 s, 4 s, then 5 s) and tries in
        // that window are refused; the count lives in memory only.
        public async Task<string> UnlockFromModernAsync(string Password)
        {
            if (Gate != GateKind.Unlock) return "Already unlocked.";

            if (DateTime.UtcNow < NextUnlockAt) return "Wait a moment before trying again.";

            try
            {
                LoadAccounts(PasswordToHash(Password));
            }
            catch (Exception x)
            {
                Program.Logger.Warn($"Modern unlock failed ({x.GetType().Name})"); // never the message or the password

                int Delay = Math.Min(5000, 500 << Math.Min(UnlockFailures++, 4));

                NextUnlockAt = DateTime.UtcNow.AddMilliseconds(Delay);

                await Task.Delay(Delay);

                return "Wrong password";
            }

            UnlockFailures = 0;
            GateDone();

            return null;
        }

        private void ShowClassic()
        {
            if (ClassicParked)
            {
                ClassicParked = false;
                ShowInTaskbar = true;
                CenterToScreen();
            }

            Show();
            Activate();
        }

        // ---- helpers for ModernBridge ----

        public bool HideUsernamesOn => HideUsernamesCheckbox.Checked;

        public string PlaceText { get => PlaceID.Text; set { if (PlaceID.Text != value) PlaceID.Text = value; } }

        public string FollowUserText { get => UserID.Text; set => UserID.Text = value; }

        public Task CheckSessionsFor(List<Account> Targets) => CheckSessions(Targets);

        public void SetHideUsernames(bool On)
        {
            HideUsernamesCheckbox.Checked = On; // its handler records the setting and re-filters
            IniSettings.Save("RAMSettings.ini");
            NotifyAccountsChanged();
        }

        // "windows" (locked to this Windows account), "password" or "none".
        public string EncryptionMode =>
            !PasswordHash.IsEmpty ? "password" : File.Exists(Path.Combine(Environment.CurrentDirectory, "NoEncryption.IUnderstandTheRisks.iautamor")) ? "none" : "windows";

        // Auto cookie refresh signs the account out of other devices, so turning it on asks first (same wording as the startup confirmation).
        public bool SetAutoCookieRefresh(bool On)
        {
            if (On && !Utilities.YesNoPrompt("Roblox Account Manager", "Turn on automatic cookie refresh?", "To renew its cookie, this signs the account out of all other devices when it has not been used for 20+ days.", false)) return false;

            General.Set("AutoCookieRefresh", On ? "true" : "false");
            General.Set("AutoCookieRefreshConfirmed", "true");
            IniSettings.Save("RAMSettings.ini");

            if (AutoCookieRefresh != null) AutoCookieRefresh.Enabled = On;

            return true;
        }

        public void SetMultiRoblox(bool On)
        {
            General.Set("EnableMultiRbx", On ? "true" : "false");
            IniSettings.Save("RAMSettings.ini");

            UpdateMultiRoblox(); // the page shows Active / Waiting for Roblox to close
        }

        public void SetAccountControlEnabled(bool On)
        {
            AccountControl.Set("Enabled", On ? "true" : "false");
            IniSettings.Save("RAMSettings.ini");
        }

        // The modern encryption dialog: same crypto and storage as the classic password panel (CryptoHash, DPAPI-wrapped PasswordHash, SaveAccounts).
        // Returns a message for the user, or null once the change is saved. Passwords are only read here and never returned or logged.
        public string ChangeEncryption(string Mode, string Current, string Password, string Confirm)
        {
            if (PasswordPanel.Visible || Gate == GateKind.Unlock) return "Unlock your accounts first."; // (at Setup there is nothing to unlock: this is the first choice)

            ReadOnlyMemory<byte> Before = PasswordHash;

            if (!Before.IsEmpty) // locked with a password now: prove it first, like the classic panel does
            {
                if (Current.Length < 4) return "Enter your current password.";

                if (!ProtectedData.Unprotect(Before.ToArray(), Array.Empty<byte>(), DataProtectionScope.CurrentUser).SequenceEqual(CryptoHash.Hash(Current))) return "That is not your current password.";
            }

            if (Mode == "password")
            {
                if (Password.Length < MinNewPasswordLength) return "Your password must contain 8 or more characters.";
                if (Password != Confirm) return "The two passwords don't match.";
            }

            try
            {
                PasswordHash = Mode == "password"
                    ? new ReadOnlyMemory<byte>(ProtectedData.Protect(CryptoHash.Hash(Password), Array.Empty<byte>(), DataProtectionScope.CurrentUser))
                    : Array.Empty<byte>();

                SaveAccounts(true, true);
            }
            catch
            {
                PasswordHash = Before; // the file is written last and atomically, so it still matches the old hash

                throw;
            }

            return null;
        }

        // ---- settings shared by the classic SettingsForm and the modern Settings page ----

        private const string StartupKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        // True when RAM is in the Windows Run key; also repairs the stored path when the exe was moved.
        public static bool GetRunOnStartup()
        {
            try
            {
                using (RegistryKey Key = Registry.CurrentUser.OpenSubKey(StartupKeyPath, true))
                {
                    if (!(Key?.GetValue(Application.ProductName) is string Existing)) return false;

                    if (Existing != Application.ExecutablePath) Key.SetValue(Application.ProductName, Application.ExecutablePath);

                    return true;
                }
            }
            catch { return false; }
        }

        public static void SetRunOnStartup(bool On)
        {
            using (RegistryKey Key = Registry.CurrentUser.OpenSubKey(StartupKeyPath, true))
            {
                if (On) Key?.SetValue(Application.ProductName, Application.ExecutablePath);
                else Key?.DeleteValue(Application.ProductName, false);
            }
        }

        // True when a custom ClientAppSettings file is configured and still on disk.
        public static bool HasCustomClientSettings() => General.Exists("CustomClientSettings") && File.Exists(General.Get<string>("CustomClientSettings"));

        // Copies a user-picked JSON file next to the app and points the setting at it. Returns an error text, or null on success.
        public static string SetCustomClientSettings(string Source)
        {
            try
            {
                if (!File.Exists(Source) || new FileInfo(Source).Length > 1000000 || !File.ReadAllText(Source).TryParseJson<object>(out _)) return "Invalid file selected, make sure it contains valid JSON";

                string FileName = Path.Combine(Environment.CurrentDirectory, "CustomClientAppSettings.json");

                File.Copy(Source, FileName, true);
                General.Set("CustomClientSettings", FileName);
                IniSettings.Save("RAMSettings.ini");

                return null;
            }
            catch (Exception x) { return "The file could not be read: " + x.Message; }
        }

        public static void ClearCustomClientSettings()
        {
            General.RemoveProperty("CustomClientSettings");
            IniSettings.Save("RAMSettings.ini");
        }

        // Copies this exe to "Auto Update.exe" and starts it with -update, then exits (the classic "Force Update" button).
        public static void ForceUpdate()
        {
            if (!Utilities.YesNoPrompt("Auto Update", "Are you sure you want to update?", "", false)) return;

            string AFN = Path.Combine(Directory.GetCurrentDirectory(), "Auto Update.exe");
            File.WriteAllBytes(AFN, File.ReadAllBytes(Application.ExecutablePath));
            Process.Start(AFN, "-update");
            Environment.Exit(1);
        }

        // Launch priority (0-10, higher launches first). Callers validate the range.
        public void SetPriority(List<Account> Targets, int Value)
        {
            foreach (Account a in Targets) a.Priority = Value;

            SaveAccounts();
            RefreshView();
        }

        // Replaces all of one account's custom fields. Callers validate names and lengths.
        public void SetCustomFields(Account Target, Dictionary<string, string> Fields)
        {
            Target.CustomFields = Fields;

            SaveAccounts();
            RefreshView();
        }

        // The recent places list for the launch panel; the list is filled on a background thread, so copy defensively.
        public List<(long PlaceId, string Name)> RecentPlaces()
        {
            try
            {
                return (RecentGames ?? new List<Game>()).ToArray().Where(g => g?.Details != null && g.Details.placeId > 0)
                    .Reverse().Select(g => (g.Details.placeId, g.Details.filteredName ?? g.Details.name ?? string.Empty)).ToList();
            }
            catch { return new List<(long, string)>(); }
        }
    }
}
