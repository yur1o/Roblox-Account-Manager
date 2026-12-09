using RBX_Alt_Manager.Forms;
using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager
{
    public partial class ImportForm : Form
    {
        public ImportForm()
        {
            AccountManager.SetDarkBar(Handle);

            InitializeComponent();
            this.Rescale();
        }

        public void ApplyTheme()
        {
            BackColor = ThemeEditor.FormsBackground;
            ForeColor = ThemeEditor.FormsForeground;

            foreach (Control control in this.Controls)
            {
                if (control is Button || control is CheckBox)
                {
                    if (control is Button)
                    {
                        Button b = control as Button;
                        b.FlatStyle = ThemeEditor.ButtonStyle;
                        b.FlatAppearance.BorderColor = ThemeEditor.ButtonsBorder;
                    }

                    if (!(control is CheckBox)) control.BackColor = ThemeEditor.ButtonsBackground;
                    control.ForeColor = ThemeEditor.ButtonsForeground;
                }
                else if (control is TextBox || control is RichTextBox)
                {
                    if (control is Classes.BorderedTextBox)
                    {
                        Classes.BorderedTextBox b = control as Classes.BorderedTextBox;
                        b.BorderColor = ThemeEditor.TextBoxesBorder;
                    }

                    if (control is Classes.BorderedRichTextBox)
                    {
                        Classes.BorderedRichTextBox b = control as Classes.BorderedRichTextBox;
                        b.BorderColor = ThemeEditor.TextBoxesBorder;
                    }

                    control.BackColor = ThemeEditor.TextBoxesBackground;
                    control.ForeColor = ThemeEditor.TextBoxesForeground;
                }
                else if (control is Label)
                {
                    control.BackColor = ThemeEditor.LabelTransparent ? Color.Transparent : ThemeEditor.LabelBackground;
                    control.ForeColor = ThemeEditor.LabelForeground;
                }
                else if (control is ListBox)
                {
                    control.BackColor = ThemeEditor.ButtonsBackground;
                    control.ForeColor = ThemeEditor.ButtonsForeground;
                }
            }
        }

        private void ImportForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            Hide();
        }

        private CancellationTokenSource ImportCancel;

        // While an import runs this button becomes "Cancel", which stops after the current item.
        private async void ImportButton_Click(object sender, EventArgs e)
        {
            if (ImportCancel != null)
            {
                ImportCancel.Cancel();
                ImportButton.Enabled = false;

                return;
            }

            string[] List = Accounts.Text.Split('\n').Select(Line => Line.Trim()).Where(Line => Line.Length > 0).ToArray();

            if (List.Length == 0) return;

            string Caption = label1.Text;
            int Done = 0;

            Accounts.Text = string.Empty;
            Accounts.ReadOnly = true;
            ImportButton.Text = "Cancel";

            using (ImportCancel = new CancellationTokenSource())
            {
                CancellationToken Token = ImportCancel.Token;

                Done = await AccountManager.ImportCookies(List,
                    OnStart: Index => label1.Text = $"Importing {Index} / {List.Length}",
                    OnDone: (Index, NewAccount, Error) => Accounts.AppendText(NewAccount != null ? $"Added {NewAccount.Username}\r\n" : $"Failed to add an account: {Error}\r\n"),
                    Token: Token);

                if (Done < List.Length)
                    Accounts.AppendText($"Cancelled, {List.Length - Done} of {List.Length} not imported\r\n");
            }

            ImportCancel = null;
            Accounts.ReadOnly = false;
            label1.Text = Caption;
            ImportButton.Text = "Import";
            ImportButton.Enabled = true;
        }
    }
}