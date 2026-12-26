using System;
using System.Diagnostics;
using System.Drawing;
using System.Net.Mail;
using System.Windows.Forms;

namespace IntercomRecorder
{
    internal sealed class EmailSettingsForm : Form
    {
        private readonly CheckBox enabled = new CheckBox(), tls = new CheckBox();
        private readonly ComboBox provider = new ComboBox();
        private readonly TextBox host = new TextBox(), user = new TextBox(),
            password = new TextBox(), sender = new TextBox(), recipient = new TextBox();
        private readonly NumericUpDown port = new NumericUpDown(), cooldown = new NumericUpDown(),
            offline = new NumericUpDown();
        private readonly Button test = new Button();
        private readonly Panel googlePanel = new Panel(), smtpPanel = new Panel();
        private readonly Label userLabel, passwordLabel;
        private string googlePassword, smtpPassword;
        private int previousProvider;
        public EmailConfig Result { get; private set; }

        public EmailSettingsForm(EmailConfig original)
        {
            Text = "E-Mail-Benachrichtigung"; ClientSize = new Size(640, 495);
            MinimumSize = MaximumSize = Size;
            Font = new Font("Segoe UI", 9F); StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false;

            enabled.Text = "E-Mail-Benachrichtigungen einschalten";
            enabled.SetBounds(18, 16, 590, 27); enabled.Checked = original.Enabled;
            Controls.Add(enabled);

            LabelAt("Versand über", 18, 59, 150);
            provider.SetBounds(178, 55, 440, 27);
            provider.DropDownStyle = ComboBoxStyle.DropDownList;
            provider.Items.AddRange(new object[] { "Google-Konto (Gmail)", "Anderer SMTP-Server" });
            provider.SelectedIndex = original.Provider == "Google" ? 0 : 1;
            Controls.Add(provider);

            googlePanel.SetBounds(18, 99, 600, 132);
            googlePanel.BorderStyle = BorderStyle.FixedSingle;
            googlePanel.Controls.Add(new Label { Text = "Gmail richtet den Server automatisch ein (smtp.gmail.com, TLS).",
                Left = 15, Top = 13, Width = 565, Height = 23 });
            googlePanel.Controls.Add(new Label { Text = "Bitte ein Google-App-Passwort verwenden, nicht das normale Kontopasswort.",
                Left = 15, Top = 42, Width = 565, Height = 23 });
            LinkLabel link = new LinkLabel { Text = "Google-App-Passwort erstellen / verwalten",
                Left = 15, Top = 78, Width = 300, Height = 23 };
            link.LinkClicked += delegate { Process.Start("https://myaccount.google.com/apppasswords"); };
            googlePanel.Controls.Add(link);
            googlePanel.Controls.Add(new Label { Text = "Dafür muss die Bestätigung in zwei Schritten aktiviert sein.",
                Left = 15, Top = 102, Width = 565, Height = 23 });
            Controls.Add(googlePanel);

            smtpPanel.SetBounds(18, 99, 600, 132); smtpPanel.BorderStyle = BorderStyle.FixedSingle;
            smtpPanel.Controls.Add(new Label { Text = "SMTP-Server", Left = 15, Top = 16, Width = 145 });
            host.SetBounds(160, 12, 420, 26); host.Text = original.Host ?? ""; smtpPanel.Controls.Add(host);
            smtpPanel.Controls.Add(new Label { Text = "Port", Left = 15, Top = 54, Width = 145 });
            port.SetBounds(160, 50, 110, 26); port.Minimum = 1; port.Maximum = 65535;
            port.Value = Math.Max(1, Math.Min(65535, original.Port)); smtpPanel.Controls.Add(port);
            tls.Text = "TLS / STARTTLS"; tls.SetBounds(293, 50, 190, 26);
            tls.Checked = original.UseTls; smtpPanel.Controls.Add(tls);
            smtpPanel.Controls.Add(new Label { Text = "Absenderadresse", Left = 15, Top = 92, Width = 145 });
            sender.SetBounds(160, 88, 420, 26); sender.Text = original.Sender ?? "";
            smtpPanel.Controls.Add(sender); Controls.Add(smtpPanel);

            userLabel = LabelAt("Benutzername", 18, 249, 150);
            AddField(user, 245, original.Username);
            passwordLabel = LabelAt("Passwort", 18, 290, 150);
            AddField(password, 286, original.Password); password.UseSystemPasswordChar = true;
            googlePassword = original.Provider == "Google" ? original.Password : "";
            smtpPassword = original.Provider == "Google" ? "" : original.Password;
            previousProvider = provider.SelectedIndex;
            LabelAt("Empfängeradresse", 18, 331, 150);
            AddField(recipient, 327, original.Recipient);
            LabelAt("Pause je Ereignis (min)", 18, 372, 158);
            cooldown.SetBounds(178, 368, 110, 26); cooldown.Minimum = 0; cooldown.Maximum = 1440;
            cooldown.Value = Math.Max(0, Math.Min(1440, original.CooldownMinutes));
            Controls.Add(cooldown);
            LabelAt("Kamera-Ausfall melden nach (min)", 305, 372, 215);
            offline.SetBounds(520, 368, 98, 26); offline.Minimum = 0; offline.Maximum = 1440;
            offline.Value = Math.Max(0, Math.Min(1440, original.OfflineAlertMinutes));
            Controls.Add(offline);
            new ToolTip().SetToolTip(offline, "0 = keine E-Mail bei Kamera-Ausfall. Nach der Wiederverbindung folgt eine zweite Nachricht.");
            Label hint = new Label { Text = "Passwort im Windows-Tresor. Ereignisse werden je Kamera eingestellt.",
                Left = 18, Top = 407, Width = 595, Height = 22 }; Controls.Add(hint);

            test.Text = "Testmail senden"; test.SetBounds(18, 449, 140, 30);
            test.Click += delegate { SendTest(); }; Controls.Add(test);
            Button save = new Button { Text = "Speichern", Left = 410, Top = 449, Width = 100, Height = 30 };
            save.Click += delegate { Save(); }; Controls.Add(save);
            Button cancel = new Button { Text = "Abbrechen", Left = 518, Top = 449,
                Width = 100, Height = 30, DialogResult = DialogResult.Cancel }; Controls.Add(cancel);
            AcceptButton = save; CancelButton = cancel;
            provider.SelectedIndexChanged += delegate {
                if (previousProvider == 0) googlePassword = password.Text;
                else smtpPassword = password.Text;
                password.Text = provider.SelectedIndex == 0 ? googlePassword : smtpPassword;
                previousProvider = provider.SelectedIndex;
                UpdateProvider();
            };
            UpdateProvider();
        }

