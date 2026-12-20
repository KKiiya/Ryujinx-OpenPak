using NUnit.Framework;
using Ryujinx.Common.Configuration;


namespace Ryujinx.Tests.HLE
{
    /// <summary>
    /// </summary>
    [NonParallelizable]
    public class FriendSamePresenceGroupTests
    {
        private string _previous;
        private ulong _previousGroup;

        [SetUp]
        public void Save()
        {
            _previous = OpenPakFriends.CurrentTitleId;
            _previousGroup = OpenPakFriends.CurrentPresenceGroupId;
        }

        [TearDown]
        public void Restore()
        {
            OpenPakFriends.CurrentTitleId = _previous;
            OpenPakFriends.CurrentPresenceGroupId = _previousGroup;
        }

        private static OpenPakFriends.Entry Friend(int status, ulong appId)
            => new(101, "a", null, status: status) { AppId = appId };

        [Test]
        public void FriendInAnotherGameIsNotInCurrentGame()
        {
            OpenPakFriends.CurrentTitleId = "0100abd01785c000"; // Portal 2
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(2, 0x0100C2500FC20000)), Is.False); // Splatoon 3
        }

        [Test]
        public void FriendInSameGame()
        {
            OpenPakFriends.CurrentTitleId = "0100ABD01785C000";
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(2, 0x0100ABD01785C000)), Is.True);
        }

        [Test]
        public void OfflineOrNoGameIsNeverInGame()
        {
            OpenPakFriends.CurrentTitleId = "0100152000022000"; // MK8
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(0, 0x0100152000022000)), Is.False);
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(1, 0)), Is.False);
            OpenPakFriends.CurrentTitleId = "";
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(2, 0x0100152000022000)), Is.False);
        }

        [Test]
        public void Splatoon2RegionalVersions()
        {
            OpenPakFriends.CurrentPresenceGroupId = 0;
            OpenPakFriends.CurrentTitleId = "0100f8f0000a2000";
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(2, 0x01003BC0000A0000)), Is.True);
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(2, 0x01003C700009C000)), Is.True);
            Assert.That(OpenPakFriends.PlaysCurrentGame(Friend(2, 0x01003C700009C800)), Is.True);
        }

        [Test]
        public void DeclaredPresenceGroupIsUsed()
        {
            OpenPakFriends.CurrentPresenceGroupId = 0x01003C700009C000;
            OpenPakFriends.CurrentTitleId = "0100f8f0000a2000";
            Assert.That(OpenPakFriends.PlaysCurrentGame(new OpenPakFriends.Entry(101, "a", null, status: 2)
            {
                AppId = 0x01003C700009C000,
                PresenceGroupId = 0x01003C700009C000,
            }), Is.True);
            Assert.That(OpenPakFriends.PlaysCurrentGame(new OpenPakFriends.Entry(101, "a", null, status: 2)
            {
                AppId = 0x0100152000022000,
                PresenceGroupId = 0x0100152000022000,
            }), Is.False);
        }
    }
}
