using Ryujinx.Ava.Common;
using Ryujinx.Ava.Common.Locale;
using System.Text.Json.Serialization;

namespace Ryujinx.Ava.Systems.AppLibrary
{
    public partial class ApplicationData
    {
        private ServiceListing _serviceListing;
        private int? _servicePlayers;
        private bool _serviceCatalogLoaded;

        [JsonIgnore] public bool WasListedOnService { get; private set; }
        [JsonIgnore] public bool IsServiceCatalogLoaded => _serviceCatalogLoaded;
        [JsonIgnore] public bool IsAvailableOnService => _serviceListing?.Enabled == true;
        [JsonIgnore] public string ServiceBadge => IsAvailableOnService ? "OpenPak" : "";
        [JsonIgnore] public int? ServicePlayersOnline => _servicePlayers;
        [JsonIgnore] public bool HasServicePlayersCount => IsAvailableOnService && _servicePlayers.HasValue && !ShowOpenPakPlayersCount;
        [JsonIgnore]
        public string ServicePlayersText => _servicePlayers.HasValue
            ? LocaleManager.Instance.UpdateAndGetDynamicValue(
                _servicePlayers == 1 ? LocaleKeys.Dialog_OpenPak_PlayerOnlineFormat : LocaleKeys.Dialog_OpenPak_PlayersOnlineFormat,
                _servicePlayers.Value)
            : "";

        // Called on the UI thread. Existing built-in titles always keep their original path.
        public void ApplyServiceAvailability(ServiceListing listing, int? players, bool catalogLoaded = true)
        {
            if (IsOpenPakCompatible)
                listing = null;
            if (listing != null)
                WasListedOnService = true;
            if (listing?.Enabled != true || players < 0)
                players = null;
            if (_serviceListing == listing && _servicePlayers == players && _serviceCatalogLoaded == catalogLoaded)
                return;
            _serviceListing = listing;
            _servicePlayers = players;
            _serviceCatalogLoaded = catalogLoaded;
            foreach (string property in new[] { nameof(IsAvailableOnService), nameof(ServiceBadge),
                nameof(ServicePlayersOnline), nameof(HasServicePlayersCount), nameof(ServicePlayersText),
                nameof(IsServiceCatalogLoaded) })
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(property));
            }

            NotifyOpenPakPlayerBadge();
        }
    }
}
