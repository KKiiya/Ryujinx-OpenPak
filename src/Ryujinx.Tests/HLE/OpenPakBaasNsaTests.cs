using NUnit.Framework;
using Ryujinx.Common.Configuration;

namespace Ryujinx.Tests.HLE
{
    public class OpenPakBaasNsaTests
    {
        private const ulong Pid = 1800000123;
        private const ulong Baas = 0x8f3a5c0e12d4b679;

        [Test]
        public void AcnhOnlyUsesBaasNsaId()
        {
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa(0x01006F8002326000UL), Is.True);
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa("01006f8002326000"), Is.True);
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa("01006F8002326000"), Is.True);
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa(0x0100C2500FC20000UL), Is.False); // Splatoon 3 : NPLN, inchange
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa(0x0100152000022000UL), Is.False); // Mario Kart 8 Deluxe
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa(""), Is.False);
            Assert.That(OpenPakBaasNsa.TitleUsesBaasNsa("pas-un-titre"), Is.False);
        }

        [Test]
        public void ChooseAnnouncedNsa()
        {
            Assert.That(OpenPakBaasNsa.Choose(0x01006F8002326000UL, Pid, Baas), Is.EqualTo(Baas));
            Assert.That(OpenPakBaasNsa.Choose(0x01006F8002326000UL, Pid, 0), Is.EqualTo(Pid));
            Assert.That(OpenPakBaasNsa.Choose(0x0100152000022000UL, Pid, Baas), Is.EqualTo(Pid));
        }

        [Test]
        public void ParseHexAcceptsSixteenDigitHexOnly()
        {
            Assert.That(OpenPakBaasNsa.ParseHex(" 8F3A5C0E12D4B679 "), Is.EqualTo(Baas));
            Assert.That(OpenPakBaasNsa.ParseHex(null), Is.EqualTo(0UL));
            Assert.That(OpenPakBaasNsa.ParseHex("8f3a5c0e12d4b67"), Is.EqualTo(0UL));
        }
    }
}
