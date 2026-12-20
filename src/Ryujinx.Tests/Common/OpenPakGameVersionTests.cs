using NUnit.Framework;
using Ryujinx.Common;

namespace Ryujinx.Tests.Common
{
    public class OpenPakGameVersionTests
    {
        [TestCase("4.0.1", "4.0.1")]
        [TestCase("1.0.17", "1.0.17")]
        [TestCase("12.0.1", "12.0.1")]
        [TestCase("4.0", "4.0.0")]
        [TestCase("4.0.0.0", "4.0.0")]
        [TestCase("4.0.1.0", "4.0.1")]
        [TestCase("v4.0.1", "4.0.1")]
        [TestCase(" 4.0.1 ", "4.0.1")]
        [TestCase("2.7.7.92380", "2.7.7.92380")]
        public void AcceptsExactVersion(string installed, string required)
        {
            Assert.IsTrue(OpenPakGameVersion.IsExactly(installed, required));
        }

        [TestCase("4.0.0", "4.0.1")]
        [TestCase("4.0.2", "4.0.1")]
        [TestCase("4.1.0", "4.0.1")]
        [TestCase("5.0.0", "4.0.1")]
        [TestCase("3.0.3", "4.0.1")]
        [TestCase("1.0.10", "1.0.9")]
        [TestCase("1.0.9", "1.0.10")]
        [TestCase("13.0.10", "13.0.5")]
        [TestCase("13.0.4", "13.0.5")]
        [TestCase("12.0.0", "12.0.1")]
        [TestCase("12.1.0", "12.0.1")]
        [TestCase("", "4.0.1")]
        [TestCase(null, "4.0.1")]
        [TestCase("4.0.1", "")]
        [TestCase("abc", "4.0.1")]
        [TestCase("4.0.1-beta", "4.0.1")]
        [TestCase("4.0.1.0.0", "4.0.1")]
        [TestCase("4..1", "4.0.1")]
        [TestCase("-5.0.0", "4.0.1")]
        public void RejectsOtherOrUnreadable(string installed, string required)
        {
            Assert.IsFalse(OpenPakGameVersion.IsExactly(installed, required));
        }

        [Test]
        public void UnreadableButIdenticalPasses()
        {
            Assert.IsTrue(OpenPakGameVersion.IsExactly("1.0.0 (Patch)", "1.0.0 (Patch)"));
        }

        [Test]
        public void ParsesMissingComponentsAsZero()
        {
            Assert.IsTrue(OpenPakGameVersion.TryParse("4", out System.Version v));
            Assert.AreEqual(new System.Version(4, 0, 0, 0), v);
            Assert.IsFalse(OpenPakGameVersion.TryParse("v", out _));
        }
    }
}
