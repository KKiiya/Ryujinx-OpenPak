using NUnit.Framework;
using Ryujinx.HLE.HOS;
using System;
using System.Linq;

namespace Ryujinx.Tests.HLE
{
    public class NplnBuiltInPatchesTests
    {
        private const string Build1201 = "90550D9101B015325E1A1C2D4195ADB462422D52";

        private static byte[] Program()
        {
            byte[] program = new byte[0x158000];

            new byte[] { 0xAA, 0xE2, 0x40, 0x39 }.CopyTo(program, 0x157B20 - 0x100);
            new byte[] { 0xC0, 0x02, 0x00, 0x34 }.CopyTo(program, 0x14E1B0 - 0x100);
            new byte[] { 0xF4, 0x03, 0x00, 0x2A }.CopyTo(program, 0x14DD80 - 0x100);

            return program;
        }

        [Test]
        public void Splatoon3IsPatched()
        {
            byte[] program = Program();

            Assert.That(NplnBuiltInPatches.TryApply(Build1201, program), Is.True);
            Assert.That(program.Skip(0x157A20).Take(4), Is.EqualTo(new byte[] { 0x2A, 0x00, 0x80, 0x52 }));
            Assert.That(program.Skip(0x14E0B0).Take(4), Is.EqualTo(new byte[] { 0x1F, 0x20, 0x03, 0xD5 }));
            Assert.That(program.Skip(0x14DC80).Take(4), Is.EqualTo(new byte[] { 0xF4, 0x03, 0x1F, 0x2A }));
        }

        [Test]
        public void ProgramThatDiffersIsLeftAsItIs()
        {
            byte[] program = Program();
            program[0x14DC80] ^= 1;
            byte[] before = program.ToArray();

            Assert.That(NplnBuiltInPatches.TryApply(Build1201, program), Is.False);
            Assert.That(program.AsSpan().SequenceEqual(before), Is.True);
        }

        [Test]
        public void OtherBuildsAreLeftAsTheyAre()
        {
            Assert.That(NplnBuiltInPatches.TryApply(new string('A', 40), Program()), Is.False);
            Assert.That(NplnBuiltInPatches.TryApply(Build1201, new byte[0x1000]), Is.False);
        }
    }
}
