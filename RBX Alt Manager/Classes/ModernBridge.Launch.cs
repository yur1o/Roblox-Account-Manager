using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    // Commands of the launch planner (wave launching), the launch profiles, and the per-account custom fields / priority.
    // The scheduling lives in LaunchPlanner (pure), the launching in LaunchRunner, the storage in LaunchProfiles; this file only validates and maps.
    public partial class ModernBridge
    {
        private static readonly Regex PrivateLink = new Regex(@"^https?://(?:www\.)?roblox\.com/games/(\d+)/?[^\s#?]*\?(?:[^\s#]*&)?privateServerLinkCode=[0-9A-Za-z_\-]{1,64}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ProfileId = new Regex("^[0-9a-f]{32}$", RegexOptions.Compiled);

        private readonly LaunchRunner Runner = new LaunchRunner();

        private object DispatchLaunch(string Cmd, JObject A)
        {
            switch (Cmd)
            {
                // -- planner and run --
                case "launchPlan": return PlanDto(LaunchRunner.Plan(NonEmpty(Accounts(A)), LaunchOptions(A)));

                case "launchStart":
                {
                    List<Account> Targets = NonEmpty(Accounts(A));
                    string PlaceText = Str(A, "placeId", 500, true), JobText = Str(A, "jobId", 1000) ?? string.Empty;

                    ParseTarget(PlaceText, JobText, out long Place, out string Job, out bool Vip);

                    AM.PlaceText = Place.ToString(); // like Join: the panel keeps the place that was launched
                    AccountManager.General.Set("SavedPlaceId", Place.ToString());

                    object Started = StartRun("Selected accounts", Targets, Place, Job, Vip, LaunchOptions(A), UseSaved: A["useSaved"] != null && Bool(A, "useSaved")); // only Join sends it

                    AM.RememberGame(Place); // like Join: it shows up under recent places

                    return Started;
                }

                case "launchCancel": Runner.Cancel(); return new { };
                case "launchState": return Runner.Snapshot();

                // -- profiles --
                case "profilesList": return ProfilesDto();

                case "profileSave":
                {
                    LaunchProfile P = ProfileFrom(A);

                    try { LaunchProfiles.Upsert(P); }
                    catch (IOException x) { throw new BridgeException("The profile could not be saved: " + Clip(RedactingPatternLayout.Redact(x.Message), 200)); }
                    catch (UnauthorizedAccessException x) { throw new BridgeException("The profile could not be saved: " + Clip(RedactingPatternLayout.Redact(x.Message), 200)); }

                    return ProfilesDto();
                }

                case "profileDelete":
                {
                    string Id = ProfileIdOf(A);

                    try { if (!LaunchProfiles.Remove(Id)) throw new BridgeException("That profile no longer exists."); }
                    catch (IOException x) { throw new BridgeException("The profile could not be deleted: " + Clip(RedactingPatternLayout.Redact(x.Message), 200)); }

                    return ProfilesDto();
                }

                case "profileLaunch":
                {
                    LaunchProfile P = LaunchProfiles.Find(ProfileIdOf(A)) ?? throw new BridgeException("That profile no longer exists.");
                    (List<Account> Targets, int Missing) = Resolve(P);

                    if (Targets.Count == 0) throw new BridgeException(P.Target.Group != null ? $"No accounts are in the group \"{Clip(P.Target.Group, 50)}\" any more." : "None of this profile's accounts exist any more.");

                    ParseTarget(P.PlaceId.ToString(), P.JobId ?? string.Empty, out long Place, out string Job, out bool Vip);

                    return StartRun(P.Name, Targets, Place, Job, Vip, new LaunchPlanner.Options { Concurrency = P.Options.Concurrency, DelaySeconds = P.Options.DelaySeconds, SkipRunning = P.Options.SkipRunning }, Missing);
                }

                // -- custom fields and priority --
                case "setPriority":
                    AM.SetPriority(NonEmpty(Accounts(A)), Int(A, "value", 0, Account.MaxPriority));

                    return new { };

                case "setCustomFields":
                    AM.SetCustomFields(One(A), CustomFieldsFrom(A));

                    return new { };

                default: throw new BridgeException("Unknown command.");
            }
        }

        // ---- the run ----

        private object StartRun(string Title, List<Account> Targets, long Place, string Job, bool Vip, LaunchPlanner.Options O, int Missing = 0, bool UseSaved = false)
        {
            LaunchPlanner.Plan Preview = LaunchRunner.Plan(Targets, O);

            if (Preview.Error != null) throw new BridgeException(Preview.Error);

            try { Runner.Start(new LaunchRunner.Request { Title = Title, Accounts = Targets, PlaceId = Place, JobId = Job, Vip = Vip, UseSaved = UseSaved, Options = O }); }
            catch (InvalidOperationException x) { throw new BridgeException(x.Message); }

            return new { started = true, missing = Missing, run = Runner.Snapshot() };
        }

        private static LaunchPlanner.Options LaunchOptions(JObject A)
        {
            JToken C = A["concurrency"], D = A["delaySeconds"];

            if (C?.Type != JTokenType.Integer || (long)C < LaunchPlanner.MinConcurrency || (long)C > LaunchPlanner.MaxConcurrency) throw new BridgeException($"Clients per wave must be {LaunchPlanner.MinConcurrency} to {LaunchPlanner.MaxConcurrency}.");
            if (D == null || (D.Type != JTokenType.Integer && D.Type != JTokenType.Float) || double.IsNaN((double)D) || (double)D < LaunchPlanner.MinDelay || (double)D > LaunchPlanner.MaxDelay) throw new BridgeException($"The delay must be {LaunchPlanner.MinDelay.ToString(CultureInfo.InvariantCulture)} to {LaunchPlanner.MaxDelay.ToString(CultureInfo.InvariantCulture)} seconds.");

            return new LaunchPlanner.Options { Concurrency = (int)(long)C, DelaySeconds = Math.Round((double)D, 1), SkipRunning = Bool(A, "skipRunning") };
        }

        // Same normalising as the Join button (a /games/ link in the place box, a "VIP:" code or private server link in the job box), but strict about what is left.
        private static void ParseTarget(string PlaceText, string JobText, out long Place, out string Job, out bool Vip)
        {
            Match Link = Regex.Match(PlaceText, @"\/games\/(\d+)[\/|\?]?");

            if (PlaceText.Contains("privateServerLinkCode") && Link.Success) JobText = PlaceText;

            string Digits = Link.Success ? Link.Groups[1].Value : Regex.Replace(PlaceText, "[^0-9]", "");

            if (!long.TryParse(Digits, out Place) || Place <= 0 || Place > 9007199254740991L) throw new BridgeException("Enter a game's Place ID.");

            JobText = JobText.Trim();
            Vip = JobText.StartsWith("VIP:", StringComparison.Ordinal) && JobText.Length > 4;
            Job = Vip ? JobText.Substring(4) : JobText;

            if (Job.Length == 0) return;

            Match PL = PrivateLink.Match(Job);

            if (PL.Success)
            {
                if (Vip || PL.Groups[1].Value != Place.ToString()) throw new BridgeException("That private server link is for a different place.");

                return;
            }

            if (!JobIdText.IsMatch(Job)) throw new BridgeException("That isn't a server (Job) ID or a private server link.");
        }

        private static object PlanDto(LaunchPlanner.Plan P) => new
        {
            error = P.Error,
            explanation = P.Explanation,
            waveCount = P.WaveCount,
            etaSeconds = P.EtaSeconds,
            limit = LaunchPlanner.MaxAccounts,
            entries = P.Entries.Select(e => new { userId = e.UserId, priority = e.Priority, wave = e.Wave, startAt = e.StartAt }).ToArray(),
            skipped = P.Skipped.Take(100).Select(s => new { userId = s.UserId, reason = s.Reason }).ToArray(),
            skippedCount = P.Skipped.Count
        };

        // ---- profiles ----

        private static string ProfileIdOf(JObject A)
        {
            string Id = Str(A, "id", 40, true);

            if (!ProfileId.IsMatch(Id)) throw new BridgeException("Invalid value.");

            return Id;
        }

        private static string Group(Account A) => string.IsNullOrEmpty(A.Group) ? "Default" : A.Group;

        // Accounts a profile launches now, and how many of its listed accounts have been removed since.
        private static (List<Account> Accounts, int Missing) Resolve(LaunchProfile P)
        {
            List<Account> All = AccountManager.AccountsList.Where(a => a != null).ToList();

            if (P.Target.Group != null) return (All.Where(a => Group(a) == P.Target.Group).ToList(), 0);

            List<Account> Found = P.Target.UserIds.Select(id => All.FirstOrDefault(a => a.UserID == id)).Where(a => a != null).ToList();

            return (Found, P.Target.UserIds.Count - Found.Count);
        }

        private static LaunchProfile ProfileFrom(JObject A)
        {
            string Id = A["id"] == null || A["id"].Type == JTokenType.Null ? null : ProfileIdOf(A);
            string Name = Str(A, "name", 50, true).Trim();
            List<LaunchProfile> Existing = LaunchProfiles.All();

            if (Name.Length == 0 || Name.Any(char.IsControl)) throw new BridgeException("Enter a name of 1 to 50 characters.");
            if (Existing.Any(p => p.Id != Id && string.Equals(p.Name, Name, StringComparison.OrdinalIgnoreCase))) throw new BridgeException("Another profile already has that name.");

            if (Id == null)
            {
                if (Existing.Count >= LaunchProfiles.MaxProfiles) throw new BridgeException($"You can keep at most {LaunchProfiles.MaxProfiles} profiles.");

                Id = Guid.NewGuid().ToString("N");
            }
            else if (!Existing.Any(p => p.Id == Id)) throw new BridgeException("That profile no longer exists.");

            long Place = ModernBridge.Id(A, "placeId");

            string JobText = (Str(A, "jobId", 500) ?? string.Empty).Trim();

            ParseTarget(Place.ToString(), JobText, out _, out _, out _); // validates the server text the same way a launch will

            if (!(A["target"] is JObject T)) throw new BridgeException("Choose which accounts to launch.");

            ProfileTarget Target = new ProfileTarget();
            string Type = Str(T, "type", 10, true);

            if (Type == "group")
            {
                string G = Str(T, "group", 50, true);

                if (!AccountManager.AccountsList.Any(a => a != null && Group(a) == G)) throw new BridgeException("No account is in that group.");

                Target.Group = G;
            }
            else if (Type == "accounts")
            {
                List<long> Ids = IdList(T).Distinct().ToList();

                if (Ids.Count == 0) throw new BridgeException("Choose at least one account.");

                HashSet<long> Known = new HashSet<long>(AccountManager.AccountsList.Where(a => a != null).Select(a => a.UserID));

                if (Ids.Any(i => !Known.Contains(i))) throw new BridgeException("One of the chosen accounts no longer exists.");

                Target.UserIds = Ids;
            }
            else throw new BridgeException("Invalid value.");

            if (!(A["options"] is JObject O)) throw new BridgeException("Missing launch options.");

            LaunchPlanner.Options Opts = LaunchOptions(O);

            return new LaunchProfile
            {
                Id = Id,
                Name = Name,
                PlaceId = Place,
                JobId = JobText.Length == 0 ? null : JobText,
                Target = Target,
                Options = new ProfileOptions { Concurrency = Opts.Concurrency, DelaySeconds = Opts.DelaySeconds, SkipRunning = Opts.SkipRunning }
            };
        }

        private static object ProfilesDto() => new
        {
            limit = LaunchProfiles.MaxProfiles,
            profiles = LaunchProfiles.All().Select(P =>
            {
                (List<Account> Found, int Missing) = Resolve(P);

                return new
                {
                    id = P.Id,
                    name = P.Name,
                    placeId = P.PlaceId,
                    jobId = P.JobId ?? string.Empty,
                    target = new { type = P.Target.Group != null ? "group" : "accounts", group = P.Target.Group, userIds = P.Target.UserIds },
                    options = new { concurrency = P.Options.Concurrency, delaySeconds = P.Options.DelaySeconds, skipRunning = P.Options.SkipRunning },
                    count = Found.Count,
                    missing = Missing
                };
            }).ToArray()
        };

        // ---- custom fields ----

        private static Dictionary<string, string> CustomFieldsFrom(JObject A)
        {
            if (!(A["fields"] is JArray Arr) || Arr.Count > Account.MaxCustomFields) throw new BridgeException($"An account can have at most {Account.MaxCustomFields} custom fields.");

            Dictionary<string, string> Result = new Dictionary<string, string>();
            HashSet<string> Seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (JToken T in Arr)
            {
                if (!(T is JObject F)) throw new BridgeException("Invalid value.");

                string Name = (Str(F, "name", 30, true) ?? string.Empty).Trim(), Value = Str(F, "value", 100) ?? string.Empty;

                if (Name.Length == 0 || Name.Any(char.IsControl)) throw new BridgeException("A field name is 1 to 30 characters.");
                if (Value.Any(char.IsControl)) throw new BridgeException("A field value can't contain line breaks.");
                if (!Seen.Add(Name)) throw new BridgeException($"There are two fields called \"{Name}\".");

                Result[Name] = Value;
            }

            return Result;
        }
    }
}
