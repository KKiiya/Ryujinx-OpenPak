using Ryujinx.Ava.Common;
using System.Linq;
using System.Text.Json.Serialization;

namespace Ryujinx.Ava.Systems.AppLibrary
{
    public partial class ApplicationData
    {
        [JsonIgnore] public ServiceVersionStatus ServiceVersionStatus { get; private set; } = ServiceVersionStatus.UnknownCatalog;
        [JsonIgnore] public ServiceRequirementsStatus ServiceRequirementsStatus { get; private set; } = ServiceRequirementsStatus.UnknownCatalog;
        [JsonIgnore] public string ServiceUpdateAdvice { get; private set; } = "";
        [JsonIgnore]
        public string ServiceTooltip => string.Join("\n", new[] { ServiceBadge, ServiceRequirementsStatus switch {
            ServiceRequirementsStatus.UnknownCatalog => "Service information unavailable.",
            ServiceRequirementsStatus.NotEvaluable => "This client cannot evaluate all requirements.",
            ServiceRequirementsStatus.Satisfied => "Service requirements satisfied.",
            _ => "Availability not announced for this title.",
        }, ServiceUpdateAdvice }.Where(s => !string.IsNullOrEmpty(s)));

        public void ApplyServiceRequirements(bool valid)
        {
            ServiceVersionStatus version = !valid ? ServiceVersionStatus.UnknownCatalog
                : _serviceListing?.Enabled == true ? ServiceVersionStatus.Accepted
                : ServiceVersionStatus.NotApplicable;
            ServiceRequirementsStatus requirements = !valid ? ServiceRequirementsStatus.UnknownCatalog
                : _serviceListing?.Enabled == true ? ServiceRequirementsStatus.Satisfied
                : ServiceRequirementsStatus.NotApplicable;
            string advice = "";

            bool changed = version != ServiceVersionStatus || requirements != ServiceRequirementsStatus || advice != ServiceUpdateAdvice;
            ServiceVersionStatus = version;
            ServiceRequirementsStatus = requirements;
            ServiceUpdateAdvice = advice;
            if (changed)
            {
                foreach (string property in new[] { nameof(ServiceVersionStatus), nameof(ServiceRequirementsStatus), nameof(ServiceUpdateAdvice) })
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(property));
            }

            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ServiceTooltip)));
        }
    }
}
