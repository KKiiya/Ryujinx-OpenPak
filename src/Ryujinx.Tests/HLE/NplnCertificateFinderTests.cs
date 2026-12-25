using NUnit.Framework;
using Ryujinx.HLE.HOS;
using System;
using System.Linq;
using System.Runtime.InteropServices;

namespace Ryujinx.Tests.HLE
{
    public class NplnCertificateFinderTests
    {
        private const string Build = "0123456789ABCDEF";
        private const int Site = 0x1008;
        private const int Accept = 0x2000;

        // ADR form, as in Splatoon 3 12.0.1.
        private static readonly uint[] _adr =
        [
            0x3940E2AA, // LDRB W10,[X21,#0x38]
            0xD503201F, // NOP
            0x10007FA8, // ADR X8,Accept; Program() sets both addresses
            0xD503201F, // NOP
            0x100080A9, // ADR X9,Check
            0xAA1603E0, // MOV X0,X22
            0x52800021, // MOV W1,#1
            0x7100015F, // CMP W10,#0
            0x9A880122, // CSEL X2,X9,X8,EQ
            0x9402D867, // BL SSL_CTX_set_verify
        ];

        // ADRP and ADD form, as in the first version of Splatoon 3.
        private static readonly uint[] _adrp =
        [
            0x3940E2AA, // LDRB W10,[X21,#0x38]
            0xB0000008, // ADRP X8,0x2000
            0x91000108, // ADD X8,X8,#0
            0xB0000009, // ADRP X9,0x2000
            0x91004129, // ADD X9,X9,#0x10
            0xAA1703E0, // MOV X0,X23
            0x52800021, // MOV W1,#1
            0x7100015F, // CMP W10,#0
            0x9A880122, // CSEL X2,X9,X8,EQ
            0x9403492E, // BL SSL_CTX_set_verify
        ];

        private static uint Adr(uint register, int from, int to) => 0x10000000 | (uint)(to - from >> 2) << 5 | register;

        private static byte[] Program(uint[] site, params int[] places)
        {
            uint[] code = new uint[0x4000 / sizeof(uint)];

            code[Accept / 4] = 0x52800020;     // MOV W0,#1
            code[Accept / 4 + 1] = 0xD65F03C0; // RET
            code[Accept / 4 + 4] = 0x34000060; // CBZ W0,+12

            foreach (int place in places)
            {
                uint[] copy = [.. site];

                if ((copy[2] & 0x9F000000) == 0x10000000)
                {
                    copy[2] = Adr(8, place + 8, Accept);
                    copy[4] = Adr(9, place + 16, Accept + 0x10);
                }

                copy.CopyTo(code, place / 4);
            }

            return MemoryMarshal.AsBytes(code.AsSpan()).ToArray();
        }

        private static uint At(byte[] program, int offset) => BitConverter.ToUInt32(program, offset);

        private static bool Apply(byte[] program) => NplnCertificateFinder.TryApply(Build, program, 0, program.Length);

        private static void AssertUnchanged(byte[] program)
        {
            byte[] before = [.. program];

            Assert.That(Apply(program), Is.False);
            Assert.That(program.SequenceEqual(before), Is.True);
        }

        [Test]
        public void OptionIsFoundInBothForms([Values] bool adrp)
        {
            byte[] program = Program(adrp ? _adrp : _adr, Site);
            byte[] expected = [.. program];
            BitConverter.TryWriteBytes(expected.AsSpan(Site), 0x5280002Au); // MOV W10,#1

            Assert.That(Apply(program), Is.True);
            Assert.That(program.SequenceEqual(expected), Is.True, "only the option changes");
        }

        [Test]
        public void OtherRegistersAreFollowed()
        {
            uint[] site = [.. _adr];
            site[0] = 0x3940E2AB; // LDRB W11,[X21,#0x38]
            site[7] = 0x7100017F; // CMP W11,#0
            byte[] program = Program(site, Site);

            Assert.That(Apply(program), Is.True);
            Assert.That(At(program, Site), Is.EqualTo(0x5280002B));
        }

        [Test]
        public void TwoMatchesAreLeftAsTheyAre() => AssertUnchanged(Program(_adr, Site, 0x1100));

        [Test]
        public void ReversedChoiceIsLeftAsItIs()
        {
            uint[] site = [.. _adr];
            site[8] = 0x9A890102; // CSEL X2,X8,X9,EQ: the option would turn the check on

            AssertUnchanged(Program(site, Site));
        }

        // LDRB, MOV W1, CMP, CSEL and BL, each replaced by a NOP.
        [TestCase(0)]
        [TestCase(6)]
        [TestCase(7)]
        [TestCase(8)]
        [TestCase(9)]
        public void MissingPartIsLeftAsItIs(int part)
        {
            uint[] site = [.. _adr];
            site[part] = 0xD503201F;

            AssertUnchanged(Program(site, Site));
        }

        [Test]
        public void AcceptFunctionHasToReturnOne()
        {
            byte[] program = Program(_adr, Site);
            BitConverter.TryWriteBytes(program.AsSpan(Accept), 0x52800000u); // MOV W0,#0

            AssertUnchanged(program);
        }

        [Test]
        public void EmptyAndTruncatedProgramsAreLeftAsTheyAre()
        {
            AssertUnchanged([]);
            AssertUnchanged(Program(_adr, Site)[..(Site + 0x24)]);
        }
    }
}
