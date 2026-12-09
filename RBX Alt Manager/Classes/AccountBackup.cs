using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    // .rambak = ASCII magic + format version + the app's password-mode encryption (Argon2 + SecretBox, Cryptography.Encrypt) of the accounts JSON.
    public static class AccountBackup
    {
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("RAMBACKUP");
        private const byte Version = 1;

        public class BackupException : Exception { public BackupException(string Message) : base(Message) { } }

        public static void Write(string Path, IEnumerable<Account> Accounts, string Password)
        {
            byte[] Body = Cryptography.Encrypt(JsonConvert.SerializeObject(Accounts.ToArray()), Encoding.UTF8.GetBytes(Password));
            byte[] File_ = Magic.Concat(new[] { Version }).Concat(Body).ToArray();
            string Tmp = Path + ".tmp";

            File.WriteAllBytes(Tmp, File_);

            if (File.Exists(Path)) File.Replace(Tmp, Path, null); else File.Move(Tmp, Path);
        }

        // Throws BackupException with a user-facing message; nothing is touched on failure.
        public static List<Account> Read(string Path, string Password)
        {
            byte[] Data;

            try { Data = File.ReadAllBytes(Path); }
            catch (Exception x) { throw new BackupException($"Couldn't read the file: {x.Message}"); }

            if (Data.Length < Magic.Length + 1 || !Data.Take(Magic.Length).SequenceEqual(Magic))
                throw new BackupException("This is not a Roblox Account Manager backup file.");

            if (Data[Magic.Length] != Version)
                throw new BackupException("This backup was made by a different version of the program and can't be read.");

            string Json;

            try { Json = Encoding.UTF8.GetString(Cryptography.Decrypt(Data.Skip(Magic.Length + 1).ToArray(), Encoding.UTF8.GetBytes(Password))); }
            catch { throw new BackupException("Wrong password, or the backup file is damaged or incomplete."); }

            try
            {
                List<Account> Accounts = JsonConvert.DeserializeObject<List<Account>>(Json);

                if (Accounts == null) throw new Exception();

                return Accounts.Where(a => a != null && !string.IsNullOrEmpty(a.SecurityToken) && a.UserID > 0).ToList();
            }
            catch { throw new BackupException("The backup decrypted but its contents are not valid."); }
        }
    }
}
