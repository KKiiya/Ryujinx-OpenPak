using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Applets.Browser;
using Ryujinx.HLE.HOS.Services.Am.AppletAE;
using System;
using System.Diagnostics;

namespace Ryujinx.HLE.HOS.Applets.Nso
{
    /// <summary>
    /// [OpenPak, HOME Menu work] The "Nintendo Switch Online" entry of the HOME Menu. On a
    /// console it is a web page (the place where the profile picture is chosen from the icon
    /// collection); here it opens the OpenPak account page, where the same picture is
    /// composed, in the browser of the console (or of the computer without its firmware).
    /// </summary>
    internal class NsoApplet : IApplet
    {
        // The menu reads back a web return value of exactly this size.
        private const int ReturnValueSize = 0x2000;

        private readonly Horizon _system;

        /// <summary>The process that opens the entry.</summary>
        public ulong CallerPid { get; init; }

        /// <summary>False while the page is open.</summary>
        public bool Completed { get; private set; } = true;

        public event EventHandler AppletStateChanged;

        public NsoApplet(Horizon system)
        {
            _system = system;
        }

        public ResultCode Start(AppletSession normalSession, AppletSession interactiveSession)
        {
            string url = OpenPakEndpoint.Canonical + "/login";

            Completed = false;

            if (ConsoleBrowser.TryOpen(_system.Device, CallerPid, url, null, () => Complete(normalSession)) != null)
            {
                return ResultCode.Success; // the focus comes back to the caller with the end of the browser
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

                Logger.Info?.Print(LogClass.ServiceAm, $"[OpenPak] Nintendo Switch Online entry: opened {url}");
            }
            catch (Exception e)
            {
                Logger.Warning?.Print(LogClass.ServiceAm, $"[OpenPak] Nintendo Switch Online entry: could not open {url}: {e.Message}");
            }

            Complete(normalSession);
            _system.ReturnFocus();

            return ResultCode.Success;
        }

        private void Complete(AppletSession normalSession)
        {
            Completed = true;
            normalSession.Push(new byte[ReturnValueSize]);
            AppletStateChanged?.Invoke(this, null);
        }
    }
}
