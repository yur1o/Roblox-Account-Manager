using Microsoft.Web.WebView2.Core;
using RBX_Alt_Manager.Classes;
using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    // The main window: the HTML UI (UI/index.html). AccountManager stays the real main form and owns every piece of state;
    // this window only shows it and forwards the page's commands through ModernBridge. Closing it closes the app like closing AccountManager does.
    public class ModernShell : WebWindow
    {
        private bool Quitting;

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
        }

        protected override string StartPage => "index.html";
        protected override PageBridge CreateBridge(CoreWebView2 Core) => new ModernBridge(Core, this);
        protected override bool FixedSize => Compact;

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
            DisposePage();
            Close();
        }
    }
}