        private Label LabelAt(string value, int left, int top, int width)
        {
            Label label = new Label { Text = value, Left = left, Top = top, Width = width, Height = 24 };
            Controls.Add(label); return label;
        }

        private void AddField(TextBox field, int top, string value)
        {
            field.SetBounds(178, top, 440, 26); field.Text = value ?? ""; Controls.Add(field);
        }

        private void UpdateProvider()
        {
            bool google = provider.SelectedIndex == 0;
            googlePanel.Visible = google; smtpPanel.Visible = !google;
            userLabel.Text = google ? "Google-Adresse" : "Benutzername";
            passwordLabel.Text = google ? "App-Passwort" : "Passwort";
        }

        // Returns null and shows a message when the entries are incomplete.
        private EmailConfig Build(bool validate)
        {
            bool google = provider.SelectedIndex == 0;
            string account = user.Text.Trim();
            string from = google ? account : sender.Text.Trim();
            if (validate)
            {
                if ((!google && String.IsNullOrWhiteSpace(host.Text)) ||
                    String.IsNullOrWhiteSpace(from) || String.IsNullOrWhiteSpace(recipient.Text) ||
                    (google && (String.IsNullOrWhiteSpace(account) || String.IsNullOrWhiteSpace(password.Text))))
                { MessageBox.Show(this, "Bitte alle benötigten E-Mail-Angaben ausfüllen."); return null; }
                try
                {
                    new MailAddress(from);
                    new MailAddress(recipient.Text.Trim());
                }
                catch (FormatException)
                { MessageBox.Show(this, "Bitte gültige E-Mail-Adressen eingeben."); return null; }
            }
            return new EmailConfig { Enabled = enabled.Checked, Provider = google ? "Google" : "SMTP",
                Host = google ? "smtp.gmail.com" : host.Text.Trim(), Port = google ? 587 : (int)port.Value,
                UseTls = google || tls.Checked, Username = account, Password = password.Text,
                Sender = from, Recipient = recipient.Text.Trim(), CooldownMinutes = (int)cooldown.Value,
                OfflineAlertMinutes = (int)offline.Value };
        }

        private void Save()
        {
            EmailConfig result = Build(enabled.Checked);
            if (result == null) return;
            Result = result;
            DialogResult = DialogResult.OK;
        }

        // Sends with the values currently entered, also before they are saved.
        private async void SendTest()
        {
            EmailConfig settings = Build(true);
            if (settings == null) return;
            test.Enabled = false;
            test.Text = "Wird gesendet …";
            UseWaitCursor = true;
            try
            {
                await System.Threading.Tasks.Task.Run(() => EmailNotifier.Send(settings,
                    "Testnachricht der Kamera-Aufzeichnung",
                    "Diese Testnachricht bestätigt, dass die E-Mail-Einstellungen funktionieren.\r\nGesendet: " +
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\nServer: " + settings.Host + ":" + settings.Port));
                if (!IsDisposed)
                    MessageBox.Show(this, "Die Testmail wurde an " + settings.Recipient + " gesendet.", "E-Mail-Test",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                string detail = ex.InnerException == null ? ex.Message : ex.Message + " " + ex.InnerException.Message;
                if (!IsDisposed)
                    MessageBox.Show(this, "Die Testmail konnte nicht gesendet werden:\r\n\r\n" + detail +
                        (settings.Provider == "Google" ? "\r\n\r\nBei Gmail ein App-Passwort verwenden, nicht das Kontopasswort." : ""),
                        "E-Mail-Test", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                if (!IsDisposed)
                {
                    test.Enabled = true;
                    test.Text = "Testmail senden";
                    UseWaitCursor = false;
                }
            }
        }
    }
}
