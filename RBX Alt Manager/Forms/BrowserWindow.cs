using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    // The browser the manager opens on WebView2 (the Edge runtime): either to log in (the user types their credentials and solves any challenge
    // themselves, the window only watches for the resulting .ROBLOSECURITY cookie) or to open a page already logged in as a saved account.
    // Every window gets its own throw-away user data folder, so sessions never mix and nothing outlives the window.
    internal class BrowserWindow : Form
    {
        public const string RuntimeDownloadUrl = "https://developer.microsoft.com/microsoft-edge/webview2/";

        // Roblox itself, plus Arkose Labs which serves the captcha frame of the login / 2-step verification flow.
        private static readonly string[] AllowedSuffixes = { "roblox.com", "arkoselabs.com" };

        private const string TempPrefix = "RAM-WebView2-";

        private static List<Point> Grid = new List<Point>();

        private readonly WebView2 View = new WebView2 { Dock = DockStyle.Fill };
        private readonly HashSet<string> ExtraHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly TaskCompletionSource<bool> ClosedSource = new TaskCompletionSource<bool>();
        private readonly string Token, Url, Script;
        private readonly bool Login;
        private readonly System.Windows.Forms.Timer Poll = new System.Windows.Forms.Timer { Interval = 1000 };
        private string Folder;
        private bool Finishing, Polling;

        private BrowserWindow(string Token, string Url, string Script, bool Login, Size Size, int Index)
        {
            this.Token = Token;
            this.Url = string.IsNullOrEmpty(Url) ? (Login ? "https://www.roblox.com/login" : "https://www.roblox.com/") : Url;
            this.Script = Script;
            this.Login = Login;

            Text = Login ? "Roblox Account Manager - Log in" : "Roblox Account Manager - Browser";
            Icon = AccountManager.Instance?.Icon ?? Icon;
            ClientSize = Size;
            ShowInTaskbar = true;

            if (Index >= 0 && Grid.Count > 0)
            {
                StartPosition = FormStartPosition.Manual;
                Location = Grid[Index % Grid.Count];
            }
            else StartPosition = FormStartPosition.CenterScreen;

            Controls.Add(View);
            Poll.Tick += async (s, e) => await CheckForLogin();
        }

        // Opens a window and returns when it is closed. Account == null opens a fresh logged-out browser (Login: and adds the account that logs in).
        // Never throws: a missing WebView2 runtime is explained to the user and the task completes at once.
        public static Task Launch(Account Account = null, string Url = null, string Script = null, bool Login = false, Size? Size = null, int Index = -1)
        {
            if (ModernShell.RuntimeVersion() == null)
            {
                if (Dialogs.Show($"The Microsoft Edge WebView2 Runtime is required for the account browser, but it was not found on this computer.\n\nOpen the download page ({RuntimeDownloadUrl})?", "Roblox Account Manager", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                    try { Process.Start(new ProcessStartInfo(RuntimeDownloadUrl) { UseShellExecute = true }); } catch { }

                return Task.CompletedTask;
            }

            SweepStaleProfiles();

            BrowserWindow Window = new BrowserWindow(Account?.SecurityToken, Url, Script, Login, Size ?? new Size(880, 740), Index);

            Window.Show();
            _ = Window.InitializeAsync();

            return Window.ClosedSource.Task;
        }

        public static void CreateGrid(Size Size)
        {
            Grid = new List<Point>();

            for (int x = 0; x < SystemInformation.VirtualScreen.Width; x += Size.Width)
                for (int y = 0; y < SystemInformation.VirtualScreen.Height - (Size.Height / 2); y += Size.Height)
                    Grid.Add(new Point(x, y));
        }

        private async Task InitializeAsync()
        {
            try
            {
                Folder = Path.Combine(Path.GetTempPath(), TempPrefix + Guid.NewGuid().ToString("N"));

                string ExtensionPath = Path.Combine(Environment.CurrentDirectory, "extension");
                string ConfigPath = Path.Combine(Environment.CurrentDirectory, "BrowserConfig.json");
                BrowserConfig Config = null;

                if (File.Exists(ConfigPath)) File.ReadAllText(ConfigPath).TryParseJson(out Config);

                CoreWebView2EnvironmentOptions Options = new CoreWebView2EnvironmentOptions
                {
                    AreBrowserExtensionsEnabled = Directory.Exists(ExtensionPath),
                    AdditionalBrowserArguments = Config?.CustomArguments == null ? null : string.Join(" ", Config.CustomArguments)
                };

                await View.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, Folder, Options));

                CoreWebView2 Core = View.CoreWebView2;
                CoreWebView2Settings S = Core.Settings;

                S.AreHostObjectsAllowed = false;
                S.IsWebMessageEnabled = false;
                S.AreDevToolsEnabled = false;
                S.AreDefaultContextMenusEnabled = false;
                S.AreBrowserAcceleratorKeysEnabled = false;
                S.IsPasswordAutosaveEnabled = false;
                S.IsGeneralAutofillEnabled = false;
                S.IsZoomControlEnabled = false;

                Core.PermissionRequested += (s, e) => e.State = CoreWebView2PermissionState.Deny;
                Core.DownloadStarting += (s, e) => e.Cancel = true;
                Core.NavigationStarting += (s, e) => { if (!IsAllowed(e.Uri, false)) { e.Cancel = true; if (e.IsUserInitiated) OpenExternal(e.Uri); } };
                Core.FrameNavigationStarting += (s, e) => { if (!IsAllowed(e.Uri, true)) e.Cancel = true; };
                Core.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true; // never a second window

                    if (!e.IsUserInitiated) return;

                    if (IsAllowed(e.Uri, false)) Core.Navigate(e.Uri); else OpenExternal(e.Uri);
                };

                if (Directory.Exists(ExtensionPath))
                    try { await Core.Profile.AddBrowserExtensionAsync(ExtensionPath); }
                    catch (Exception x) { Program.Logger.Warn($"Could not load the browser extension: {x.Message}"); }

                if (Uri.TryCreate(Url, UriKind.Absolute, out Uri First)) ExtraHosts.Add(First.Host); // a custom link opens even when it is not a Roblox page

                if (Config?.PreNavigateActions != null)
                    foreach (var Action in Config.PreNavigateActions)
                    {
                        if (!Uri.TryCreate(Action.Key, UriKind.Absolute, out Uri Target)) continue;

                        ExtraHosts.Add(Target.Host);

                        await NavigateAsync(Action.Key);
                        await RunScript(Action.Value);
                    }

                if (Config?.PreNavigateScripts != null)
                    foreach (string Pre in Config.PreNavigateScripts) await RunScript(Pre);

                if (!string.IsNullOrEmpty(Token))
                {
                    CoreWebView2Cookie Cookie = Core.CookieManager.CreateCookie(".ROBLOSECURITY", Token, ".roblox.com", "/");

                    Cookie.IsHttpOnly = true;
                    Cookie.IsSecure = true;
                    Cookie.Expires = DateTime.UtcNow.AddYears(1);

                    Core.CookieManager.AddOrUpdateCookie(Cookie);
                }

                await NavigateAsync(Url);

                if (Login) Poll.Start();

                await RunScript(Script);

                if (Config?.PostNavigateScripts != null)
                    foreach (string Post in Config.PostNavigateScripts) await RunScript(Post);
            }
            catch (Exception x)
            {
                if (IsDisposed) return;

                Program.Logger.Error($"The account browser could not start: {x}");
                Dialogs.Show(this, "The browser could not start. See the log for details.", "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
            }
        }

        private async Task NavigateAsync(string Target)
        {
            TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>();
            EventHandler<CoreWebView2NavigationCompletedEventArgs> Handler = (s, e) => Done.TrySetResult(true);

            View.CoreWebView2.NavigationCompleted += Handler;

            try
            {
                View.CoreWebView2.Navigate(Target);

                await Task.WhenAny(Done.Task, Task.Delay(300000)); // a failed or blocked page still completes
            }
            finally { if (!IsDisposed && View.CoreWebView2 != null) View.CoreWebView2.NavigationCompleted -= Handler; }
        }

        private async Task RunScript(string Code)
        {
            if (string.IsNullOrEmpty(Code) || IsDisposed) return;

            try { await View.CoreWebView2.ExecuteScriptAsync(Code); }
            catch (Exception x) { Program.Logger.Warn($"A browser script failed: {x.Message}"); } // never log the script, it may hold secrets
        }

        // Frames may also be about:/blob:/data: (the captcha builds its inner frames that way); top-level pages must be http(s) on an allowed host.
        private bool IsAllowed(string Target, bool Frame)
        {
            if (!Uri.TryCreate(Target, UriKind.Absolute, out Uri U)) return false;

            // Any https frame is fine: Roblox picks its challenge providers (captcha, bot checks) and may change them, and a foreign-origin frame can't read the HttpOnly roblox.com cookie. Only the top-level page is pinned.
            if (Frame && U.Scheme == Uri.UriSchemeHttps) return true;

            if (U.Scheme == Uri.UriSchemeHttps || U.Scheme == Uri.UriSchemeHttp)
                return ExtraHosts.Contains(U.Host) || AllowedSuffixes.Any(S => U.Host == S || U.Host.EndsWith("." + S, StringComparison.OrdinalIgnoreCase));

            return U.AbsoluteUri == "about:blank" || (Frame && (U.Scheme == "about" || U.Scheme == "blob" || U.Scheme == "data"));
        }

        private static void OpenExternal(string Target)
        {
            if (Uri.TryCreate(Target, UriKind.Absolute, out Uri U) && (U.Scheme == Uri.UriSchemeHttp || U.Scheme == Uri.UriSchemeHttps))
                try { Process.Start(new ProcessStartInfo(U.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception x) { Program.Logger.Warn($"Could not open a link: {x.Message}"); }
        }

        // Roblox only sets .ROBLOSECURITY once login, signup or 2-step verification has really succeeded.
        private async Task CheckForLogin()
        {
            if (Polling || Finishing || IsDisposed || View.CoreWebView2 == null) return;

            Polling = true;

            try
            {
                var Cookies = await View.CoreWebView2.CookieManager.GetCookiesAsync("https://www.roblox.com/");
                string Value = Cookies.FirstOrDefault(C => C.Name == ".ROBLOSECURITY")?.Value;

                if (!string.IsNullOrEmpty(Value)) await Finish(Value);
            }
            catch (Exception x) { Program.Logger.Warn($"Login check failed: {x.Message}"); }
            finally { Polling = false; }
        }

        private async Task Finish(string SecurityToken)
        {
            Finishing = true;
            Poll.Stop();
            Text = "Roblox Account Manager - Adding account...";

            string Error = null;

            try
            {
                // Same path as every other add: validates the session with Roblox and saves it (blocks on the network, so off the UI thread). A repeat login replaces the stored session.
                Account Added = await Task.Run(() => AccountManager.AddAccount(SecurityToken, out Error));

                if (Added == null && Error == null) Error = "The account could not be added.";
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Adding the account from the browser failed: {x.GetType().Name}: {x.Message}");
                Error = "The account could not be added. See the log for details.";
            }

            if (Error != null && !IsDisposed)
                Dialogs.Show(this, Error, "Roblox Account Manager", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            if (!IsDisposed) Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Poll.Stop();

            try { View.CoreWebView2?.CookieManager.DeleteAllCookies(); } catch { }

            View.Dispose();
            base.OnFormClosed(e);

            string Dir = Folder;

            if (Dir != null)
                _ = Task.Run(async () => // the browser process lets go of the folder a moment after the view is disposed
                {
                    for (int i = 0; i < 20 && Directory.Exists(Dir); i++)
                    {
                        try { Directory.Delete(Dir, true); } catch { await Task.Delay(500); }
                    }
                });

            ClosedSource.TrySetResult(true);
        }

        // A crash or forced exit can leave a profile behind; clear the ones that are clearly old.
        private static void SweepStaleProfiles()
        {
            try
            {
                foreach (string Dir in Directory.GetDirectories(Path.GetTempPath(), TempPrefix + "*"))
                    if (Directory.GetLastWriteTimeUtc(Dir) < DateTime.UtcNow.AddDays(-1))
                        try { Directory.Delete(Dir, true); } catch { }
            }
            catch { }
        }
    }

    internal class BrowserConfig
    {
        public Dictionary<string, string> PreNavigateActions = null;

        public List<string> PreNavigateScripts = null;
        public List<string> PostNavigateScripts = null;

        public List<string> CustomArguments = null;
    }
}
