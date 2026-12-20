using Ryujinx.Horizon.Common;
using Ryujinx.Horizon.Sdk.Sf;

namespace Ryujinx.Horizon.Sdk.Ovln
{
    interface ISenderService : IServiceObject
    {
        // ovln:snd cmd 0. Entrees (SourceName + QueueAttribute) ignorees :
        Result OpenSender(out ISender sender);
    }
}
