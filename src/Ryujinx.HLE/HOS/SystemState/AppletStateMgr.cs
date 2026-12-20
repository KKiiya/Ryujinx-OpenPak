using Ryujinx.HLE.HOS.Kernel.Threading;
using Ryujinx.HLE.HOS.Services.Am.AppletAE.AllSystemAppletProxiesService.SystemAppletProxy;
using System.Collections.Concurrent;

namespace Ryujinx.HLE.HOS.SystemState
{
    class AppletStateMgr
    {
        public ConcurrentQueue<AppletMessage> Messages { get; }

        public FocusState FocusState { get; private set; }

        public KEvent MessageEvent { get; }

        public IdDictionary AppletResourceUserIds { get; }

        public IdDictionary IndirectLayerHandles { get; }

        // Accepted game invitations, popped by the application through TryPopFromFriendInvitationStorageChannel.
        public ConcurrentQueue<byte[]> FriendInvitations { get; }

        public KEvent FriendInvitationEvent { get; }

        public AppletStateMgr(Horizon system)
        {
            Messages = new ConcurrentQueue<AppletMessage>();
            MessageEvent = new KEvent(system.KernelContext);
            FriendInvitations = new ConcurrentQueue<byte[]>();
            FriendInvitationEvent = new KEvent(system.KernelContext);

            AppletResourceUserIds = new IdDictionary();
            IndirectLayerHandles = new IdDictionary();
        }

        // [OpenPak, HOME Menu work] Taking the foreground the way the system announces it to
        // an applet: "you come to the foreground" first, "your focus changed" after.
        public void TakeForeground()
        {
            FocusState = FocusState.InFocus;

            Messages.Enqueue(AppletMessage.ChangeIntoForeground);
            Messages.Enqueue(AppletMessage.FocusStateChanged);

            MessageEvent.ReadableEvent.Signal();
        }

        public void SetFocus(bool isFocused)
        {
            FocusState = isFocused ? FocusState.InFocus : FocusState.OutOfFocus;

            Messages.Enqueue(AppletMessage.FocusStateChanged);

            if (isFocused)
            {
                Messages.Enqueue(AppletMessage.ChangeIntoForeground);
            }

            MessageEvent.ReadableEvent.Signal();
        }
    }
}
