using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    // Local, append-only history: "yyyy-MM-dd HH:mm:ss  <event>  <username> (<userid>)  <detail>". Callers must only pass non-secret detail (counts, place ids);
    // every line also goes through the log redactor as a safety net. Never throws into the caller.
    public static class ActivityLog
    {
        public static string FilePath = Path.Combine(Environment.CurrentDirectory, "ActivityLog.txt");
        public static long MaxBytes = 1000000; // past this, the newest half of the lines is kept

        private static readonly object FileLock = new object();

        public static bool Enabled => AccountManager.General == null || !AccountManager.General.Exists("ActivityLog") || AccountManager.General.Get<bool>("ActivityLog");

        public static void Write(string Event, Account Who = null, string Detail = "") =>
            Write(Event, Who?.Username, Who?.UserID ?? 0, Detail);

        public static void Write(string Event, string Username, long UserID, string Detail = "")
        {
            try
            {
                if (!Enabled) return;

                string Who = Username == null && UserID == 0 ? "-" : $"{Username} ({UserID})";
                string Line = RedactingPatternLayout.Redact($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Event}  {Who}  {Detail}".TrimEnd()).Replace("\r", " ").Replace("\n", " ");

                lock (FileLock)
                {
                    File.AppendAllText(FilePath, Line + Environment.NewLine, Encoding.UTF8);

                    if (new FileInfo(FilePath).Length > MaxBytes)
                    {
                        string[] Lines = File.ReadAllLines(FilePath, Encoding.UTF8);
                        string Tmp = FilePath + ".tmp";

                        File.WriteAllLines(Tmp, Lines.Skip(Lines.Length / 2), Encoding.UTF8);
                        File.Replace(Tmp, FilePath, null);
                    }
                }
            }
            catch (Exception x) { Program.Logger?.Warn($"Activity log write failed: {x.Message}"); }
        }

        // Newest first.
        public static List<string> ReadNewestFirst()
        {
            try
            {
                lock (FileLock)
                    return File.Exists(FilePath) ? File.ReadAllLines(FilePath, Encoding.UTF8).Reverse().ToList() : new List<string>();
            }
            catch { return new List<string>(); }
        }

        public static void Clear()
        {
            try { lock (FileLock) if (File.Exists(FilePath)) File.Delete(FilePath); }
            catch (Exception x) { Program.Logger?.Warn($"Activity log clear failed: {x.Message}"); }
        }
    }
}
