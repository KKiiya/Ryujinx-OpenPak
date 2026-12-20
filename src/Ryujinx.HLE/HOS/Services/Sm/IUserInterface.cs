using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Ipc;
using Ryujinx.HLE.HOS.Kernel;
using Ryujinx.HLE.HOS.Kernel.Ipc;
using Ryujinx.HLE.HOS.Kernel.Process;
using Ryujinx.Horizon.Common;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace Ryujinx.HLE.HOS.Services.Sm
{
    partial class IUserInterface : IpcService
    {
        // [OpenPak, HOME Menu work] The Atmosphere extension homebrew uses to know whether a
        // service is there before opening it.
        [CommandCmif(65100)]
        // AtmosphereHasService(ServiceName name) -> bool
        public ResultCode AtmosphereHasService(ServiceCtx context)
        {
            string name = ReadName(context);

            context.ResponseData.Write(_registry.IsServiceRegistered(name) || _services.ContainsKey(name));

            return ResultCode.Success;
        }

        [CommandCmif(65101)]
        // AtmosphereWaitService(ServiceName name)
        public ResultCode AtmosphereWaitService(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        [CommandCmif(65004)]
        // AtmosphereHasMitm(ServiceName name) -> bool
        public ResultCode AtmosphereHasMitm(ServiceCtx context)
        {
            context.ResponseData.Write(false);

            return ResultCode.Success;
        }

        private static readonly Dictionary<string, Type> _services;

        private readonly SmRegistry _registry;
        private ServerBase _commonServer;

        private bool _isInitialized;

        public IUserInterface(KernelContext context, SmRegistry registry) : base(registerTipc: true)
        {
            _registry = registry;
        }

        static IUserInterface()
        {
            _services = typeof(IUserInterface).Assembly.GetTypes()
                .SelectMany(type => type.GetCustomAttributes(typeof(ServiceAttribute), true)
                .Select(service => (((ServiceAttribute)service).Name, type)))
                .ToDictionary(service => service.Name, service => service.type);
        }

        [CommandCmif(0)]
        [CommandTipc(0)] // 12.0.0+
        // Initialize(pid, u64 reserved)
        public ResultCode Initialize(ServiceCtx context)
        {
            _isInitialized = true;

            return ResultCode.Success;
        }

        [CommandTipc(1)] // 12.0.0+
        // GetService(ServiceName name) -> handle<move, session>
        public ResultCode GetServiceTipc(ServiceCtx context)
        {
            context.Response.HandleDesc = IpcHandleDesc.MakeMove(0);

            return GetService(context);
        }

        private static bool IsAccessAllowed(ServiceCtx context, string name, bool isHost)
        {
            KProcess process = context.ClientProcess;

            if (process == null && context.Request.HandleDesc is { HasPId: true })
            {
                context.Device.System.KernelContext.Processes.TryGetValue(context.ClientProcessId, out process);
            }

            if (process == null || (process.TitleId & ~0xFFFFUL) != 0x0100000000000000UL)
            {
                return true;
            }

            IReadOnlyList<KProcess.ServiceAccessEntry> list = process.ServiceAccessList;

            if (list == null || list.Count == 0)
            {
                return true;
            }

            foreach (KProcess.ServiceAccessEntry entry in list)
            {
                if (entry.IsHost != isHost)
                {
                    continue;
                }

                if (entry.Name.EndsWith('*')
                    ? name.StartsWith(entry.Name[..^1], StringComparison.Ordinal)
                    : name == entry.Name)
                {
                    return true;
                }
            }

            Logger.Info?.Print(LogClass.ServiceSm,
                $"program {process.TitleId:X16}: {(isHost ? "RegisterService" : "GetService")} '{name}' refused, not in its service access list");

            return false;
        }

        [CommandCmif(1)]
        public ResultCode GetService(ServiceCtx context)
        {
            if (!_isInitialized)
            {
                return ResultCode.NotInitialized;
            }

            string name = ReadName(context);

            if (name == string.Empty)
            {
                return ResultCode.InvalidName;
            }

            if (!IsAccessAllowed(context, name, false))
            {
                return ResultCode.NotAllowed;
            }

            if (System.Environment.GetEnvironmentVariable("OPENPAK_IPC_TRACE") == "1")
            {
                Logger.Notice.Print(LogClass.KernelIpc, $"[sm] GetService {name} for process {context.ClientProcess?.Pid ?? context.Process.Pid}");
            }

            KSession session = new(context.Device.System.KernelContext);

            if (_registry.TryGetService(name, out KPort port))
            {
                Result result = port.EnqueueIncomingSession(session.ServerSession);

                if (result != Result.Success)
                {
                    throw new InvalidOperationException($"Session enqueue on port returned error \"{result}\".");
                }

                if (context.Process.HandleTable.GenerateHandle(session.ClientSession, out int handle) != Result.Success)
                {
                    throw new InvalidOperationException("Out of handles!");
                }

                session.ClientSession.DecrementReferenceCount();

                context.Response.HandleDesc = IpcHandleDesc.MakeMove(handle);
            }
            else
            {
                if (_services.TryGetValue(name, out Type type))
                {
                    ServiceAttribute serviceAttribute = type.GetCustomAttributes<ServiceAttribute>().First(service => service.Name == name);

                    IpcService service = GetServiceInstance(type, context, serviceAttribute.Parameter);

                    if (_commonServer is null)
                    {
                        _commonServer = new ServerBase(context.Device.System.KernelContext, "Common");
                    }
                    
                    service.TrySetServer(_commonServer);
                    service.Server.AddSessionObj(session.ServerSession, service);
                }
                else
                {
                    if (context.Device.Configuration.IgnoreMissingServices)
                    {
                        Logger.Warning?.Print(LogClass.Service, $"Missing service {name} ignored");
                    }
                    else
                    {
                        throw new NotImplementedException(name);
                    }
                }

                if (context.Process.HandleTable.GenerateHandle(session.ClientSession, out int handle) != Result.Success)
                {
                    throw new InvalidOperationException("Out of handles!");
                }

                session.ServerSession.DecrementReferenceCount();
                session.ClientSession.DecrementReferenceCount();

                context.Response.HandleDesc = IpcHandleDesc.MakeMove(handle);
            }

            return ResultCode.Success;
        }

        [CommandCmif(2)]
        // RegisterService(ServiceName name, u8 isLight, u32 maxHandles) -> handle<move, port>
        public ResultCode RegisterServiceCmif(ServiceCtx context)
        {
            if (!_isInitialized)
            {
                return ResultCode.NotInitialized;
            }

            long namePosition = context.RequestData.BaseStream.Position;

            string name = ReadName(context);

            context.RequestData.BaseStream.Seek(namePosition + 8, SeekOrigin.Begin);

            bool isLight = (context.RequestData.ReadInt32() & 1) != 0;

            int maxSessions = context.RequestData.ReadInt32();

            return RegisterService(context, name, isLight, maxSessions);
        }

        [CommandTipc(2)] // 12.0.0+
        // RegisterService(ServiceName name, u32 maxHandles, u8 isLight) -> handle<move, port>
        public ResultCode RegisterServiceTipc(ServiceCtx context)
        {
            if (!_isInitialized)
            {
                context.Response.HandleDesc = IpcHandleDesc.MakeMove(0);

                return ResultCode.NotInitialized;
            }

            long namePosition = context.RequestData.BaseStream.Position;

            string name = ReadName(context);

            context.RequestData.BaseStream.Seek(namePosition + 8, SeekOrigin.Begin);

            int maxSessions = context.RequestData.ReadInt32();

            bool isLight = (context.RequestData.ReadInt32() & 1) != 0;

            return RegisterService(context, name, isLight, maxSessions);
        }

        private ResultCode RegisterService(ServiceCtx context, string name, bool isLight, int maxSessions)
        {
            if (string.IsNullOrEmpty(name))
            {
                return ResultCode.InvalidName;
            }

            if (!IsAccessAllowed(context, name, true))
            {
                return ResultCode.NotAllowed;
            }

            Logger.Debug?.Print(LogClass.ServiceSm, $"Register \"{name}\".");

            KPort port = new(context.Device.System.KernelContext, maxSessions, isLight, null);

            if (!_registry.TryRegister(name, port))
            {
                return ResultCode.AlreadyRegistered;
            }

            if (context.Process.HandleTable.GenerateHandle(port.ServerPort, out int handle) != Result.Success)
            {
                throw new InvalidOperationException("Out of handles!");
            }

            context.Response.HandleDesc = IpcHandleDesc.MakeMove(handle);

            return ResultCode.Success;
        }

        [CommandCmif(3)]
        [CommandTipc(3)] // 12.0.0+
        // UnregisterService(ServiceName name)
        public ResultCode UnregisterService(ServiceCtx context)
        {
            if (!_isInitialized)
            {
                return ResultCode.NotInitialized;
            }

            long namePosition = context.RequestData.BaseStream.Position;

            string name = ReadName(context);

            context.RequestData.BaseStream.Seek(namePosition + 8, SeekOrigin.Begin);

#pragma warning disable IDE0059 // Remove unnecessary value assignment
            bool isLight = (context.RequestData.ReadInt32() & 1) != 0;
            int maxSessions = context.RequestData.ReadInt32();
#pragma warning restore IDE0059

            if (string.IsNullOrEmpty(name))
            {
                return ResultCode.InvalidName;
            }

            if (!_registry.Unregister(name))
            {
                return ResultCode.NotRegistered;
            }

            return ResultCode.Success;
        }

        private static string ReadName(ServiceCtx context)
        {
            StringBuilder nameBuilder = new();

            for (int index = 0; index < 8 &&
                context.RequestData.BaseStream.Position <
                context.RequestData.BaseStream.Length; index++)
            {
                byte chr = context.RequestData.ReadByte();

                if (chr is >= 0x20 and < 0x7f)
                {
                    nameBuilder.Append((char)chr);
                }
            }

            return nameBuilder.ToString();
        }

        public override void DestroyAtExit()
        {
            _commonServer?.Dispose();

            base.DestroyAtExit();
        }
    }
}
