using Ryujinx.Ava.Common.Locale;
using Ryujinx.Ava.UI.Helpers;
using System;
using System.Threading.Tasks;

namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// </summary>
    public static class OpenPakUpdate
    {
        private const string DefaultReleasesUrl = "https://github.com/OpenPakNetwork/Ryujinx-OpenPak/releases/latest";

        /// <summary>Shows the blocking mandatory-update dialog and EXITS the app. Call on the UI thread.</summary>
        public static async Task ShowMandatoryUpdateAsync()
        {
            string url = OpenPakBeta.ForceUpdateUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                url = DefaultReleasesUrl;
            }

            // Localised through the normal locale system: a hand-rolled `fr ? ... : ...`
            // toggle used to live here, which gave every non-French player English even
            // though the emulator ships 20 languages.
            string primary   = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateDialogPrimary];
            string secondary = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateDialogSecondary];
            string accept    = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateDialogAccept];
            string quit      = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateDialogQuit];
            string title     = LocaleManager.Instance[LocaleKeys.Dialog_OpenPak_UpdateDialogTitle];

            UserResult res = await ContentDialogHelper.CreateInfoDialog(primary, secondary, accept, quit, title);

            if (res == UserResult.Ok)
            {
                try { Ryujinx.Common.Helper.OpenHelper.OpenUrl(url); } catch { /* best-effort */ }
            }

            Environment.Exit(0);
        }
    }
}
