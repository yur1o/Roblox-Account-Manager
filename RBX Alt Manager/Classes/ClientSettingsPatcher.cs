using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    public static class ClientSettingsPatcher
    {
        private static readonly object Gate = new object(); // accounts launch side by side

        // Runs before every launch. The two halves are independent: one failing must not stop the other.
        public static void PatchSettings()
        {
            lock (Gate)
            {
                try { ApplyFpsLimit(); } catch (Exception x) { Program.Logger.Error($"Failed to set the frame rate limit: {x.Message}"); }

                CopyCustomSettings();
            }
        }

        // Roblox ignores the old DFIntTaskSchedulerTargetFps flag; this is the "Maximum frame rate" from its own settings menu, read when a client starts.
        private static void ApplyFpsLimit()
        {
            const string Before = "FramerateCapBefore"; // the player's own value, put back when the limit is switched off

            bool On = AccountManager.General.Get<bool>("UnlockFPS");

            if (!On && !AccountManager.General.Exists(Before)) return;

            FileInfo Settings = new DirectoryInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox"))
                .GetFiles("GlobalBasicSettings_*.xml").Where(F => !F.Name.Contains("Studio")).OrderByDescending(F => F.LastWriteTimeUtc).FirstOrDefault();

            string Xml = Settings == null ? null : File.ReadAllText(Settings.FullName);

            if (!(ClientLogic.ReadFpsCap(Xml) is int Current)) { Program.Logger.Warn("Frame rate limit skipped: Roblox has no such setting yet"); return; }

            // saved first: the player's value must survive even if the write below fails
            if (On && !AccountManager.General.Exists(Before)) { AccountManager.General.Set(Before, Current.ToString()); AccountManager.IniSettings.Save("RAMSettings.ini"); }

            int Cap = On ? Math.Min(Math.Max(AccountManager.General.Get<int>("MaxFPSValue"), ClientLogic.MinFps), ClientLogic.MaxFps) : AccountManager.General.Get<int>(Before);

            if (Current != Cap)
            {
                string Temp = Settings.FullName + ".ram";

                File.WriteAllText(Temp, ClientLogic.WithFpsCap(Xml, Cap), new UTF8Encoding(false));
                File.Replace(Temp, Settings.FullName, null); // never leaves a half-written file behind
            }

            if (!On) { AccountManager.General.RemoveProperty(Before); AccountManager.IniSettings.Save("RAMSettings.ini"); }
        }

        private static void CopyCustomSettings()
        {
            string Custom = AccountManager.General.Exists("CustomClientSettings") ? AccountManager.General.Get<string>("CustomClientSettings") : string.Empty;

            if (string.IsNullOrEmpty(Custom) || !File.Exists(Custom)) return;

            DirectoryInfo Version = Registry.ClassesRoot.OpenSubKey(@"roblox\DefaultIcon")?.GetValue("") is string Player ? Directory.GetParent(Player) : null;

            if (Version == null || !Version.Name.StartsWith("version-") || !File.Exists(Path.Combine(Version.FullName, "RobloxPlayerBeta.exe"))) { Program.Logger.Error("Can't use the custom ClientAppSettings: Roblox's folder was not found"); return; }

            File.Copy(Custom, Path.Combine(Version.CreateSubdirectory("ClientSettings").FullName, "ClientAppSettings.json"), true);
        }
    }
}
