using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using RBX_Alt_Manager.Classes;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    // Hosts the HTML UI (UI/*.html|css|js, embedded) in a WebView2. AccountManager stays the real main form and owns every piece of state;
    // this window only shows it and forwards the page's commands through ModernBridge. Closing it closes the app like closing AccountManager does.
    // The window has no Windows title bar: the page draws its own (drag region, min/max/close). The form keeps its normal sizing frame style so Aero Snap,
    // the minimize/restore animation and the taskbar entry keep working; WM_NCCALCSIZE makes the client area cover the whole window.
    public class ModernShell : Form
    {
        public const string Origin = "https://ram.example/"; // not .local: Windows looks for those names on the network first, which held every start up for 2 s

        // Explicit allowlist: request path -> embedded resource and content type. Anything else is a 404.
        private static readonly Dictionary<string, (string Resource, string Mime)> Files = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["/"] = ("ui/index.html", "text/html; charset=utf-8"),
            ["/index.html"] = ("ui/index.html", "text/html; charset=utf-8"),
            ["/app.css"] = ("ui/app.css", "text/css; charset=utf-8"),
            ["/app.js"] = ("ui/app.js", "text/javascript; charset=utf-8"),
        };

        private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: https://*.rbxcdn.com; connect-src 'none'; base-uri 'none'; form-action 'none'";

        private readonly Dictionary<string, byte[]> Cache = new Dictionary<string, byte[]>();
        private readonly WebView2 View = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(10, 12, 16) };
        private ModernBridge Bridge;
        private bool Quitting;

        public bool Ready { get; private set; }

        // The page has loaded and is talking to the bridge: in-page dialogs (Dialogs.cs) can be shown.
        public bool PageReady => Ready && !IsDisposed && Bridge != null && Bridge.PageSeen;

        private static readonly Size NormalSize = new Size(1360, 840), NormalMin = new Size(1120, 680); // large enough to cover a parked Roblox window (LiveLogic.Park)

        // True while the unlock screen is up: a small fixed-size window that cannot be maximized or resized. Nothing about it is saved (the main window has no saved bounds).
        private bool Compact;

        // The unlock window is sized in logical pixels scaled by the screen's DPI; the page then lays out at 420 x 520 CSS px.
        private static float ScreenScale()
        {
            using (Graphics G = Graphics.FromHwnd(IntPtr.Zero)) return G.DpiX / 96f;
        }

        // CompactTo = the logical size of the small fixed window used behind a gate (unlock / first-run setup); Size.Empty = the normal window.
        public ModernShell(Size CompactTo = default)
        {
            Compact = !CompactTo.IsEmpty;
            Text = "Roblox Account Manager";
            StartPosition = FormStartPosition.CenterScreen;

            if (Compact)
            {
                float K = ScreenScale();

                Size = MinimumSize = MaximumSize = new Size((int)(CompactTo.Width * K), (int)(CompactTo.Height * K));
                MaximizeBox = false;
            }
            else
            {
                Size = NormalSize;
                MinimumSize = NormalMin;
            }

            BackColor = Color.FromArgb(10, 12, 16);
            Icon = AccountManager.Instance?.Icon ?? Icon;

            Controls.Add(View);
            // The WebView child window swallows hit-tests, so the sizing edge is a thin form-owned strip around it (none while maximized).
            Resize += (s, e) => Padding = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(Math.Max(4, (int)(5 * DeviceDpi / 96.0)));
            Resize += (s, e) => { if (Ready && WindowState != LastState) { LastState = WindowState; PostEvent("winState", new { maximized = WindowState == FormWindowState.Maximized }); } };
        }

        private FormWindowState LastState = FormWindowState.Normal;


        // WinForms restores a maximized form (in WM_WINDOWPOSCHANGED) by turning its remembered client size into a window size, which adds the frame
        // this window does not have: it grew by a frame on every restore. While that runs, the size the window had before maximizing is used instead.
        private Rectangle NormalBounds;
        private bool Restoring;

        protected override void SetBoundsCore(int x, int y, int width, int height, BoundsSpecified specified)
        {
            if (Restoring && WindowState == FormWindowState.Normal && !NormalBounds.IsEmpty)
            {
                width = NormalBounds.Width;
                height = NormalBounds.Height;
            }

            base.SetBoundsCore(x, y, width, height, specified);
        }

        public bool Maximized => WindowState == FormWindowState.Maximized;

        // For LiveWall: the control the page's coordinates are relative to, and the window messages WinForms has no event for.
        public const int WM_ENABLE = 0x000A, WM_WINDOWPOSCHANGED = 0x0047, WM_SYSCOMMAND = 0x0112, SC_MINIMIZE = 0xF020;
        public Control Surface => View;
        public event Action<int, IntPtr> WindowMessage;

        // Window buttons of the page's title bar (ModernBridge validates the command).
        public void Minimize()
        {
            WindowMessage?.Invoke(WM_SYSCOMMAND, (IntPtr)SC_MINIMIZE); // this way in raises no system command of its own
            WindowState = FormWindowState.Minimized;
        }

        public void ToggleMaximize() { if (!Compact) WindowState = Maximized ? FormWindowState.Normal : FormWindowState.Maximized; }

        // After the unlock: grow into the normal main window, centred on the screen it is on, and allow resizing and maximizing again.
        public void Expand()
        {
            if (!Compact) return;

            Compact = false;
            MaximumSize = Size.Empty;
            MinimumSize = NormalMin;
            MaximizeBox = true;

            Rectangle Work = Screen.FromControl(this).WorkingArea;
            Size Target = new Size(Math.Min(NormalSize.Width, Work.Width), Math.Min(NormalSize.Height, Work.Height));

            Bounds = new Rectangle(Work.Left + (Work.Width - Target.Width) / 2, Work.Top + (Work.Height - Target.Height) / 2, Target.Width, Target.Height); // one move, no animation
        }

        // ---- frameless window ----

        private const int WM_NCCALCSIZE = 0x0083, WM_NCHITTEST = 0x0084;
        private const int HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct NCCALCSIZE_PARAMS { public RECT R0, R1, R2; public IntPtr Pos; }
        [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }

        [StructLayout(LayoutKind.Sequential)] private struct APPBARDATA { public int Size; public IntPtr Wnd; public uint Callback, Edge; public RECT Rect; public IntPtr Param; }

        [DllImport("shell32.dll")] private static extern IntPtr SHAppBarMessage(uint Message, ref APPBARDATA Data);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr Wnd);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr Wnd, uint Flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr Monitor, ref MONITORINFO Info);

        // An auto-hiding taskbar takes no work area, but it must stay reachable: leave a 1 px strip on its edge, like Windows does for ordinary windows.
        private static RECT LeaveRoomForHiddenTaskbar(MONITORINFO Info)
        {
            RECT W = Info.Work;

            for (uint Edge = 0; Edge < 4; Edge++) // left, top, right, bottom
            {
                APPBARDATA D = new APPBARDATA { Size = Marshal.SizeOf(typeof(APPBARDATA)), Edge = Edge, Rect = Info.Monitor };

                if (SHAppBarMessage(0x0B /* ABM_GETAUTOHIDEBAREX */, ref D) == IntPtr.Zero) continue;

                if (Edge == 0) W.Left++; else if (Edge == 1) W.Top++; else if (Edge == 2) W.Right--; else W.Bottom--;
            }

            return W;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_SYSCOMMAND) WindowMessage?.Invoke(m.Msg, m.WParam); // before it is carried out

            if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
            {
                // No caption and no visible frame: the client area is the whole window. A maximized window would overhang the screen by the
                // size of the (now invisible) frame, so it is fitted to the monitor's work area instead, which leaves the taskbar uncovered.
                if (IsZoomed(Handle)) // not WindowState: WinForms only learns the new state after this message
                {
                    MONITORINFO Info = new MONITORINFO { Size = Marshal.SizeOf(typeof(MONITORINFO)) };

                    if (GetMonitorInfo(MonitorFromWindow(Handle, MONITOR_DEFAULTTONEAREST), ref Info))
                    {
                        NCCALCSIZE_PARAMS P = (NCCALCSIZE_PARAMS)Marshal.PtrToStructure(m.LParam, typeof(NCCALCSIZE_PARAMS));

                        P.R0 = LeaveRoomForHiddenTaskbar(Info);
                        Marshal.StructureToPtr(P, m.LParam, false);
                    }
                }

                m.Result = IntPtr.Zero;

                return;
            }

            if (m.Msg == WM_WINDOWPOSCHANGED)
            {
                Restoring = true;

                try { base.WndProc(ref m); } finally { Restoring = false; }

                if (WindowState == FormWindowState.Normal) NormalBounds = Bounds;

                WindowMessage?.Invoke(m.Msg, m.WParam);

                return;
            }

            base.WndProc(ref m);

            if (m.Msg == WM_ENABLE) WindowMessage?.Invoke(m.Msg, m.WParam);

            // The sizing edges: the whole client area is the page, so the resize zones are worked out here.
            if (m.Msg == WM_NCHITTEST && m.Result == (IntPtr)HTCLIENT && WindowState == FormWindowState.Normal && !Compact)
            {
                long L = m.LParam.ToInt64();
                int X = (short)(L & 0xFFFF) - Left, Y = (short)((L >> 16) & 0xFFFF) - Top;
                int B = Math.Max(4, (int)(5 * DeviceDpi / 96.0)) + 1;
                bool Lf = X < B, Rt = X >= Width - B, Tp = Y < B, Bt = Y >= Height - B;

                if (Tp && Lf) m.Result = (IntPtr)HTTOPLEFT;
                else if (Tp && Rt) m.Result = (IntPtr)HTTOPRIGHT;
                else if (Bt && Lf) m.Result = (IntPtr)HTBOTTOMLEFT;
                else if (Bt && Rt) m.Result = (IntPtr)HTBOTTOMRIGHT;
                else if (Lf) m.Result = (IntPtr)HTLEFT;
                else if (Rt) m.Result = (IntPtr)HTRIGHT;
                else if (Tp) m.Result = (IntPtr)HTTOP;
                else if (Bt) m.Result = (IntPtr)HTBOTTOM;
            }
        }

        // The version string of the installed runtime, or null when it is missing or cannot be loaded. Never throws.
        public static string RuntimeVersion()
        {
            try
            {
                return QueryRuntime();
            }
            catch (Exception x)
            {
                Program.Logger.Warn($"WebView2 runtime check failed: {x.GetType().Name}: {x.Message}");

                return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)] // keeps the WebView2 types out of the caller so a load failure is caught there
        private static string QueryRuntime() => CoreWebView2Environment.GetAvailableBrowserVersionString();

        // Returns false (after logging) when the page cannot be hosted; the caller then falls back to the classic window.
        public async System.Threading.Tasks.Task<bool> InitializeAsync()
        {
            try
            {
                foreach (var Pair in Files)
                    if (!Cache.ContainsKey(Pair.Value.Resource))
                        using (Stream S = Assembly.GetExecutingAssembly().GetManifestResourceStream(Pair.Value.Resource))
                        {
                            if (S == null) throw new FileNotFoundException($"Embedded UI file missing: {Pair.Value.Resource}");

                            using (MemoryStream M = new MemoryStream()) { S.CopyTo(M); Cache[Pair.Value.Resource] = M.ToArray(); }
                        }

                string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RobloxAccountManager", "WebView2");

                Directory.CreateDirectory(Data);

                CoreWebView2Environment Env = await CoreWebView2Environment.CreateAsync(null, Data);

                await View.EnsureCoreWebView2Async(Env);

                CoreWebView2 Core = View.CoreWebView2;
                CoreWebView2Settings S2 = Core.Settings;

                S2.AreHostObjectsAllowed = false;
                S2.IsWebMessageEnabled = true;
                S2.IsStatusBarEnabled = false;
                S2.IsZoomControlEnabled = false;
                S2.IsNonClientRegionSupportEnabled = true; // CSS "app-region: drag" turns the page's title bar into a real caption (drag, snap, double-click)
                S2.IsPasswordAutosaveEnabled = false;
                S2.IsGeneralAutofillEnabled = false;
#if !DEBUG
                S2.AreDevToolsEnabled = false;
                S2.AreDefaultContextMenusEnabled = false;
                S2.AreBrowserAcceleratorKeysEnabled = false;
#endif

                // Every request is seen here: ours are served from memory, everything else is refused.
                Core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                Core.WebResourceRequested += OnResourceRequested;

                Core.NavigationStarting += (s, e) => { if (!IsOurs(e.Uri)) { e.Cancel = true; Program.Logger.Info("Modern UI blocked a navigation outside the app."); } };
                Core.FrameNavigationStarting += (s, e) => { if (!IsOurs(e.Uri)) e.Cancel = true; };
                Core.NewWindowRequested += OnNewWindow;
                Core.PermissionRequested += (s, e) => e.State = CoreWebView2PermissionState.Deny;
                Core.DownloadStarting += (s, e) => e.Cancel = true;

                Bridge = new ModernBridge(Core, this);

                Core.Navigate(Origin + "index.html");

                Ready = true;

                return true;
            }
            catch (Exception x)
            {
                Program.Logger.Error($"Modern UI could not start: {x}");

                return false;
            }
        }

        private static bool IsOurs(string Uri) => Uri != null && Uri.StartsWith(Origin, StringComparison.Ordinal);

        public static bool IsRobloxCdnImage(string Url) =>
            Uri.TryCreate(Url, UriKind.Absolute, out Uri U) && U.Scheme == Uri.UriSchemeHttps && U.IsDefaultPort && string.IsNullOrEmpty(U.UserInfo) && U.Host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase);

        private void OnResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            string Url = e.Request.Uri ?? string.Empty;

            if (Url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || Url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || Url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                return;

            CoreWebView2Environment Env = View.CoreWebView2.Environment;

            if (!IsOurs(Url))
            {
                if (e.ResourceContext == CoreWebView2WebResourceContext.Image && IsRobloxCdnImage(Url)) return; // thumbnails only, matches the CSP img-src

                e.Response = Env.CreateWebResourceResponse(null, 403, "Forbidden", "Cache-Control: no-store");
                return;
            }

            string Route = Url.Substring(Origin.Length - 1);
            int Cut = Route.IndexOfAny(new[] { '?', '#' });

            if (Cut >= 0) Route = Route.Substring(0, Cut);

            if (e.Request.Method == "GET" && Files.TryGetValue(Route, out var Entry))
                e.Response = Env.CreateWebResourceResponse(new MemoryStream(Cache[Entry.Resource], false), 200, "OK",
                    $"Content-Type: {Entry.Mime}\nContent-Security-Policy: {Csp}\nCache-Control: no-store\nX-Content-Type-Options: nosniff");
            else
                e.Response = Env.CreateWebResourceResponse(null, 404, "Not Found", "Cache-Control: no-store");
        }

        // Pop-ups are never shown; plain http(s) links open in the default browser, everything else (file:, javascript:, ...) is dropped.
        private void OnNewWindow(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;

            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out Uri Target) && (Target.Scheme == Uri.UriSchemeHttp || Target.Scheme == Uri.UriSchemeHttps) && Target.Host != "ram.example")
                try
                {
                    Program.Logger.Info($"Modern UI opening an external link: {Target.Host}");
                    Process.Start(new ProcessStartInfo(Target.AbsoluteUri) { UseShellExecute = true });
                }
                catch (Exception x) { Program.Logger.Warn($"Could not open a link: {x.Message}"); }
        }

        // Closing the window closes the app: AccountManager does the real shutdown (and may veto it), then tells us to go.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!Quitting && (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.TaskManagerClosing)) // the second is any other program's close request
            {
                e.Cancel = true;

                if (!Asking) Dialogs.CancelAll(this); // not while the close question itself is up

                if (e.CloseReason == CloseReason.UserClosing && !ConfirmClose()) return;

                AccountManager.Instance?.Close();

                return;
            }

            base.OnFormClosing(e);
        }

        private bool Asking;

        // Multi Roblox ends with the app, and Roblox then closes every client but one.
        private bool ConfirmClose()
        {
            int Clients = ClientTracker.Windows.Count;

            if (MultiRoblox.State != MultiRoblox.Active || Clients < 2) return true;
            if (Asking) return false;

            Asking = true;

            try { return Utilities.YesNoPrompt("Roblox Account Manager", $"Close the app with {Clients} games running?", "Roblox goes back to one game at a time and closes the others. Minimize the app instead to keep them all open.", false); }
            finally { Asking = false; }
        }

        public void Quit()
        {
            Quitting = true;
            Bridge?.Dispose();

            try { View.Dispose(); } catch { }

            Close();
        }

        public void PostEvent(string Name, object Data) => Bridge?.Push(Name, Data);
    }
}
