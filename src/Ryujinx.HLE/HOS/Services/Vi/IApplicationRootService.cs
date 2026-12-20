using Ryujinx.HLE.HOS.Services.Vi.RootService;
using Ryujinx.HLE.HOS.Services.Vi.Types;

namespace Ryujinx.HLE.HOS.Services.Vi
{
    [Service("vi:u")]
    class IApplicationRootService : IpcService
    {
        public IApplicationRootService(ServiceCtx context) : base(context.Device.System.ViServer) { }

        [CommandCmif(0)]
        // GetDisplayService(u32 policy) -> object<nn::visrv::sf::IApplicationDisplayService>
        public ResultCode GetDisplayService(ServiceCtx context)
        {
            uint policy = (uint)context.RequestData.ReadInt32();

            if (policy != 0)
            {
                return ResultCode.PermissionDenied;
            }

            MakeObject(context, new IApplicationDisplayService(ViServiceType.Application));

            return ResultCode.Success;
        }

        [CommandCmif(1)]
        // GetDisplayServiceWithProxyNameExchange(u32 policy, u64 proxy_name) -> object<nn::visrv::sf::IApplicationDisplayService>
        public ResultCode GetDisplayServiceWithProxyNameExchange(ServiceCtx context)
        {
            uint policy = (uint)context.RequestData.ReadInt32();

            if (policy > 1)
            {
                return ResultCode.PermissionDenied;
            }

            MakeObject(context, new IApplicationDisplayService(ViServiceType.System));

            return ResultCode.Success;
        }
    }
}
