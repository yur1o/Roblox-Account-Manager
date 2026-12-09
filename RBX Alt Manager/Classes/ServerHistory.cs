using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RBX_Alt_Manager.Classes
{
    // Local per-place server memory: the job-id blacklist and the last visits (joined / failed / disconnected).
    // Kept in ServerHistory.json next to the app, written atomically (temp file, then replace) shortly after a change. Only public server ids are stored.
    public static class ServerHistory
    {
        public static string FilePath = Path.Combine(Environment.CurrentDirectory, "ServerHistory.json");

        private class PlaceData
        {
            public List<string> blacklist = new List<string>();
            public List<ServerLogic.Visit> visits = new List<ServerLogic.Visit>();
        }

        private class Store { public Dictionary<string, PlaceData> places = new Dictionary<string, PlaceData>(); }

        private const int MaxPlaces = 100;

        private static readonly object Gate = new object();
        private static Store Data;
        private static Timer SaveTimer;
        private static bool Dirty;

        private static Store Loaded()
        {
            if (Data != null) return Data;

            try
            {
                if (File.Exists(FilePath)) Data = JsonConvert.DeserializeObject<Store>(File.ReadAllText(FilePath));
            }
            catch (Exception x)
            {
                Program.Logger?.Warn($"Server history is unreadable and was set aside: {x.GetType().Name}");

                try { File.Move(FilePath, FilePath + ".bad"); } catch { }
            }

            if (Data == null || Data.places == null) Data = new Store();

            return Data;
        }

        private static PlaceData Place(long PlaceId, bool Create)
        {
            Store S = Loaded();

            if (S.places.TryGetValue(PlaceId.ToString(), out PlaceData P)) return P;

            if (!Create) return null;

            if (S.places.Count >= MaxPlaces) // drop the place whose newest visit is oldest (never one with a blacklist)
            {
                var Old = S.places.Where(k => k.Value.blacklist.Count == 0).OrderBy(k => k.Value.visits.Count == 0 ? 0 : k.Value.visits.Max(v => v.at)).FirstOrDefault();

                if (Old.Key != null) S.places.Remove(Old.Key);
            }

            return S.places[PlaceId.ToString()] = new PlaceData();
        }

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        public static void Record(long PlaceId, string Job, long UserId, string Outcome, string Reason)
        {
            try
            {
                if (PlaceId <= 0 || string.IsNullOrEmpty(Job) || !ServerLogic.JobPattern.IsMatch(Job)) return; // private server codes and unknown ids are never stored

                lock (Gate)
                    if (ServerLogic.AddVisit(Place(PlaceId, true).visits, new ServerLogic.Visit { job = Job, user = UserId, at = Now(), outcome = Outcome, reason = Reason == null ? null : (Reason.Length > 80 ? Reason.Substring(0, 80) : Reason) }))
                        SaveSoon();
            }
            catch (Exception x) { Program.Logger?.Warn($"Server history update failed: {x.GetType().Name}"); }
        }

        // Adds or removes a job id from the place's blacklist. Returns an error for the user, or null.
        public static string Blacklist(long PlaceId, string Job, bool Add)
        {
            if (PlaceId <= 0 || string.IsNullOrEmpty(Job) || !ServerLogic.JobPattern.IsMatch(Job)) return "That is not a public server ID.";

            lock (Gate)
            {
                PlaceData P = Place(PlaceId, Add);

                if (P == null) return null;

                if (Add)
                {
                    if (P.blacklist.Contains(Job)) return null;
                    if (P.blacklist.Count >= ServerLogic.MaxBlacklist) return "The blacklist for this place is full. Remove some entries first.";

                    P.blacklist.Add(Job);
                }
                else P.blacklist.Remove(Job);

                SaveSoon();
            }

            return null;
        }

        public static void ClearBlacklist(long PlaceId)
        {
            lock (Gate)
            {
                PlaceData P = Place(PlaceId, false);

                if (P == null || P.blacklist.Count == 0) return;

                P.blacklist.Clear();
                SaveSoon();
            }
        }

        public static void ClearHistory()
        {
            lock (Gate)
            {
                foreach (PlaceData P in Loaded().places.Values) P.visits.Clear();

                SaveSoon();
            }
        }

        // Copies, so callers can read them without holding the lock.
        public static (List<string> Blacklist, List<ServerLogic.Visit> Visits) Snapshot(long PlaceId)
        {
            lock (Gate)
            {
                PlaceData P = Place(PlaceId, false);

                return P == null ? (new List<string>(), new List<ServerLogic.Visit>()) : (new List<string>(P.blacklist), P.visits.Select(v => new ServerLogic.Visit { job = v.job, user = v.user, at = v.at, outcome = v.outcome, reason = v.reason }).ToList());
            }
        }

        public static int VisitCount() { lock (Gate) return Loaded().places.Values.Sum(p => p.visits.Count); }

        // Score input for one public server of a place.
        public static ServerLogic.Result ScoreFor(ServerData S, List<string> Blacklist, List<ServerLogic.Visit> Visits)
        {
            ServerLogic.Input I = new ServerLogic.Input
            {
                Playing = S.playing, Max = S.maxPlayers, Ping = S.ping > 0 ? S.ping : (int?)null,
                Fps = double.TryParse(S.fps, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double F) ? F : (double?)null,
                Blacklisted = Blacklist.Contains(S.id)
            };

            return ServerLogic.Score(ServerLogic.Counts(Visits, S.id, I));
        }

        // For "hop": the ids that are neither blacklisted nor recently failed.
        public static List<string> Allowed(long PlaceId, IEnumerable<string> Ids)
        {
            var (Black, Visits) = Snapshot(PlaceId);
            long N = Now();

            return Ids.Where(id => ServerLogic.SkipReason(id, Black, Visits, N) == null).ToList();
        }

        // ---------- saving ----------

        private static void SaveSoon()
        {
            Dirty = true;

            if (SaveTimer == null) SaveTimer = new Timer(_ => Flush(), null, 800, Timeout.Infinite);
            else SaveTimer.Change(800, Timeout.Infinite);
        }

        public static void Flush()
        {
            try
            {
                string Json;

                lock (Gate)
                {
                    if (!Dirty || Data == null) return;

                    Json = JsonConvert.SerializeObject(Data);
                    Dirty = false;
                }

                string Tmp = FilePath + ".tmp";

                File.WriteAllText(Tmp, Json);

                if (File.Exists(FilePath)) File.Replace(Tmp, FilePath, null);
                else File.Move(Tmp, FilePath);
            }
            catch (Exception x) { Program.Logger?.Warn($"Server history save failed: {x.GetType().Name}"); lock (Gate) Dirty = true; }
        }
    }
}
