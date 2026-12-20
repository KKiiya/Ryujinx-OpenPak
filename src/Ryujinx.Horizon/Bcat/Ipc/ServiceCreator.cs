using LibHac.Common;
using Ryujinx.Horizon.Bcat.Types;
using Ryujinx.Horizon.Sdk.Arp;
using Ryujinx.Horizon.Common;
using Ryujinx.Horizon.Sdk.Bcat;
using Ryujinx.Horizon.Sdk.Sf;
using System;
using System.Threading;
using ApplicationId = Ryujinx.Horizon.Sdk.Ncm.ApplicationId;

namespace Ryujinx.Horizon.Bcat.Ipc
{
    partial class ServiceCreator : IServiceCreator, IDisposable
    {
        private readonly BcatServicePermissionLevel _permissionLevel;
        private readonly ArpApi _arp;

        private SharedRef<LibHac.Bcat.Impl.Ipc.IServiceCreator> _libHacAdmin;
        private SharedRef<LibHac.Bcat.Impl.Ipc.IServiceCreator> _libHacService;

        private int _disposalState;

        public ServiceCreator(string serviceName, BcatServicePermissionLevel permissionLevel, ArpApi arp = null)
        {
            HorizonStatic.Options.BcatClient.Sm.GetService(ref _libHacService, serviceName).ThrowIfFailure();
            _permissionLevel = permissionLevel;
            _arp = arp;
        }

        [CmifCommand(0)]
        public Result CreateBcatService(out IBcatService bcatService, [ClientProcessId] ulong pid)
        {
            // TODO: Call arp:r GetApplicationLaunchProperty with the pid to get the TitleId.
            //       Add an instance of nn::bcat::detail::service::core::PassphraseManager.
            //       Add an instance of nn::bcat::detail::service::ServiceMemoryManager.
            //       Add an instance of nn::bcat::detail::service::core::TaskManager who loads "bcat-sys:/" system save data and opens "dc/task.bin". 
            //       If the file don't exist, create a new one (with a size of 0x800 bytes) and write 2 empty structs with a size of 0x400 bytes.

            bcatService = new BcatService(_permissionLevel);

            return Result.Success;
        }

        [CmifCommand(1)]
        public Result CreateDeliveryCacheStorageService(out IDeliveryCacheStorageService service, [ClientProcessId] ulong pid)
        {
            string seedRoot = BcatSeed.Root;
            if (_arp != null && _arp.GetApplicationInstanceId(out ulong seedInstance, pid).IsSuccess &&
                _arp.GetApplicationLaunchProperty(out ApplicationLaunchProperty seedProperty, seedInstance).IsSuccess)
            {
                seedRoot = BcatSeed.RootForTitle(seedProperty.ApplicationId.Id);
            }
            using SharedRef<LibHac.Bcat.Impl.Ipc.IDeliveryCacheStorageService> libHacService = new();

            LibHac.Result resultCode = _libHacService.Get.CreateDeliveryCacheStorageService(ref libHacService.Ref, pid);

            //
            if (resultCode.IsFailure() && _arp != null)
            {
                Result arpRes = _arp.GetApplicationInstanceId(out ulong instanceId, pid);
                if (arpRes.IsSuccess)
                {
                    arpRes = _arp.GetApplicationLaunchProperty(out ApplicationLaunchProperty launchProperty, instanceId);
                    if (arpRes.IsSuccess)
                    {
                        if (!_libHacAdmin.HasValue)
                        {
                            HorizonStatic.Options.BcatClient.Sm.GetService(ref _libHacAdmin, "bcat:a").ThrowIfFailure();
                        }

                        resultCode = _libHacAdmin.Get.CreateDeliveryCacheStorageServiceWithApplicationId(
                            ref libHacService.Ref, new LibHac.ApplicationId(launchProperty.ApplicationId.Id));

                        Ryujinx.Common.Logging.Logger.Info?.Print(Ryujinx.Common.Logging.LogClass.ServiceBcat,
                            $"[OpenPak] pid {pid} -> titre {launchProperty.ApplicationId.Id:X16}, repli admin -> 0x{resultCode.Value:X}");
                    }
                }
            }

            if (resultCode.IsSuccess())
            {
                service = new DeliveryCacheStorageService(ref libHacService.Ref, seedRoot);
            }
            else
            {
                service = null;
            }

            return resultCode.Horizon;
        }

        [CmifCommand(2)]
        public Result CreateDeliveryCacheStorageServiceWithApplicationId(out IDeliveryCacheStorageService service, ApplicationId applicationId)
        {
            using SharedRef<LibHac.Bcat.Impl.Ipc.IDeliveryCacheStorageService> libHacService = new();

            LibHac.Result resultCode = _libHacService.Get.CreateDeliveryCacheStorageServiceWithApplicationId(ref libHacService.Ref, new LibHac.ApplicationId(applicationId.Id));

            Ryujinx.Common.Logging.Logger.Info?.Print(Ryujinx.Common.Logging.LogClass.ServiceBcat,
                $"[OpenPak] CreateDeliveryCacheStorageServiceWithApplicationId -> 0x{resultCode.Value:X} ({(resultCode.IsSuccess() ? "success" : "FAILED")})");

            if (resultCode.IsSuccess())
            {
                service = new DeliveryCacheStorageService(ref libHacService.Ref, BcatSeed.RootForTitle(applicationId.Id));
            }
            else if (applicationId.Id is >= 0x0100000000000000 and <= 0x0100000000001FFF)
            {
                // [OpenPak, HOME Menu work] A system title's cache, asked for by the HOME Menu.
                service = new EmptyDeliveryCacheStorageService();

                return Result.Success;
            }
            else
            {
                service = null;
            }

            return resultCode.Horizon;
        }

        [CmifCommand(3)]
        public Result CreateDeliveryCacheProgressService(out IDeliveryCacheProgressService service, [ClientProcessId] ulong pid)
        {
            // Legacy command (firmware 2.0.0-2.3.0): older titles such as Splatoon 2
            // v1.0.0 still call it. Mirrors BcatService.RequestSyncDeliveryCache, which
            // also hands back a fresh DeliveryCacheProgressService.
            service = new DeliveryCacheProgressService();

            return Result.Success;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposalState, 1) == 0)
            {
                _libHacService.Destroy();
                _libHacAdmin.Destroy();
            }
        }
    }
}
