namespace Ryujinx.HLE.HOS.Services.Apm
{

    [Service("apm:p")] // 1.0.0-7.0.1
    class IManagerPrivileged : IpcService
    {
        public IManagerPrivileged(ServiceCtx context) { }

        [CommandCmif(0)]
        // OpenSession() -> object<nn::apm::ISession>
        public ResultCode OpenSession(ServiceCtx context)
        {
            MakeObject(context, new SessionServer(context));

            return ResultCode.Success;
        }
    }
}
