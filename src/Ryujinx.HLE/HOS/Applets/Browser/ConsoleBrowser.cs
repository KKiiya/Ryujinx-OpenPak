using LibHac.Ncm;
using LibHac.Tools.FsSystem.NcaUtils;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.FileSystem;
using Ryujinx.HLE.HOS.Services.Am.AppletAE;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Ryujinx.HLE.HOS.Applets.Browser
{
    /// <summary>
    /// A page shown by the web browser of the console itself, run from the firmware, for the HOME Menu or
    /// for a game.
    /// </summary>
    internal sealed class ConsoleBrowser : IDisposable
    {
        // The browser of the web applet. 010000000000100A, its title before firmware 22, is an empty
        // program there that ends at once.
        private const ulong BrowserProgramId = 0x0100000000001043;

        private const int ArgumentsSize = 0x2000;
        private const int UrlSize = 0xC00;
        private const int WhitelistSize = 0x1000;
        private const uint WebAppletVersion = 0x80000;

        private readonly RealApplet _applet;

        private ConsoleBrowser(RealApplet applet)
        {
            _applet = applet;
        }

        private static string FindProgram(Switch device)
        {
            string path = device.System.ContentManager.GetInstalledContentPath(BrowserProgramId, StorageId.BuiltInSystem, NcaContentType.Program);

            return string.IsNullOrEmpty(path) ? null : VirtualFileSystem.SwitchPathToSystemPath(path);
        }

        /// <summary>
        /// True if a page asked for by this process can be shown by the browser of the console.
        /// </summary>
        public static bool IsAvailable(Switch device, ulong callerPid)
        {
            return callerPid != 0 && device.Processes.TryGetProcess(callerPid, out _) && FindProgram(device) != null;
        }

        /// <summary>
        /// Opens a page. Disposing what is returned closes it.
        /// </summary>
        /// <param name="forwarded">Arguments of the caller to give to the browser as they are, null if there are none</param>
        /// <param name="onClosed">Called once the browser is over, however it ended</param>
        /// <returns>The page, or null if the browser can't be used for this caller</returns>
        public static ConsoleBrowser TryOpen(Switch device, ulong callerPid, string url, IEnumerable<BrowserArgument> forwarded, Action onClosed)
        {
            if (!IsAvailable(device, callerPid) || Encoding.UTF8.GetByteCount(url) >= UrlSize)
            {
                return null;
            }

            AppletSession normal = new();
            AppletSession interactive = new();

            CommonArguments common = new()
            {
                Version = 1,
                StructureSize = (uint)Marshal.SizeOf<CommonArguments>(),
                AppletVersion = WebAppletVersion,
            };

            normal.Push(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref common, 1)).ToArray());
            normal.Push(BuildArguments(url, forwarded));

            RealApplet applet = new()
            {
                AppletId = AppletId.LibAppletWeb,
                Mode = LibraryAppletMode.AllForeground,
                CallerPid = callerPid,
                Normal = normal.GetConsumer(),
                Interactive = interactive.GetConsumer(),
                OnExited = onClosed,
            };

            Logger.Info?.Print(LogClass.ServiceAm, "[OpenPak][webapplet] page opened in the browser of the console");

            RealAppletManager.Start(device, applet, FindProgram(device));

            return new ConsoleBrowser(applet);
        }

        private static byte[] BuildArguments(string url, IEnumerable<BrowserArgument> forwarded)
        {
            byte[] arguments = new byte[ArgumentsSize];
            int position = Marshal.SizeOf<WebArgHeader>();
            ushort count = 0;

            void Add(WebArgTLVType type, int size, ReadOnlySpan<byte> value)
            {
                WebArgTLV tlv = new() { Type = (ushort)type, Size = (ushort)size };

                MemoryMarshal.Write(arguments.AsSpan(position), in tlv);
                position += Marshal.SizeOf<WebArgTLV>();
                value.CopyTo(arguments.AsSpan(position, size));
                position += size;
                count++;
            }

            Add(WebArgTLVType.InitialURL, UrlSize, Encoding.UTF8.GetBytes(url));
            Add(WebArgTLVType.Whitelist, WhitelistSize, "^http"u8);
            Add(WebArgTLVType.LeftStickMode, sizeof(uint), [1]); // moves between the links first
            Add(WebArgTLVType.FooterEnabled, sizeof(byte), [1]);
            Add(WebArgTLVType.UnknownFlag0x14, sizeof(byte), [1]);
            Add(WebArgTLVType.UnknownFlag0x15, sizeof(byte), [1]);
            Add(WebArgTLVType.BootDisplayKind, sizeof(uint), [0]);

            foreach (BrowserArgument argument in forwarded ?? [])
            {
                Add(argument.Type, argument.Value.Length, argument.Value);
            }

            WebArgHeader header = new() { Count = count, ShimKind = ShimKind.Web };

            MemoryMarshal.Write(arguments, in header);

            return arguments;
        }

        public void Dispose()
        {
            if (!_applet.Exited)
            {
                RealAppletManager.RequestFinish(_applet);
            }
        }
    }
}
