using NUnit.Framework;
using Ryujinx.Horizon.Common;
using Ryujinx.Horizon.Sdk.Sf;
using Ryujinx.Horizon.Sdk.Sf.Cmif;
using System;
using System.Collections.Generic;

namespace Ryujinx.Tests.HLE
{
    /// <summary>
    /// The entries of a server are shared by all its clients: the ones of a program that ended must come back.
    /// </summary>
    public class ServerDomainTests
    {
        private const int EntryCount = 4;

        private sealed class TestService : IServiceObject, IDisposable
        {
            public int Disposals { get; private set; }

            public IReadOnlyDictionary<int, CommandHandler> GetCommandHandlers() => new Dictionary<int, CommandHandler>();

            public void Dispose() => Disposals++;
        }

        private static int[] Fill(DomainServiceObject domain, TestService service, int count)
        {
            int[] ids = new int[count];

            Assert.AreEqual(Result.Success, domain.ReserveIds(ids));

            foreach (int id in ids)
            {
                domain.RegisterObject(id, new ServiceObjectHolder(service));
            }

            return ids;
        }

        [Test]
        public void ClosedSessionsGiveTheirEntriesBack()
        {
            ServerDomainManager manager = new(EntryCount, 1);

            for (int program = 0; program < EntryCount * 3; program++)
            {
                DomainServiceObject domain = manager.AllocateDomainServiceObject();
                TestService service = new();

                Assert.NotNull(domain);

                Fill(domain, service, EntryCount);
                ServerDomainManager.DestroyDomainServiceObject(domain);

                Assert.AreEqual(EntryCount, service.Disposals);
            }
        }

        [Test]
        public void ClonedSessionKeepsTheObjects()
        {
            ServerDomainManager manager = new(EntryCount, 1);
            DomainServiceObject domain = manager.AllocateDomainServiceObject();
            TestService service = new();
            int[] ids = Fill(domain, service, 1);

            ServerDomainManager.AddSession(domain);
            ServerDomainManager.DestroyDomainServiceObject(domain);

            Assert.Zero(service.Disposals);
            Assert.NotNull(domain.GetObject(ids[0]));

            ServerDomainManager.DestroyDomainServiceObject(domain);

            Assert.AreEqual(1, service.Disposals);
            Assert.NotNull(manager.AllocateDomainServiceObject());
        }

        [Test]
        public void FailedReservationKeepsNothing()
        {
            ServerDomainManager manager = new(EntryCount, 1);
            DomainServiceObject domain = manager.AllocateDomainServiceObject();

            Assert.AreNotEqual(Result.Success, domain.ReserveIds(new int[EntryCount + 1]));
            Assert.AreEqual(Result.Success, domain.ReserveIds(new int[EntryCount]));
        }
    }
}
