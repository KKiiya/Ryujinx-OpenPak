using Ryujinx.Common.Logging;
using System;
using System.Runtime.InteropServices;

namespace Ryujinx.HLE.HOS
{
    /// <summary>
    /// [OpenPak] Finds the certificate option of the gRPC library inside NPLN games, for the builds that
    /// NplnPatchCatalog and NplnBuiltInPatches do not know. gRPC sets up its TLS client with
    /// <code>SSL_CTX_set_verify(context, SSL_VERIFY_PEER, options->skip_server_certificate_verification ? AcceptAll : Check)</code>
    /// compiled as
    /// <code>
    /// LDRB Wf,[Xn,#imm]        the option
    /// MOV  W1,#1               SSL_VERIFY_PEER
    /// CMP  Wf,#0
    /// CSEL X2,Check,AcceptAll,EQ
    /// BL   SSL_CTX_set_verify
    /// </code>
    /// where AcceptAll only returns 1. The load becomes MOV Wf,#1. Every part has to match, once in the
    /// whole program; otherwise nothing changes.
    /// </summary>
    internal static class NplnCertificateFinder
    {
        private const int NotFound = -1;

        // Instructions looked at before the CSEL, and between it and the call.
        private const int Before = 16;
        private const int After = 6;

        private const uint MovW1One = 0x52800021;
        private const uint MovW0One = 0x52800020;
        private const uint Ret = 0xD65F03C0;
        private const uint Nop = 0xD503201F;

        /// <summary>
        /// Makes the game accept the certificate of the OpenPak server, if its certificate option is found.
        /// </summary>
        /// <param name="program">The loaded program, with its code at <paramref name="textOffset"/></param>
        /// <returns>True if the program was changed</returns>
        public static bool TryApply(string buildId, Span<byte> program, int textOffset, int textSize)
        {
            // Addresses are worked out from the start of the code, which is always on a page.
            if ((textOffset & 0xFFF) != 0)
            {
                return false;
            }

            Span<uint> code = MemoryMarshal.Cast<byte, uint>(program.Slice(textOffset, textSize));

            int found = Find(code, out int matches);

            if (matches == 0)
            {
                return false;
            }

            if (matches > 1)
            {
                Logger.Warning?.Print(LogClass.ModLoader, $"[OpenPak] NPLN: build {buildId} left as it is, {matches} places look like the certificate option");

                return false;
            }

            uint flag = code[found] & 0x1F;
            code[found] = MovW0One | flag;

            Logger.Info?.Print(LogClass.ModLoader, $"[OpenPak] NPLN: certificate option found at 0x{textOffset + found * sizeof(uint):X} in build {buildId}, patch applied");

            return true;
        }

        private static int Find(ReadOnlySpan<uint> code, out int matches)
        {
            int found = NotFound;
            matches = 0;

            for (int i = 0; i < code.Length; i++)
            {
                // CSEL X2,Xn,Xm,EQ or NE
                if ((code[i] & 0xFFE0EC1F) != 0x9A800002)
                {
                    continue;
                }

                int option = FindOption(code, i);

                if (option != NotFound)
                {
                    found = option;
                    matches++;
                }
            }

            return found;
        }

        /// <returns>The index of the instruction that loads the option used by the CSEL, or NotFound</returns>
        private static int FindOption(ReadOnlySpan<uint> code, int select)
        {
            int first = Math.Max(0, select - Before);

            // CMP Wf,#0 is the last instruction that sets the condition.
            int compare = select - 1;

            while (compare >= first && !SetsFlags(code[compare]))
            {
                compare--;
            }

            if (compare < first || (code[compare] & 0xFFFFFC1F) != 0x7100001F)
            {
                return NotFound;
            }

            uint flag = code[compare] >> 5 & 0x1F;

            // The option is loaded in the same run of code, with no branch or other use of Wf in between.
            int load = compare - 1;

            while (load >= first && !IsBranch(code[load]) && (code[load] & 0x1F) != flag)
            {
                load--;
            }

            // LDRB Wf,[Xn,#imm]
            if (load < first || (code[load] & 0xFFC0001F) != (0x39400000 | flag))
            {
                return NotFound;
            }

            if (!CallsWithVerifyPeer(code, load, select))
            {
                return NotFound;
            }

            // The function chosen when the option is not zero.
            bool equal = (code[select] >> 12 & 0xF) == 0;
            uint accept = equal ? code[select] >> 16 & 0x1F : code[select] >> 5 & 0x1F;

            return ReturnsOne(code, first, select, accept) ? load : NotFound;
        }

        private static bool CallsWithVerifyPeer(ReadOnlySpan<uint> code, int load, int select)
        {
            bool verifyPeer = false;

            for (int i = load + 1; i < code.Length && i <= select + After; i++)
            {
                if (IsBranch(code[i]))
                {
                    // BL
                    return i > select && verifyPeer && code[i] >> 26 == 0x25;
                }

                verifyPeer |= code[i] == MovW1One;
            }

            return false;
        }

        /// <summary>Whether the register holds, at the CSEL, the address of a function that only returns 1.</summary>
        private static bool ReturnsOne(ReadOnlySpan<uint> code, int first, int select, uint register)
        {
            for (int i = select - 1; i >= first; i--)
            {
                uint instruction = code[i];

                if ((instruction & 0x1F) != register)
                {
                    continue;
                }

                long pc = (long)i * sizeof(uint);
                long target;

                if ((instruction & 0x9F000000) == 0x10000000) // ADR
                {
                    target = pc + AddressImmediate(instruction);
                }
                else if ((instruction & 0xFFC00000) == 0x91000000) // ADD Xr,Xp,#imm
                {
                    uint pageRegister = instruction >> 5 & 0x1F;
                    int page = i - 1;

                    while (page >= first && (code[page] & 0x1F) != pageRegister)
                    {
                        page--;
                    }

                    if (page < first || (code[page] & 0x9F000000) != 0x90000000) // ADRP
                    {
                        return false;
                    }

                    target = ((long)page * sizeof(uint) & ~0xFFFL) + (AddressImmediate(code[page]) << 12) + (instruction >> 10 & 0xFFF);
                }
                else
                {
                    return false;
                }

                long index = target / sizeof(uint);

                return target % sizeof(uint) == 0 && index >= 0 && index + 1 < code.Length &&
                       code[(int)index] == MovW0One && code[(int)index + 1] == Ret;
            }

            return false;
        }

        private static long AddressImmediate(uint instruction)
        {
            int value = (int)((instruction >> 5 & 0x7FFFF) << 2 | instruction >> 29 & 3);

            return value << 11 >> 11;
        }

        private static bool SetsFlags(uint instruction)
        {
            return (instruction & 0x3F000000) == 0x31000000 || // ADDS, SUBS (immediate)
                   (instruction & 0x3F000000) == 0x2B000000 || // ADDS, SUBS (register)
                   (instruction & 0x7F800000) == 0x72000000 || // ANDS (immediate)
                   (instruction & 0x7F000000) == 0x6A000000 || // ANDS, BICS (register)
                   (instruction & 0x3FE00000) == 0x3A400000 || // CCMN, CCMP
                   IsBranch(instruction);
        }

        private static bool IsBranch(uint instruction)
        {
            return (instruction & 0x1C000000) == 0x14000000 && instruction != Nop; // Branches, exceptions and system
        }
    }
}
