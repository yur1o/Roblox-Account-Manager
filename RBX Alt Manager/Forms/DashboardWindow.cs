using Microsoft.Web.WebView2.Core;
using RBX_Alt_Manager.Classes;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    // The Game Dashboard: a second window (UI/dashboard.html) with every running game. Once closed it costs nothing: the browser and the bridge go with it.
    public sealed class DashboardWindow : WebWindow
    {
        public readonly LiveWall Wall;
        private readonly Form Main;
        private bool Quitting;

        // The page background of the chosen theme (UI/app.css --bg).
        public static Color PageColor => AccountManager.General.Get("ModernTheme") == "light" ? Color.FromArgb(243, 245, 249) : Color.FromArgb(10, 12, 16);

        public DashboardWindow(Form Main)
        {
            this.Main = Main;
            Text = "Game Dashboard";
            SetBackground(PageColor);
            StartPosition = FormStartPosition.Manual;
            MinimumSize = new Size(1120, 680); // large enough to cover a parked Roblox window (LiveLogic.Park)

            Rectangle Work = Screen.FromControl(Main).WorkingArea;
            int W = Math.Max(MinimumSize.Width, Work.Width * 85 / 100), H = Math.Max(MinimumSize.Height, Work.Height * 85 / 100);

            Bounds = new Rectangle(Work.Left + (Work.Width - W) / 2, Work.Top + (Work.Height - H) / 2, W, H);
            Wall = new LiveWall(this, PostEvent);
        }

        protected override string StartPage => "dashboard.html";
        protected override PageBridge CreateBridge(CoreWebView2 Core) => new DashboardBridge(Core, this);

        public void LookChanged()
        {
            SetBackground(PageColor);
            PostEvent("theme", DashboardBridge.Look());
        }

        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr H, int Cmd);

        public void BringBack()
        {
            if (WindowState == FormWindowState.Minimized) ShowWindowAsync(Handle, 9 /* SW_RESTORE: a maximized window stays maximized */);

            Activate();
        }

        // The app is closing (or locking): the games go back to their places, visible.
        public void Quit()
        {
            Quitting = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);

            if (e.Cancel) return;

            // closed by the user: the games go to the taskbar, and the focus to the main window so none of them gets the keyboard
            if (!Quitting && (e.CloseReason == CloseReason.UserClosing || e.CloseReason == CloseReason.TaskManagerClosing))
            {
                if (ContainsFocus && Main.Visible && Main.WindowState != FormWindowState.Minimized) Main.Activate();

                Wall.Stash();
            }

            Wall.Dispose(); // whatever is still parked goes home
            DisposePage();
        }
    }
}
