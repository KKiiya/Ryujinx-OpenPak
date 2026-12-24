using Ryujinx.Common.Logging;
using System;
using System.Collections.Generic;

namespace Ryujinx.HLE.HOS
{
    /// <summary>
    /// [OpenPak] NPLN patches used when no signed catalog patch (see NplnPatchCatalog) is stored for a build.
    /// NPLN games carry their own TLS client, which only trusts Nintendo's servers: these make it accept
    /// the certificate of the OpenPak server, and its name. They do not check or change the game version.
    /// Only the loaded copy of the game changes. A build ID identifies one exact program.
    /// </summary>
    internal static class NplnBuiltInPatches
    {
        /// <param name="Offset">Offset in the program, without the 0x100-byte NSO header</param>
        /// <param name="Patched">The new instruction</param>
        /// <param name="Original">The instruction expected there, or null if it was never recorded</param>
        private readonly record struct Write(int Offset, uint Patched, uint? Original = null);

        private const uint Nop = 0xD503201F;
        private const uint MovW20Zero = 0x2A1F03F4;

        // The game accepts the certificate: LDRB W10,[X21,#0x38] -> MOV W10,#1.
        private const uint LoadVerifyOption = 0x3940E2AA;
        private const uint MovW10One = 0x5280002A;

        private static readonly Write _splatoon3Certificate = new(0x157A20, MovW10One, LoadVerifyOption);

        private static readonly Write[] _splatoon3 =
        [
            _splatoon3Certificate,
            new(0x14E0B0, Nop, 0x340002C0),        // CBZ W0,+88
            new(0x14DC80, MovW20Zero, 0x2A0003F4), // MOV W20,W0
        ];

        private static readonly Write[] _scarletViolet =
        [
            new(0x1FEEA0, MovW10One, LoadVerifyOption),
            new(0x1FE4B4, Nop),
            new(0x1FE558, Nop),
        ];

        private static readonly Dictionary<string, Write[]> _patches = new()
        {
            // Splatoon 3: 11.x builds, then 12.0.0 and 12.0.1.
            ["6830B3A12406CB4716FEC5ADDC35D3E2DC92D212"] = _splatoon3,
            ["28C4287AEE36F7499DA60F3E68B54C70DA382D75"] = _splatoon3,
            ["726D2B882DD9EF10F4A9D73EED088740630FB6C8"] = [_splatoon3Certificate],
            ["6CBB16698653E1AF3C3A7602164819BB3750866B"] = _splatoon3,
            ["90550D9101B015325E1A1C2D4195ADB462422D52"] = _splatoon3,

            // Super Mario Bros. Wonder 1.2.1
            ["FF773E90972D544EB79406EAA65396D53C43EFB9"] =
            [
                new(0xB03528, MovW10One, LoadVerifyOption),
                new(0xB02BBC, Nop, 0x35000400), // CBNZ W0,0xB02C3C
                new(0xB02AA4, Nop, 0x54000DC1), // B.NE 0xB02C5C
            ],

            // Super Mario Party Jamboree 2.3.0
            ["D70CE1726C979E45ED4200E9C2B23B2A258FDC18"] = [new(0xAD38BC, MovW10One, LoadVerifyOption)],

            // Pokémon Violet and Pokémon Scarlet 4.0.0
            ["709BFD66115298640155FCC4979DBA151C7CC79A"] = _scarletViolet,
            ["421C5411B487EB4D049DD065FEC9547773E8E598"] = _scarletViolet,

            // Pokémon Legends: Z-A 2.0.2
            ["B1F12FD919EAE86AB8A978317677E64BCE443D1F"] =
            [
                new(0x203B3C0, MovW10One, LoadVerifyOption),
                new(0x203A9B8, Nop),
                new(0x203AABC, Nop),
            ],

            // Monster Hunter Rise 16.0.2
            ["C9A3DD7702075ECD90101F45553895822804D38F"] =
            [
                new(0x2033B04, MovW10One),
                new(0x2032E28, Nop),
                new(0x2032EE8, Nop),
            ],

            // Overcooked! 2 1.0.19
            ["616640F27B9362502D1CE10BF01EB9A6"] =
            [
                new(0x62F870, MovW10One),
                new(0x71A610, Nop),
                new(0x71A1E0, MovW20Zero),
            ],

            // Nintendo 64 - Nintendo Classics 4.2.0
            ["44EFA84EE9C32B466EA27215D3D91DFD0EBAE625"] =
            [
                new(0x29DAE0, MovW10One),
                new(0x294170, Nop),
                new(0x293D40, MovW20Zero),
            ],

            // METAL GEAR SOLID: Peace Walker - Master Collection
            ["BCA1A793E41A4836EF3C03286B18E816EEC62338"] =
            [
                new(0xB2A0C0, MovW10One),
                new(0xB20750, Nop),
                new(0xB20320, MovW20Zero),
            ],
        };

        /// <summary>
        /// Applies the patch of a build to its loaded program.
        /// </summary>
        /// <returns>True if the patch was applied, false if there is none or the program is not the expected one</returns>
        public static bool TryApply(string buildId, Span<byte> program)
        {
            if (!_patches.TryGetValue(buildId, out Write[] writes))
            {
                return false;
            }

            foreach (Write write in writes)
            {
                if (write.Offset + sizeof(uint) > program.Length)
                {
                    Logger.Error?.Print(LogClass.ModLoader, $"[OpenPak] NPLN: built-in patch not applied to build {buildId}, the program ends before 0x{write.Offset:X}");

                    return false;
                }

                uint found = BitConverter.ToUInt32(program[write.Offset..]);

                if (write.Original == null)
                {
                    // Noted for reports, so that the expected instruction can be added above.
                    Logger.Info?.Print(LogClass.ModLoader, $"[OpenPak] NPLN: build {buildId} has 0x{found:X8} at 0x{write.Offset:X}");
                }
                else if (found != write.Original)
                {
                    Logger.Error?.Print(LogClass.ModLoader, $"[OpenPak] NPLN: built-in patch not applied to build {buildId}, 0x{found:X8} at 0x{write.Offset:X} instead of 0x{write.Original:X8}");

                    return false;
                }
            }

            foreach (Write write in writes)
            {
                BitConverter.TryWriteBytes(program[write.Offset..], write.Patched);
            }

            Logger.Info?.Print(LogClass.ModLoader, $"[OpenPak] NPLN: built-in patch applied to build {buildId}");

            return true;
        }
    }
}
