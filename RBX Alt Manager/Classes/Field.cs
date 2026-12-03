using System;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    public partial class Field : UserControl
    {
        Account account;
        string FieldName;
        string FieldValue;

        public Field(Account account, string Field, string Value)
        {
            InitializeComponent();

            this.account = account;
            FieldName = Field;
            FieldValue = Value;
        }

        /// <summary>The proxy field is shown redacted (host:port), so it must not be saved back from here; use the Proxy menu.</summary>
        private bool IsProxyField => FieldName == AccountBrowser.ProxyFieldName;

        private void Field_Load(object sender, EventArgs e)
        {
            FieldBox.Text = FieldName;
            ValueBox.Text = FieldValue;

            if (IsProxyField)
            {
                FieldBox.ReadOnly = true;
                ValueBox.ReadOnly = true;
            }
        }

        private void Delete_Click(object sender, EventArgs e)
        {
            Parent.Controls.Remove(this);

            account.RemoveField(FieldBox.Text);
        }

        private void ValueBox_KeyPress(object sender, KeyPressEventArgs e)
        {
            TextBox ValueBox = sender as TextBox;

            if (e.KeyChar == 13)
            {
                if (IsProxyField)
                {
                    MessageBox.Show("Change this account's proxy from the Proxy menu (right-click the account).", "Account Fields", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                if (FieldBox.Text != FieldName)
                {
                    account.RemoveField(FieldName);

                    FieldName = FieldBox.Text;
                }

                account.SetField(FieldBox.Text, ValueBox.Text);

                (FindForm() as AccountFields)?.FlashGreen();
            }
        }
    }
}
