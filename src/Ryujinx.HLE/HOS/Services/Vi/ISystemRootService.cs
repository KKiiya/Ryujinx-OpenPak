using Ryujinx.HLE.HOS.Services.Vi.RootService;
using Ryujinx.HLE.HOS.Services.Vi.Types;

namespace Ryujinx.HLE.HOS.Services.Vi
{
    [Service("vi:s")]
    class ISystemRootService : IpcService
    {
        // vi:u/m/s aren't on 3 separate threads but we can't put them together with the current ServerBase
        public ISystemRootService(ServiceCtx context) : base(context.Device.System.ViServerS) { }

        [CommandCmif(1)]
        // GetDisplayService(u32 policy) -> object<nn::visrv::sf::IApplicationDisplayService>
        public ResultCode GetDisplayService(ServiceCtx context)
        {
            uint policy = (uint)context.RequestData.ReadInt32();

            if (policy > 1)
            {
                return ResultCode.PermissionDenied;
            }

            MakeObject(context, new IApplicationDisplayService(ViServiceType.System));

            return ResultCode.Success;
        }

        [CommandCmif(3)]
        // GetDisplayServiceWithProxyNameExchange(u32 policy, u64 proxy_name)
        public ResultCode GetDisplayServiceWithProxyNameExchange(ServiceCtx context)
        {
            uint policy = (uint)context.RequestData.ReadInt32();
            context.RequestData.ReadUInt64();

            if (policy > 1)
            {
                return ResultCode.PermissionDenied;
            }

            MakeObject(context, new IApplicationDisplayService(ViServiceType.System));

            return ResultCode.Success;
        }
    }
}
