using System;
using System.Drawing;

namespace RBX_Alt_Manager.Classes
{
    // Pure maths of the live wall, in physical pixels. C# 5 syntax only: src/tests/LiveLogic.Tests.ps1 compiles this file with Add-Type.
    public static class LiveLogic
    {
        // The largest rectangle with the source's shape, centred in the tile. Empty when either has no area.
        public static Rectangle Fit(Size Source, Rectangle Tile)
        {
            if (Source.Width <= 0 || Source.Height <= 0 || Tile.Width <= 0 || Tile.Height <= 0) return Rectangle.Empty;

            // within 1% of the tile's shape is rounding, not a different shape: fill the tile, no hairline bars
            if (Math.Abs((double)Source.Width * Tile.Height / ((double)Source.Height * Tile.Width) - 1) <= 0.01) return Tile;

            double K = Math.Min((double)Tile.Width / Source.Width, (double)Tile.Height / Source.Height);
            int W = Math.Max(1, (int)Math.Round(Source.Width * K)), H = Math.Max(1, (int)Math.Round(Source.Height * K));

            return new Rectangle(Tile.X + (Tile.Width - W) / 2, Tile.Y + (Tile.Height - H) / 2, W, H);
        }

        // Crops a fitted feed to the visible area: the returned destination and SourcePart show the same part of the picture. Empty = nothing to show.
        public static Rectangle Clip(Size Source, Rectangle Dest, Rectangle Area, out Rectangle SourcePart)
        {
            SourcePart = Rectangle.Empty;

            Rectangle V = Rectangle.Intersect(Dest, Area);

            if (V.Width <= 0 || V.Height <= 0 || Source.Width <= 0 || Source.Height <= 0) return Rectangle.Empty;

            double X = (double)Source.Width / Dest.Width, Y = (double)Source.Height / Dest.Height;

            SourcePart = Rectangle.FromLTRB((int)Math.Round((V.Left - Dest.Left) * X), (int)Math.Round((V.Top - Dest.Top) * Y),
                (int)Math.Round((V.Right - Dest.Left) * X), (int)Math.Round((V.Bottom - Dest.Top) * Y));

            return V;
        }

        // The window made bigger by the missing size, as far as the work area allows, and moved left or up to stay on screen. It never shrinks.
        public static Rectangle Grow(Rectangle Window, int MoreWidth, int MoreHeight, Rectangle Work)
        {
            int W = Math.Max(Window.Width, Math.Min(Window.Width + Math.Max(0, MoreWidth), Work.Width));
            int H = Math.Max(Window.Height, Math.Min(Window.Height + Math.Max(0, MoreHeight), Work.Height));

            return new Rectangle(Math.Max(Work.Left, Math.Min(Window.X, Work.Right - W)), Math.Max(Work.Top, Math.Min(Window.Y, Work.Bottom - H)), W, H);
        }

        public const int ParkWidth = 1072, ParkHeight = 603; // client area of a parked window: 16:9 like the tiles

        // A parked window: centred inside the dashboard, so that it is fully covered. Border sizes are outer minus client.
        // A dashboard too small for it gets Roblox's smallest window instead (bars in the tile then).
        public static Rectangle Park(Rectangle Shell, int BorderWidth, int BorderHeight)
        {
            int W = ParkWidth + BorderWidth, H = ParkHeight + BorderHeight;

            if (W > Shell.Width || H > Shell.Height) { W = 816; H = 638; }

            return new Rectangle(Shell.X + (Shell.Width - W) / 2, Shell.Y + (Shell.Height - H) / 2, W, H);
        }

        // Just past the right edge of all screens, same size.
        public static Rectangle OffScreen(Size Window, Rectangle VirtualScreen)
        {
            return new Rectangle(VirtualScreen.Right + 32, VirtualScreen.Top, Window.Width, Window.Height);
        }

        // The window itself when any screen shows part of it, otherwise a default place in the middle of the primary work area.
        public static Rectangle Rescue(Rectangle Window, Rectangle[] Screens, Rectangle PrimaryWork)
        {
            foreach (Rectangle S in Screens)
                if (S.IntersectsWith(Window)) return Window;

            return new Rectangle(PrimaryWork.X + (PrimaryWork.Width - 816) / 2, PrimaryWork.Y + (PrimaryWork.Height - 638) / 2, 816, 638);
        }

        // Where a window's outer rectangle must go so that its visible frame fills the slot (Windows 10 has invisible resize borders).
        public static Rectangle Outer(Rectangle Slot, int Left, int Top, int Right, int Bottom)
        {
            return Rectangle.FromLTRB(Slot.Left - Left, Slot.Top - Top, Slot.Right + Right, Slot.Bottom + Bottom);
        }
    }
}
