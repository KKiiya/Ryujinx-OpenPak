using NUnit.Framework;
using Ryujinx.HLE.HOS.Services.Sockets.Bsd.Impl;
using Ryujinx.HLE.HOS.Services.Sockets.Bsd.Types;
using System.Net.Sockets;

namespace Ryujinx.Tests.HLE
{
    public class WinSockHelperTests
    {
        [TestCase(SocketError.Success, (int)LinuxError.SUCCESS)]
        [TestCase(SocketError.WouldBlock, (int)LinuxError.EAGAIN)]
        [TestCase(SocketError.InProgress, (int)LinuxError.EINPROGRESS)]
        [TestCase(SocketError.ConnectionReset, (int)LinuxError.ECONNRESET)]
        [TestCase(SocketError.ConnectionAborted, (int)LinuxError.ECONNABORTED)]
        [TestCase(SocketError.NotConnected, (int)LinuxError.ENOTCONN)]
        [TestCase(SocketError.TimedOut, (int)LinuxError.ETIMEDOUT)]
        [TestCase(SocketError.Interrupted, (int)LinuxError.EINTR)]
        public void ConvertsSocketErrorOnEverySystem(SocketError socketError, int expected)
        {
            Assert.AreEqual(expected, (int)WinSockHelper.ConvertSocketError(socketError));
        }
    }
}
