using Newtonsoft.Json;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    // Native side of the Game Dashboard: DWM thumbnails of the Roblox windows over the page's empty tiles, and the played game (one real window moved into the big slot).
    // The page owns the state and describes it in a Layout; this class only makes the screen match it. UI thread only.
    // While the Dashboard is up the other games are parked: kept on screen, fully covered by it (off screen their picture freezes).
    // Minimized or closed, the games go to the taskbar; quitting puts them back where they were.
    // Never blocks on another process: queries and posted / asynchronous calls only. Roblox windows get no style, parent, owner, region or input changes.
    // shortcut: the app is system-DPI-aware, so placement can be off on a monitor with a different scaling; make the app per-monitor aware if users report it.
    public sealed class LiveWall : IDisposable
    {
        public class Tile { public int Pid; public Rectangle Rect; public int Focus; } // Focus (played game only): a new number asks for the keyboard again

        // Rectangles are physical pixels relative to the WebView. An empty Clip means the page has not said anything yet.
        public class Layout { public Rectangle Clip; public List<Tile> Tiles = new List<Tile>(); public Tile Spot; }

        private class Feed { public IntPtr Window, Thumb; }

        private const int SettleMs = 1500;
        private const uint LSFW_LOCK = 1, LSFW_UNLOCK = 2;

        private readonly WebWindow Shell;
        private readonly Action<string, object> Push;
        private readonly Timer Poll = new Timer { Interval = 1000 }, Later = new Timer { Interval = 200 };
        private readonly Dictionary<int, Feed> Feeds = new Dictionary<int, Feed>();
        private readonly Dictionary<IntPtr, Rectangle> Home = new Dictionary<IntPtr, Rectangle>();   // where every window we moved came from
        private readonly HashSet<IntPtr> Big = new HashSet<IntPtr>(); // of those, the ones that were maximized
        private readonly Dictionary<IntPtr, Rectangle> Parked = new Dictionary<IntPtr, Rectangle>(); // the rectangle last asked for; empty while still being restored
        private readonly HashSet<IntPtr> Seen = new HashSet<IntPtr>(); // taken in once: only a new one is restored from minimized
        private readonly HashSet<IntPtr> Stashed = new HashSet<IntPtr>(); // just sent to the taskbar
        private DateTime StashedAt;
        private bool Watching;
        private readonly WinEventProc OnForeground, OnMoved, OnSpot; // kept in fields so the GC cannot collect what Windows calls
        private IntPtr ForegroundHook, MoveHook, SpotHook;
        private CaptionCover Lid;           // hides the played game's own caption
        private Layout Current = new Layout();
        private string LastState;
        private object Small;
        private bool FitChecked;            // the dashboard is grown for a spotlight at most once, so it never fights a user who shrinks it later
        private int Focus;

        private int SpotPid;
        private IntPtr SpotWindow;
        private Padding Borders;             // invisible border of the spotlight window, read while it stands still
        private bool SpotBehind;
        private DateTime SettleUntil, HeldUntil;

        private bool Showing => Current.Clip.Width > 0 && Current.Clip.Height > 0;
        private bool ShellMinimized => IsIconic(Shell.Handle); // asked of Windows: the Move event of a minimize can come before WinForms knows

        public LiveWall(WebWindow Shell, Action<string, object> Push)
        {
            this.Shell = Shell;
            this.Push = Push;

            OnForeground = (H, E, Window, O, C, T, Time) => ForegroundChanged(Window);
            OnMoved = (H, E, Window, O, C, T, Time) => { if (Window == SpotWindow && SpotPid != 0) Place(); }; // dragged off the slot: put it back
            OnSpot = (H, E, Window, O, C, T, Time) => { if (Window == SpotWindow && O == 0 && C == 0) CoverCaption(); }; // moved, resized, minimized, hidden, gone

            Poll.Tick += (s, e) => { if (DateTime.UtcNow >= HeldUntil) LockSetForegroundWindow(LSFW_UNLOCK); Reconcile(false); CoverCaption(); };
            Later.Tick += (s, e) => { Settle(); Reconcile(false); };
            Shell.Move += ShellMoved;
            Shell.Resize += ShellMoved;
            Shell.WindowMessage += ShellMessage;
        }

        public void Apply(Layout Next)
        {
            Current = Next;

            Reconcile(true);
        }

        // The page is gone or the app is closing: every window we moved goes back where it was, visible.
        public void Release()
        {
            Current = new Layout();
            Forget();

            foreach (var H in Home.ToList())
            {
                Arrange(H.Key, H.Value, !IsWindowVisible(H.Key) ? SW_HIDE : Big.Contains(H.Key) ? SW_SHOWMAXIMIZED : SW_SHOWNOACTIVATE);
            }

            Home.Clear();
            Big.Clear();
            Parked.Clear();
            Watch();
        }

        // The Dashboard is minimized or closed: every window we moved goes to the taskbar, to come back at its own place, and is forgotten.
        public void Stash()
        {
            IntPtr Front = GetForegroundWindow();

            if (Front == Shell.Handle || Home.ContainsKey(Front)) SetForegroundWindow(GetShellWindow()); // no game may get the keyboard

            Stashed.Clear();
            StashedAt = DateTime.UtcNow;
            Forget();

            foreach (var H in Home)
            {
                IntPtr W = H.Key;

                if (!IsWindow(W)) continue;

                // one the user minimized himself stays "seen", so it is not restored when the Dashboard comes back
                if (!IsIconic(W) || (Parked.TryGetValue(W, out Rectangle Last) && Last.IsEmpty)) Seen.Remove(W);

                // SW_MINIMIZE: a game that has the keyboard passes it on itself; we may not take it from another program
                Arrange(W, H.Value, IsWindowVisible(W) ? SW_MINIMIZE : SW_HIDE, Big.Contains(W));
                Stashed.Add(W);
            }

            Home.Clear();
            Big.Clear();
            Parked.Clear();
            Watch();
        }

        // Gives a window its normal place and its state in one posted request. ToMax: opened from the taskbar it is maximized again.
        private static void Arrange(IntPtr W, Rectangle Normal, int Show, bool ToMax = false)
        {
            Screen S = Screen.FromRectangle(Normal);
            Normal.Offset(S.Bounds.X - S.WorkingArea.X, S.Bounds.Y - S.WorkingArea.Y); // placements are in work-area coordinates

            var P = new WINDOWPLACEMENT { Length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)), Flags = WPF_ASYNCWINDOWPLACEMENT | (ToMax ? WPF_RESTORETOMAXIMIZED : 0), ShowCmd = Show, Normal = new RECT(Normal) };

            SetWindowPlacement(W, ref P);
        }

        // Remembers where a window was before we touch it.
        private void Remember(IntPtr W)
        {
            if (Home.ContainsKey(W)) return;

            Home[W] = HomeOf(W);

            var P = new WINDOWPLACEMENT { Length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };

            if (IsZoomed(W) || (IsIconic(W) && GetWindowPlacement(W, ref P) && (P.Flags & WPF_RESTORETOMAXIMIZED) != 0)) Big.Add(W);
        }

        // Stops drawing and playing; the windows are dealt with by the caller.
        private void Forget()
        {
            ReleaseSpot();
            Later.Stop();
            LockSetForegroundWindow(LSFW_UNLOCK);

            foreach (int Pid in Feeds.Keys.ToList()) Drop(Pid);
        }

        public void Dispose()
        {
            Release();

            Shell.Move -= ShellMoved;
            Shell.Resize -= ShellMoved;
            Shell.WindowMessage -= ShellMessage;
            Poll.Dispose();
            Later.Dispose();
            Lid?.Dispose();
        }

        // The poll and the hooks live as long as the page shows or a window is still away from home.
        private void Watch()
        {
            bool Need = Showing || Home.Count > 0;

            if (Need == Watching) return;

            Watching = Need;

            if (Need)
            {
                ForegroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, OnForeground, 0, 0, 0);
                MoveHook = SetWinEventHook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, OnMoved, 0, 0, 0);
                Poll.Start();
            }
            else
            {
                Poll.Stop();
                Later.Stop();
                LockSetForegroundWindow(LSFW_UNLOCK);
                UnhookWinEvent(ForegroundHook);
                UnhookWinEvent(MoveHook);
            }
        }

        // ---- parking ----

        private void Park()
        {
            foreach (IntPtr Gone in Home.Keys.Where(W => !IsWindow(W)).ToList()) { Home.Remove(Gone); Big.Remove(Gone); Parked.Remove(Gone); }

            var Windows = Parked.Keys.ToList();

            if (Showing) Windows = Windows.Union(ClientTracker.Windows.Values).ToList();

            foreach (IntPtr W in Windows)
            {
                if (W == IntPtr.Zero || (Showing && W == SpotWindow) || !IsWindow(W)) continue;

                if (!IsWindowVisible(W)) { Parked.Remove(W); continue; } // hidden is the user's choice

                bool Fresh = Seen.Add(W), Kept = Parked.TryGetValue(W, out Rectangle Last);

                if ((IsIconic(W) || IsZoomed(W)) && ((Kept && Last.IsEmpty) || IsHungAppWindow(W))) continue; // one restore request is enough

                if (IsIconic(W))
                {
                    if (Kept && !Last.IsEmpty) { Parked.Remove(W); continue; } // minimized by the user
                    if (!Kept && !Fresh) continue;
                }

                Remember(W);

                if (IsIconic(W) || IsZoomed(W))
                {
                    HoldForeground();
                    Arrange(W, Home[W], SW_SHOWNOACTIVATE); // never up as maximized: that would cover the screen
                    Behind(W);
                    Parked[W] = Rectangle.Empty; // sized on the next pass, once it is up
                    Later.Start();
                }
                else if (GetWindowRect(W, out RECT Outer) && GetClientRect(W, out RECT Client))
                {
                    Rectangle R = LiveLogic.Park(Shell.Bounds, Outer.Right - Outer.Left - Client.Right, Outer.Bottom - Outer.Top - Client.Bottom);

                    bool Front = W == GetForegroundWindow(), Covered = !IsAbove(W);

                    // Roblox takes the keyboard when it starts and again while it loads: give it back, or the user types into a game that is hidden
                    if (Front && (Fresh || Covered)) SetForegroundWindow(SpotPid != 0 && !SpotBehind ? SpotWindow : Shell.Handle);

                    // on top and focused, it is left there: the user may just have picked it
                    if (R == Last && (Covered || Front)) continue;

                    SetWindowPos(W, Shell.Handle, R.X, R.Y, R.Width, R.Height, SWP_NOACTIVATE | SWP_ASYNC);
                    Parked[W] = R;
                }
            }

        }

        private static void Move(IntPtr W, Rectangle R) => SetWindowPos(W, IntPtr.Zero, R.X, R.Y, R.Width, R.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNC);

        private static Rectangle OnScreen(Rectangle R) => LiveLogic.Rescue(R, Screen.AllScreens.Select(S => S.Bounds).ToArray(), Screen.PrimaryScreen.WorkingArea);

        // A window left completely off every screen (the app died while it was minimized) comes back.
        public static void Rescue(IntPtr W)
        {
            if (IsIconic(W) || !GetWindowRect(W, out RECT R)) return;

            Rectangle To = OnScreen(R.ToRectangle());

            if (To != R.ToRectangle()) Move(W, To);
        }

        // Windows activates a window that comes back from minimized whatever the show command asks for. Holding the foreground lock while
        // a restore of ours is under way stops that; the poll lets go again (and Windows itself does on the user's next click elsewhere or Alt).
        public void HoldForeground()
        {
            if (!Showing || ShellMinimized) return;

            LockSetForegroundWindow(LSFW_LOCK);
            HeldUntil = DateTime.UtcNow.AddSeconds(1.5);
        }

        // ---- feeds ----

        private void Reconcile(bool Moved)
        {
            if (!Shell.IsHandleCreated) return;

            if (ShellMinimized)
            {
                if (Home.Count > 0 || SpotPid != 0 || Feeds.Count > 0) Stash();

                return;
            }

            if (Showing) SyncSpot(Moved);

            Park();
            Watch();

            if (!Showing) return;

            var Windows = ClientTracker.Windows;
            HashSet<int> Wanted = new HashSet<int>(Current.Tiles.Select(T => T.Pid));

            foreach (int Pid in Feeds.Keys.Where(P => !Wanted.Contains(P)).ToList()) Drop(Pid);

            Control View = Shell.Surface;
            Point Origin = Shell.PointToClient(View.PointToScreen(Point.Empty));

            foreach (Tile T in Current.Tiles)
            {
                Windows.TryGetValue(T.Pid, out IntPtr W);

                if (Feeds.TryGetValue(T.Pid, out Feed F) && F.Window != W) { Drop(T.Pid); F = null; } // the client made a new window

                if (W == IntPtr.Zero || !IsWindow(W)) continue;

                if (F == null)
                {
                    if (DwmRegisterThumbnail(Shell.Handle, W, out IntPtr Thumb) != 0) continue;

                    Feeds[T.Pid] = F = new Feed { Window = W, Thumb = Thumb };

                    var Init = new ThumbProps { Flags = TNP_CLIENTONLY | TNP_VISIBLE, ClientOnly = true }; // client only first: the size query below then answers for the client area
                    DwmUpdateThumbnailProperties(Thumb, ref Init);
                }

                bool Shown = IsWindowVisible(W) && !IsIconic(W);

                Rectangle Part = Rectangle.Empty, Dest = Rectangle.Empty;

                if (Shown && DwmQueryThumbnailSourceSize(F.Thumb, out Size Source) == 0)
                    Dest = LiveLogic.Clip(Source, LiveLogic.Fit(Source, T.Rect), Current.Clip, out Part);

                Dest.Offset(Origin);

                var P = new ThumbProps { Flags = TNP_DEST | TNP_SOURCE | TNP_VISIBLE | TNP_CLIENTONLY, Dest = new RECT(Dest), Source = new RECT(Part), Visible = !Part.IsEmpty, ClientOnly = true };

                if (Part.IsEmpty) P.Flags = TNP_VISIBLE;

                DwmUpdateThumbnailProperties(F.Thumb, ref P);
            }

            Size Missing = Size.Empty;

            // the timer only: right after a move the window has not caught up yet
            if (!Moved && SpotPid != 0 && !SpotBehind && DateTime.UtcNow >= SettleUntil)
            {
                Small = TooSmall();

                if (!FitChecked && Small != null && Shell.WindowState == FormWindowState.Normal)
                {
                    Rectangle Slot = SlotOnScreen(), Real = RealSize();
                    Missing = new Size(Real.Width - Slot.Width, Real.Height - Slot.Height);
                    Small = null; // said only if growing was not enough
                }

                FitChecked = true;
            }

            var State = new { small = Small };
            string Json = JsonConvert.SerializeObject(State);

            if (Json != LastState) { LastState = Json; Push("liveState", State); }

            if (Missing.IsEmpty) return;

            SettleUntil = DateTime.UtcNow.AddMilliseconds(SettleMs); // the page has to lay out the bigger slot first
            Shell.Bounds = LiveLogic.Grow(Shell.Bounds, Missing.Width, Missing.Height, Screen.FromControl(Shell).WorkingArea); // the resize then brings a new layout
        }

        private void Drop(int Pid)
        {
            DwmUnregisterThumbnail(Feeds[Pid].Thumb);
            Feeds.Remove(Pid);
        }

        // ---- spotlight ----

        private void SyncSpot(bool Moved)
        {
            var Windows = ClientTracker.Windows;
            int Want = Current.Spot?.Pid ?? 0;

            if (Want == SpotPid && Want != 0 && Current.Spot.Focus != Focus)
            {
                Focus = Current.Spot.Focus;

                if (!SpotBehind) SetForegroundWindow(SpotWindow);
            }

            if (Want != SpotPid)
            {
                IntPtr W = IntPtr.Zero;

                if (Want != 0)
                {
                    Windows.TryGetValue(Want, out W);

                    string No = W == IntPtr.Zero || !IsWindow(W) ? "That game has no window yet."
                        : IsHungAppWindow(W) ? "That game is not responding." : null;

                    if (No != null)
                    {
                        Current.Spot = SpotPid == 0 ? null : new Tile { Pid = SpotPid, Rect = Current.Spot.Rect, Focus = Focus }; // keep what was played before
                        Push("liveSpot", new { pid = SpotPid, message = No });

                        return;
                    }
                }

                ReleaseSpot();

                if (Want != 0) StartSpot(Want, W);

                return;
            }

            if (SpotPid == 0) return;

            Parked.Remove(SpotWindow);

            if (!Windows.TryGetValue(SpotPid, out IntPtr Latest)) return; // closed: the page drops it (and says so) when the snapshot reaches it

            if (Latest != IntPtr.Zero && Latest != SpotWindow && (!IsWindow(SpotWindow) || !IsWindowVisible(SpotWindow)))
            {
                SpotWindow = Latest; // recreated by the client
                Remember(Latest);
                Parked.Remove(Latest);
                Seen.Add(Latest);
                Moved = true;
                Later.Start();
            }
            else if (!IsWindow(SpotWindow)) return; // the tracker will say what happened
            else if (DateTime.UtcNow > SettleUntil && (!IsWindowVisible(SpotWindow) || IsIconic(SpotWindow))) { EndSpot("Stopped playing: the window was hidden or minimized."); return; }

            bool Back = !IsWindowEnabled(Shell.Handle); // a native modal is open

            if (Back != SpotBehind)
            {
                SpotBehind = Back;

                if (Back) Behind(SpotWindow);
                else { Raise(); Moved = true; }

                CoverCaption();
            }

            if (Moved) Place();
        }

        private void StartSpot(int Pid, IntPtr W)
        {
            SpotPid = Pid;
            SpotWindow = W;
            SpotBehind = false;
            FitChecked = false;
            Focus = Current.Spot.Focus;

            Remember(W);
            Parked.Remove(W);
            Seen.Add(W);

            if (IsZoomed(W) || IsIconic(W) || !IsWindowVisible(W)) Arrange(W, Home[W], SW_SHOWNOACTIVATE); // a hidden one is shown too

            SettleUntil = DateTime.UtcNow.AddMilliseconds(SettleMs);
            ReadBorders();
            GetWindowThreadProcessId(W, out uint Process);
            SpotHook = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, OnSpot, Process, 0, 0);
            Place();
            LockSetForegroundWindow(LSFW_UNLOCK);
            SetForegroundWindow(W);
            Later.Start();
        }

        private void EndSpot(string Message)
        {
            ReleaseSpot();
            Current.Spot = null;
            Push("liveSpot", new { pid = 0, message = Message });
        }

        // Only forgets the played game: its window stays away from home, and Park takes it from there.
        private void ReleaseSpot()
        {
            SpotPid = 0;
            SpotWindow = IntPtr.Zero;
            Small = null;

            if (SpotHook != IntPtr.Zero) UnhookWinEvent(SpotHook);

            SpotHook = IntPtr.Zero;
            CoverCaption();
        }

        // The window's normal rectangle on screen. For a maximized or minimized window it comes from its placement, which is in work-area coordinates.
        private static Rectangle HomeOf(IntPtr W)
        {
            if (!IsZoomed(W) && !IsIconic(W) && GetWindowRect(W, out RECT R)) return OnScreen(R.ToRectangle());

            var P = new WINDOWPLACEMENT { Length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
            GetWindowPlacement(W, ref P);

            Screen S = Screen.FromHandle(W);
            Rectangle Normal = P.Normal.ToRectangle();
            Normal.Offset(S.WorkingArea.X - S.Bounds.X, S.WorkingArea.Y - S.Bounds.Y);

            return OnScreen(Normal);
        }

        // A maximized or minimized window has no meaningful border: the value is read again once it has settled.
        private void ReadBorders()
        {
            if (IsZoomed(SpotWindow) || IsIconic(SpotWindow) || !GetWindowRect(SpotWindow, out RECT W) || DwmGetWindowAttribute(SpotWindow, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT F, Marshal.SizeOf(typeof(RECT))) != 0) return;

            Borders = new Padding(F.Left - W.Left, F.Top - W.Top, W.Right - F.Right, W.Bottom - F.Bottom);
        }

        private Rectangle SlotOnScreen()
        {
            Rectangle Slot = Current.Spot.Rect;
            Slot.Location = Shell.Surface.PointToScreen(Slot.Location);

            return Slot;
        }

        private void Place()
        {
            if (SpotPid == 0 || Current.Spot == null || !Showing || ShellMinimized) return;

            Rectangle Slot = SlotOnScreen();

            if (Slot.Width <= 0 || Slot.Height <= 0) return;

            Rectangle R = LiveLogic.Outer(Slot, Borders.Left, Borders.Top, Borders.Right, Borders.Bottom);

            SetWindowPos(SpotWindow, IntPtr.Zero, R.X, R.Y, R.Width, R.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_ASYNC);
        }

        // The size of the played window's visible frame.
        private Rectangle RealSize() => GetWindowRect(SpotWindow, out RECT R)
            ? new Rectangle(0, 0, R.Right - R.Left - Borders.Left - Borders.Right, R.Bottom - R.Top - Borders.Top - Borders.Bottom)
            : Rectangle.Empty;

        // The real size when Roblox's minimum is larger than the slot.
        private object TooSmall()
        {
            if (Current.Spot == null) return null;

            Rectangle Slot = SlotOnScreen(), Real = RealSize();

            return Real.Width > Slot.Width + 2 || Real.Height > Slot.Height + 2 ? new { w = Real.Width, h = Real.Height } : null;
        }

        private void Settle()
        {
            Later.Stop();

            if (SpotPid == 0 || !Showing) return;

            ReadBorders();
            Place();

            if (!SpotBehind) Raise();

            CoverCaption();
        }

        private void Behind(IntPtr W) => SetWindowPos(W, Shell.Handle, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNC);

        private bool IsAbove(IntPtr W)
        {
            for (IntPtr H = GetWindow(Shell.Handle, GW_HWNDPREV); H != IntPtr.Zero; H = GetWindow(H, GW_HWNDPREV))
                if (H == W) return true;

            return false;
        }

        // Puts the played window just above the Dashboard without focusing it. Nothing to do when it is above already.
        private void Raise()
        {
            if (IsAbove(SpotWindow)) return;

            IntPtr Above = GetWindow(Shell.Handle, GW_HWNDPREV);

            if (Above != IntPtr.Zero && (GetWindowLong(Above, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0) Above = IntPtr.Zero; // inserting after a topmost window would make Roblox topmost

            SetWindowPos(SpotWindow, Above, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNC);
        }

        // ---- caption cover ----

        // A blank window of ours exactly over the played game's caption, directly above the game and so never above other programs.
        // It is not owned by the game's window: that would join the two input queues.
        private void CoverCaption()
        {
            Rectangle R = Rectangle.Empty;
            Point Client = Point.Empty;

            if (SpotPid != 0 && !SpotBehind && !ShellMinimized && IsWindowVisible(SpotWindow) && !IsIconic(SpotWindow)
                && DwmGetWindowAttribute(SpotWindow, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT F, Marshal.SizeOf(typeof(RECT))) == 0 && ClientToScreen(SpotWindow, ref Client) && Client.Y > F.Top)
                R = new Rectangle(F.Left, F.Top, F.Right - F.Left, Client.Y - F.Top); // no caption (full screen): no cover

            if (R.IsEmpty) { if (Lid != null && Lid.Visible) Lid.Hide(); return; }

            if (Lid == null) Lid = new CaptionCover();

            Lid.BackColor = DashboardWindow.PageColor;

            if (!Lid.Visible) Lid.Show();

            IntPtr Above = GetWindow(SpotWindow, GW_HWNDPREV);
            const uint Flags = SWP_NOACTIVATE | SWP_NOOWNERZORDER;

            if (Above == Lid.Handle) SetWindowPos(Lid.Handle, IntPtr.Zero, R.X, R.Y, R.Width, R.Height, Flags | SWP_NOZORDER);
            else if (Above != IntPtr.Zero && (GetWindowLong(Above, GWL_EXSTYLE) & WS_EX_TOPMOST) == 0) SetWindowPos(Lid.Handle, Above, R.X, R.Y, R.Width, R.Height, Flags);
            else
            {
                // the game is the highest ordinary window, maybe with the keyboard: a plain "to the top" from a background app stays below it
                SetWindowPos(Lid.Handle, HWND_TOPMOST, R.X, R.Y, R.Width, R.Height, Flags);
                SetWindowPos(Lid.Handle, HWND_NOTOPMOST, 0, 0, 0, 0, Flags | SWP_NOMOVE | SWP_NOSIZE);
            }
        }

        private sealed class CaptionCover : Form
        {
            public CaptionCover()
            {
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                AutoScaleMode = AutoScaleMode.None;
                Size = new Size(1, 1);
                Location = new Point(-32000, -32000); // until it is placed
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams P = base.CreateParams;
                    P.ExStyle |= 0x80 | 0x08000000; // WS_EX_TOOLWINDOW (no taskbar entry) | WS_EX_NOACTIVATE

                    return P;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x21 /* WM_MOUSEACTIVATE */) { m.Result = (IntPtr)3 /* MA_NOACTIVATE */; return; }

                base.WndProc(ref m);
            }
        }

        // ---- events ----

        private void ShellMoved(object sender, EventArgs e) => Reconcile(true);

        private void ForegroundChanged(IntPtr Window)
        {
            // Windows hands the focus on when the Dashboard is minimized: a game must not keep it, and that is not the user asking
            if (Stashed.Contains(Window) && (DateTime.UtcNow - StashedAt).TotalSeconds < 1) SetForegroundWindow(GetShellWindow());
            else if (Parked.ContainsKey(Window) && DateTime.UtcNow >= HeldUntil) Picked(Window);

            // the user is playing that window: keep the Dashboard directly beneath it
            if (Window == SpotWindow && SpotPid != 0 && !SpotBehind && !ShellMinimized)
                SetWindowPos(Shell.Handle, SpotWindow, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_ASYNC);

            if (SpotPid != 0 && Showing) { CoverCaption(); Later.Start(); } // and again once the order has settled
        }

        // The user brought a parked window up on purpose (taskbar, Alt+Tab).
        private void Picked(IntPtr W)
        {
            int Pid = ClientTracker.Windows.FirstOrDefault(C => C.Value == W).Key;

            if (Showing && !ShellMinimized && Pid != 0) Push("liveSpot", new { pid = Pid, message = (string)null }); // the page owns what is played
        }

        private void ShellMessage(int Message, IntPtr WParam)
        {
            // minimizing the focused window hands the focus to the next one; give it to the desktop first so no game gets it
            if (Message == WebWindow.WM_SYSCOMMAND)
            {
                if ((WParam.ToInt64() & 0xFFF0) == WebWindow.SC_MINIMIZE && Home.Count > 0 && (GetForegroundWindow() == Shell.Handle || Home.ContainsKey(GetForegroundWindow()))) SetForegroundWindow(GetShellWindow());
            }
            else if (Message == WebWindow.WM_ENABLE) Reconcile(true); // a native modal opened or closed
            // a click on the Dashboard brings it to the front without any activation event when it already had the focus
            else if (Message == WebWindow.WM_WINDOWPOSCHANGED) { if (SpotPid != 0 && Showing && !SpotBehind) Later.Start(); }
        }

        // ---- Windows API ----

        private const int TNP_DEST = 1, TNP_SOURCE = 2, TNP_VISIBLE = 8, TNP_CLIENTONLY = 16;
        private const int SW_SHOWNOACTIVATE = 4, GW_HWNDPREV = 3, GWL_EXSTYLE = -20, WS_EX_TOPMOST = 8, DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const uint SWP_NOSIZE = 1, SWP_NOMOVE = 2, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200, SWP_ASYNC = 0x4000;
        private const int SW_HIDE = 0, SW_SHOWMAXIMIZED = 3, SW_MINIMIZE = 6, WPF_RESTORETOMAXIMIZED = 2, WPF_ASYNCWINDOWPLACEMENT = 4;
        private const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        private const uint EVENT_SYSTEM_FOREGROUND = 3, EVENT_SYSTEM_MOVESIZEEND = 0xB;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1), HWND_NOTOPMOST = new IntPtr(-2);

        private delegate void WinEventProc(IntPtr Hook, uint Event, IntPtr Window, int Object, int Child, uint Thread, uint Time);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
            public RECT(Rectangle R) { Left = R.Left; Top = R.Top; Right = R.Right; Bottom = R.Bottom; }
            public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }

        [StructLayout(LayoutKind.Sequential)] private struct ThumbProps { public int Flags; public RECT Dest, Source; public byte Opacity; public bool Visible, ClientOnly; }
        [StructLayout(LayoutKind.Sequential)] private struct WINDOWPLACEMENT { public int Length, Flags, ShowCmd; public Point Min, Max; public RECT Normal; }

        [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr Dest, IntPtr Source, out IntPtr Thumb);
        [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr Thumb);
        [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr Thumb, ref ThumbProps Props);
        [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(IntPtr Thumb, out Size Size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr H, int Attribute, out RECT R, int Size);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr H);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr H);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr H);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr H);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr H);
        [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr H);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr H, IntPtr After, int X, int Y, int W, int Height, uint Flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr H, out RECT R);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr H, out RECT R);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr H, ref WINDOWPLACEMENT P);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr H, int Cmd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr H, int Index);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr H, ref WINDOWPLACEMENT P);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr H, ref Point P);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr H, out uint Pid);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr H);
        [DllImport("user32.dll")] private static extern bool LockSetForegroundWindow(uint Code);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint Min, uint Max, IntPtr Module, WinEventProc Proc, uint Pid, uint Thread, uint Flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr Hook);
    }
}
