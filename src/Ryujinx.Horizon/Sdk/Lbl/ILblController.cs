using Ryujinx.Horizon.Common;
using Ryujinx.Horizon.Sdk.Sf;

namespace Ryujinx.Horizon.Sdk.Lbl
{
    interface ILblController : IServiceObject
    {
        Result SaveCurrentSetting();
        Result LoadCurrentSetting();
        Result SetCurrentBrightnessSetting(float brightness);
        Result GetCurrentBrightnessSetting(out float brightness);
        Result ApplyCurrentBrightnessSettingToBacklight();
        Result GetBrightnessSettingAppliedToBacklight(out float brightness);
        Result SwitchBacklightOn(ulong fadeTime);
        Result SwitchBacklightOff(ulong fadeTime);
        Result GetBacklightSwitchStatus(out uint status);
        Result EnableDimming();
        Result DisableDimming();
        Result IsDimmingEnabled(out bool dimmingEnabled);
        Result EnableAutoBrightnessControl();
        Result DisableAutoBrightnessControl();
        Result IsAutoBrightnessControlEnabled(out bool autoBrightnessEnabled);
        Result SetAmbientLightSensorValue(float value);
        Result GetAmbientLightSensorValue(out uint isOverLimit, out float lux);
        Result SetBrightnessReflectionDelayLevel(float unknown0, float unknown1);
        Result GetBrightnessReflectionDelayLevel(out float unknown1, float unknown0);
        Result SetCurrentBrightnessMapping(float unknown0, float unknown1, float unknown2);
        Result GetCurrentBrightnessMapping(out float unknown0, out float unknown1, out float unknown2);
        Result SetCurrentAmbientLightSensorMapping(float unknown0, float unknown1, float unknown2);
        Result GetCurrentAmbientLightSensorMapping(out float unknown0, out float unknown1, out float unknown2);
        Result IsAmbientLightSensorAvailable(out bool available);
        Result SetCurrentBrightnessSettingForVrMode(float currentBrightnessSettingForVrMode);
        Result GetCurrentBrightnessSettingForVrMode(out float currentBrightnessSettingForVrMode);
        Result EnableVrMode();
        Result DisableVrMode();
        Result IsVrModeEnabled(out bool vrModeEnabled);
        Result IsAutoBrightnessControlSupported(out bool supported);
    }
}
