using Avalonia.Media;
using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using Ryujinx.Common.Configuration;
using System;
using System.Threading.Tasks;

namespace Ryujinx.Ava.UI.Windows
{
    /// <summary>
    /// what they type plus the tail of the emulator log (OpenPakApi.SendReportAsync reads it),
    /// so a report lands in the admin inbox with the actual session log rather than a screenshot.
    /// </summary>
    public partial class OpenPakReportWindow : StyleableAppWindow
    {
        private bool _sending;

        public static void Open(string errorCode = null)
        {
            OpenPakReportWindow window = new();

            if (!string.IsNullOrEmpty(errorCode))
            {
                window.ErrorCodeBox.Text = errorCode;
            }

            window.Show(RyujinxApp.MainWindow);
        }

        public OpenPakReportWindow() : base(useCustomTitleBar: true, 37)
        {
            Title = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ReportTitle];

            InitializeComponent();

            CancelButton.Click += (_, _) => Close();
            SendButton.Click += async (_, _) => await Send();
        }

        private async Task Send()
        {
            if (_sending)
            {
                return;
            }

            // than send an empty row to the inbox.
            if (string.IsNullOrWhiteSpace(ErrorCodeBox.Text) && string.IsNullOrWhiteSpace(CommentBox.Text))
            {
                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ReportEmpty], ok: false);

                return;
            }

            if (!OpenPakAccount.IsLinked)
            {
                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ReportNeedsAccount], ok: false);

                return;
            }

            _sending = true;
            SendButton.IsEnabled = false;
            ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ReportSending], ok: true);

            // than the log. SendReportAsync always reads the log, so honour the choice here by
            // telling it not to when the player opted out.
            (bool ok, string message) = AttachLogCheck.IsChecked == true
                ? await OpenPakApi.SendReportAsync(ErrorCodeBox.Text?.Trim(), CommentBox.Text?.Trim())
                : await OpenPakApi.SendReportAsync(ErrorCodeBox.Text?.Trim(), CommentBox.Text?.Trim(), attachLog: false);

            if (ok)
            {
                ShowStatus(LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_ReportSent], ok: true);

                // Leave the confirmation up briefly, then close on its own.
                await Task.Delay(1400);
                Close();

                return;
            }

            _sending = false;
            SendButton.IsEnabled = true;
            ShowStatus(message, ok: false);
        }

        private void ShowStatus(string text, bool ok)
        {
            StatusText.Text = text;
            StatusText.Foreground = Brush.Parse(ok ? "#3EE8C8" : "#E8833E");
            StatusText.IsVisible = !string.IsNullOrEmpty(text);
        }
    }
}
