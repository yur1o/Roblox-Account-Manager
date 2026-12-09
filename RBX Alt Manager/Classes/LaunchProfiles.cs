using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RBX_Alt_Manager.Classes
{
    // Named launch presets, kept in LaunchProfiles.json beside the app. Never holds a cookie, password or ticket: only a place, an optional
    // server (Job ID, "VIP:" code or private server link), which accounts to launch (a group or a list of user ids) and the planner options.
    // Validation lives in the bridge (it owns the error messages); this class only stores.
    public class LaunchProfile
    {
        public string Id;
        public string Name;
        public long PlaceId;
        public string JobId;
        public ProfileTarget Target = new ProfileTarget();
        public ProfileOptions Options = new ProfileOptions();

        [JsonExtensionData] private IDictionary<string, JToken> Unknown { get; set; } // fields a later version adds survive a save by this one
    }

    public class ProfileTarget
    {
        public string Group;                         // set: every account in this group (resolved when launching, so new members count)
        public List<long> UserIds = new List<long>(); // otherwise: exactly these accounts
    }

    public class ProfileOptions
    {
        public int Concurrency = 1;
        public double DelaySeconds = 8;
        public bool SkipRunning = true;
    }

    public static class LaunchProfiles
    {
        public const int MaxProfiles = 50;

        private class FileShape { public int Version = 1; public List<LaunchProfile> Profiles = new List<LaunchProfile>(); }

        public static string FilePath = Path.Combine(Environment.CurrentDirectory, "LaunchProfiles.json");

        private static readonly object Gate = new object();
        private static List<LaunchProfile> Cache;

        // A copy: callers can't change the stored list by accident.
        public static List<LaunchProfile> All()
        {
            lock (Gate) return Loaded().ToList();
        }

        public static LaunchProfile Find(string Id)
        {
            lock (Gate) return Loaded().FirstOrDefault(p => p.Id == Id);
        }

        // Adds the profile, or replaces the one with the same Id. Throws IOException if the file can't be written (the in-memory list is then rolled back).
        public static void Upsert(LaunchProfile P)
        {
            lock (Gate)
            {
                List<LaunchProfile> Before = Loaded().ToList();
                int At = Cache.FindIndex(x => x.Id == P.Id);

                if (At >= 0) Cache[At] = P; else Cache.Add(P);

                try { Write(); }
                catch { Cache = Before; throw; }
            }
        }

        public static bool Remove(string Id)
        {
            lock (Gate)
            {
                List<LaunchProfile> Before = Loaded().ToList();

                if (Cache.RemoveAll(p => p.Id == Id) == 0) return false;

                try { Write(); }
                catch { Cache = Before; throw; }

                return true;
            }
        }

        private static List<LaunchProfile> Loaded()
        {
            if (Cache != null) return Cache;

            Cache = new List<LaunchProfile>();

            try
            {
                if (File.Exists(FilePath))
                    Cache = (JsonConvert.DeserializeObject<FileShape>(File.ReadAllText(FilePath))?.Profiles ?? new List<LaunchProfile>()).Where(p => p != null && !string.IsNullOrEmpty(p.Id) && !string.IsNullOrEmpty(p.Name)).ToList();
            }
            catch (Exception x)
            {
                // keep the unreadable file for the user instead of overwriting it with an empty list on the next save
                Program.Logger?.Warn($"LaunchProfiles.json could not be read ({x.Message}); it is kept as LaunchProfiles.json.bad.");

                try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
            }

            return Cache;
        }

        // Write beside the file and swap, like AccountData.json, so a crash mid-write can't leave a truncated file.
        private static void Write()
        {
            string Tmp = FilePath + ".tmp";

            File.WriteAllText(Tmp, JsonConvert.SerializeObject(new FileShape { Profiles = Cache }, Formatting.Indented));

            if (File.Exists(FilePath)) File.Replace(Tmp, FilePath, null); else File.Move(Tmp, FilePath);
        }
    }
}
