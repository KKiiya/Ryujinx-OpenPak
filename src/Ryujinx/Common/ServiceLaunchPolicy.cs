using System;
namespace Ryujinx.Ava.Common
{
    public sealed record ServiceLaunchDecision(bool Managed, bool OnlineAllowed, bool VersionMismatch, string RequiredVersions, string Message)
    {
        public static ServiceLaunchDecision Unmanaged { get; } = new(false, true, false, "", "");
        public static ServiceLaunchDecision Unavailable { get; } = new(true, false, false, "", "Service requirements could not be verified. Refresh service information or continue offline.");
    }
    public static class ServiceLaunchPolicy
    {
        public static void ResetOnlineBlock()
        {
            Ryujinx.Common.Configuration.OpenPakAccount.OnlineBlocked = false;
        }

        public static void UpdateOnlineBlock(bool serviceBlocked, bool versionMismatch, ServiceLaunchDecision decision)
        {
            Ryujinx.Common.Configuration.OpenPakAccount.OnlineBlocked =
                serviceBlocked || versionMismatch || (decision.Managed && !decision.OnlineAllowed);
        }

        public static ServiceLaunchDecision Evaluate(bool known, bool fresh, ServiceListing listing, string installed)
        {
            if (!known)
                return ServiceLaunchDecision.Unmanaged;
            if (!fresh)
                return ServiceLaunchDecision.Unavailable;
            if (listing == null)
                return ServiceLaunchDecision.Unavailable;
            if (!listing.Enabled)
                return new(true, false, false, "", "This title is currently disabled on OpenPak. You can continue offline.");
            return new(true, true, false, "", "");
        }
    }
}
