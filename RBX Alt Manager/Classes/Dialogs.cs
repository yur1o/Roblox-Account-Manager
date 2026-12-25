using Microsoft.WindowsAPICodePack.Dialogs;
using RBX_Alt_Manager.Forms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    // The one place the app asks the user something. With the modern window up the question is an in-page modal (UI/app.js, "dialog" event);
    // otherwise it is the classic MessageBox / TaskDialog. Call sites keep MessageBox's shape: Show(...) returns a DialogResult.
    // Safe from any thread (marshalled to the UI thread). Never hangs: if the page does not answer it falls back to the classic box.
    public static class Dialogs
    {
        public const string RememberText = "Don't show this again and remember my choice";

        public sealed class Request
        {
            public string Title, Heading, Text, Remember;
            public MessageBoxButtons Buttons = MessageBoxButtons.OK;
            public MessageBoxIcon Icon = MessageBoxIcon.None;
            public IWin32Window Owner;
            public bool DefaultNo; // Yes/No questions that destroy something: focus starts on No
        }

        public struct Answer { public DialogResult Result; public bool Remember; }

        // ---- MessageBox-shaped entry points ----

        public static DialogResult Show(string Text, string Caption = "", MessageBoxButtons Buttons = MessageBoxButtons.OK, MessageBoxIcon Icon = MessageBoxIcon.None) =>
            Ask(new Request { Title = Caption, Text = Text, Buttons = Buttons, Icon = Icon }).Result;

        public static DialogResult Show(IWin32Window Owner, string Text, string Caption = "", MessageBoxButtons Buttons = MessageBoxButtons.OK, MessageBoxIcon Icon = MessageBoxIcon.None) =>
            Ask(new Request { Owner = Owner, Title = Caption, Text = Text, Buttons = Buttons, Icon = Icon }).Result;

        public static void Info(string Text, string Title = "Roblox Account Manager") => Show(Text, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        public static void Warn(string Text, string Title = "Roblox Account Manager") => Show(Text, Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        public static void Error(string Text, string Title = "Roblox Account Manager") => Show(Text, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);

        public static bool YesNo(string Text, string Title = "Roblox Account Manager", MessageBoxIcon Icon = MessageBoxIcon.Warning) =>
            Show(Text, Title, MessageBoxButtons.YesNo, Icon) == DialogResult.Yes;

        public static DialogResult YesNoCancel(string Text, string Title = "Roblox Account Manager", MessageBoxIcon Icon = MessageBoxIcon.Question) =>
            Show(Text, Title, MessageBoxButtons.YesNoCancel, Icon);

        // Yes/No with a bold instruction line and an optional "remember my choice" box (stored in the Prompts INI section by a hash of the wording).
        public static bool YesNoRemember(string Caption, string Instruction, string Text, bool CanSave = true, bool SaveIfNo = true)
        {
            string Hash = Utilities.MD5($"{Caption}.{Instruction}.{Text}");

            if (CanSave && AccountManager.Prompts.Exists(Hash))
                return AccountManager.Prompts.Get<bool>(Hash);

            Answer A = Ask(new Request { Title = Caption, Heading = Instruction, Text = Text, Buttons = MessageBoxButtons.YesNo, Icon = MessageBoxIcon.Warning, Remember = CanSave ? RememberText : null });
            bool Yes = A.Result == DialogResult.Yes;

            if (CanSave && A.Remember && (SaveIfNo || Yes))
            {
                AccountManager.Prompts.Set(Hash, Yes ? "true" : "false");
                AccountManager.IniSettings.Save("RAMSettings.ini");
            }

            return Yes;
        }

        // ---- core ----

        public static Answer Ask(Request R)
        {
            AccountManager AM = AccountManager.Instance;

            if (AM != null && AM.IsHandleCreated && AM.InvokeRequired)
            {
                Answer Result = default;

                try { AM.Invoke((Action)(() => Result = Ask(R))); return Result; }
                catch (InvalidOperationException) { } // the app is closing: show the classic box on this thread
            }

            if (R.Owner is Form F && F != AM && !(F is ModernShell)) return Classic(R); // a classic-only window (login browser, updater...) is in front: ask there

            return TryModern(R, out Answer A) ? A : Classic(R);
        }

        private static Answer Classic(Request R)
        {
            if (R.Heading != null && R.Buttons == MessageBoxButtons.YesNo && TaskDialog.IsPlatformSupported)
            {
                TaskDialog Dialog = new TaskDialog
                {
                    Caption = R.Title,
                    InstructionText = R.Heading,
                    Text = R.Text,
                    FooterCheckBoxText = R.Remember,
                    StandardButtons = TaskDialogStandardButtons.Yes | TaskDialogStandardButtons.No
                };

                TaskDialogResult DR = Dialog.Show();

                return new Answer { Result = DR == TaskDialogResult.Yes ? DialogResult.Yes : DialogResult.No, Remember = Dialog.FooterCheckBoxChecked == true };
            }

            string Body = R.Heading != null ? $"{R.Heading}\n{R.Text}" : R.Text;

            MessageBoxDefaultButton Default = R.DefaultNo ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1;

            return new Answer { Result = R.Owner != null ? MessageBox.Show(R.Owner, Body, R.Title, R.Buttons, R.Icon, Default) : MessageBox.Show(Body, R.Title, R.Buttons, R.Icon, Default) };
        }

        // ---- in-page modal ----

        private sealed class Pending { public bool Acked, Done, Remember; public string Button; public string[] Valid; }

        private static readonly Dictionary<int, Pending> Waiting = new Dictionary<int, Pending>(); // UI thread only
        private static int NextId;

        [DllImport("user32.dll")] private static extern bool WaitMessage();

        private const int AckSeconds = 3; // the page confirms it is showing the dialog; silence for this long means it is gone or stuck

        private static (string Id, string Label, DialogResult Result)[] Buttons(MessageBoxButtons B)
        {
            switch (B)
            {
                case MessageBoxButtons.OKCancel: return new[] { ("ok", "OK", DialogResult.OK), ("cancel", "Cancel", DialogResult.Cancel) };
                case MessageBoxButtons.YesNo: return new[] { ("yes", "Yes", DialogResult.Yes), ("no", "No", DialogResult.No) };
                case MessageBoxButtons.YesNoCancel: return new[] { ("yes", "Yes", DialogResult.Yes), ("no", "No", DialogResult.No), ("cancel", "Cancel", DialogResult.Cancel) };
                case MessageBoxButtons.RetryCancel: return new[] { ("retry", "Retry", DialogResult.Retry), ("cancel", "Cancel", DialogResult.Cancel) };
                case MessageBoxButtons.AbortRetryIgnore: return new[] { ("abort", "Abort", DialogResult.Abort), ("retry", "Retry", DialogResult.Retry), ("ignore", "Ignore", DialogResult.Ignore) };
                default: return new[] { ("ok", "OK", DialogResult.OK) };
            }
        }

        private static string Clean(string S, int Max)
        {
            S = RedactingPatternLayout.Redact(S ?? string.Empty);

            return S.Length > Max ? S.Substring(0, Max) + "…" : S;
        }

        // Called by the bridge (UI thread) when the page shows / answers a dialog.
        internal static void OnShown(int Id) { if (Waiting.TryGetValue(Id, out Pending P)) P.Acked = true; }

        internal static bool OnAnswer(int Id, string Button, bool Remember)
        {
            if (!Waiting.TryGetValue(Id, out Pending P) || P.Done || !P.Valid.Contains(Button)) return false;

            P.Button = Button;
            P.Remember = Remember;
            P.Acked = P.Done = true;

            return true;
        }

        // The window is being closed: every open question gets its Escape answer, so none of them comes back as a classic box on the way out.
        internal static void CancelAll(ModernShell Shell)
        {
            foreach (var Item in Waiting.Where(w => !w.Value.Done).ToList())
            {
                Item.Value.Button = new[] { "cancel", "no", "ignore", "ok" }.FirstOrDefault(Item.Value.Valid.Contains) ?? Item.Value.Valid[0];
                Item.Value.Acked = Item.Value.Done = true;
                Shell.PostEvent("dialogClose", new { id = Item.Key });
            }
        }

        // Shows the modal in the page and runs a nested message loop until it is answered. The loop (DoEvents + WaitMessage) keeps the UI thread pumping,
        // which is what delivers WebView2's reply; a modal ShowDialog is not used because it would disable the very window that hosts the page.
        private static bool TryModern(Request R, out Answer Result)
        {
            Result = default;

            ModernShell Shell = AccountManager.Instance?.ModernHost;

            if (Shell == null || !Shell.PageReady) return false;

            var Choices = Buttons(R.Buttons);
            int Id = ++NextId;
            Pending P = new Pending { Valid = Choices.Select(c => c.Id).ToArray() };

            Waiting[Id] = P;

            try
            {
                if (Shell.WindowState == FormWindowState.Minimized) Shell.WindowState = FormWindowState.Normal;

                Shell.Activate();
                Shell.PostEvent("dialog", new
                {
                    id = Id,
                    title = Clean(R.Title, 200),
                    heading = R.Heading == null ? null : Clean(R.Heading, 400),
                    text = Clean(R.Text, 6000),
                    icon = R.Icon == MessageBoxIcon.Error ? "error" : R.Icon == MessageBoxIcon.Warning ? "warn" : R.Icon == MessageBoxIcon.Question ? "question" : R.Icon == MessageBoxIcon.Information ? "info" : "none",
                    remember = R.Remember,
                    focus = R.DefaultNo ? "no" : null,
                    buttons = Choices.Select(c => new { id = c.Id, label = c.Label }),
                    cancel = new[] { "cancel", "no", "ignore", "ok" }.FirstOrDefault(i => P.Valid.Contains(i)) // what Escape answers
                });

                DateTime Start = DateTime.UtcNow;

                using (System.Windows.Forms.Timer Wake = new System.Windows.Forms.Timer { Interval = 250 }) // WM_TIMER wakes WaitMessage so the checks below run
                {
                    Wake.Tick += (s, e) => { };
                    Wake.Start();

                    while (!P.Done)
                    {
                        if (Shell.IsDisposed || !Shell.IsHandleCreated || !Shell.Visible) return false;
                        if (!P.Acked && (DateTime.UtcNow - Start).TotalSeconds > AckSeconds) return false;

                        Application.DoEvents();

                        if (!P.Done) WaitMessage();
                    }
                }

                DialogResult Picked = Choices.First(c => c.Id == P.Button).Result;

                Result = new Answer { Result = Picked, Remember = P.Remember };

                return true;
            }
            catch (Exception x)
            {
                Program.Logger.Warn($"In-page dialog failed, using the classic box: {x.GetType().Name}: {x.Message}");

                return false;
            }
            finally
            {
                Waiting.Remove(Id);

                if (!P.Done) try { Shell.PostEvent("dialogClose", new { id = Id }); } catch { }
            }
        }
    }
}
