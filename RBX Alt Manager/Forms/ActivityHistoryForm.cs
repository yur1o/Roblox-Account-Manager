using RBX_Alt_Manager.Classes;
using System;
using System.Drawing;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Forms
{
    // Read-only viewer for ActivityLog.txt, newest first.
    public class ActivityHistoryForm : Form
    {
        private readonly RichTextBox Box = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9f) };
        private readonly Button ClearButton = new Button { Text = "Clear History", Width = 110, Height = 25 };
        private readonly Button CloseButton = new Button { Text = "Close", Width = 80, Height = 25 };
        private readonly Panel ButtonBar = new Panel { Dock = DockStyle.Bottom, Height = 37 };

        public ActivityHistoryForm()
        {
            AccountManager.SetDarkBar(Handle);

            Text = "Activity History";
            Size = new Size(760, 420);
            StartPosition = FormStartPosition.CenterParent;
            ShowIcon = false;

            ClearButton.Location = new Point(8, 6);
            CloseButton.Location = new Point(126, 6);
            ButtonBar.Controls.Add(ClearButton);
            ButtonBar.Controls.Add(CloseButton);
            Controls.Add(Box);
            Controls.Add(ButtonBar);

            ClearButton.Click += (s, e) =>
            {
                if (Dialogs.Show(this, "Delete the whole activity history? This can't be undone.", "Clear History", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

                ActivityLog.Clear();
                Reload();
            };
            CloseButton.Click += (s, e) => Close();

            this.Rescale();
            ApplyTheme();
            Reload();
        }

        public void Reload()
        {
            var Lines = ActivityLog.ReadNewestFirst();

            Box.Text = Lines.Count == 0 ? (ActivityLog.Enabled ? "Nothing recorded yet." : "Activity history is turned off in Settings.") : string.Join("\n", Lines);
        }

        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;
            Box.BackColor = ThemeEditor.TextBoxesBackground;
            Box.ForeColor = ThemeEditor.TextBoxesForeground;

            foreach (Button b in new[] { ClearButton, CloseButton })
            {
                b.FlatStyle = ThemeEditor.ButtonStyle;
                b.FlatAppearance.BorderColor = ThemeEditor.ButtonsBorder;
                b.BackColor = ThemeEditor.ButtonsBackground;
                b.ForeColor = ThemeEditor.ButtonsForeground;
            }
        }
    }
}
