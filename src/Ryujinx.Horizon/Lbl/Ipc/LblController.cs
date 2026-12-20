using Ryujinx.Horizon.Common;
using Ryujinx.Horizon.Sdk.Lbl;
using Ryujinx.Horizon.Sdk.Sf;

namespace Ryujinx.Horizon.Lbl.Ipc
{
    partial class LblController : ILblController
    {
        private bool _vrModeEnabled;
        private float _currentBrightnessSetting = 1.0f;
        private float _currentBrightnessSettingForVrMode;
        private float _ambientLightSensorValue;
        private bool _dimmingEnabled = true;
        private bool _backlightEnabled = true;
        private bool _autoBrightnessControlEnabled;

        [CmifCommand(0)]
        public Result SaveCurrentSetting()
        {
            // NOTE: Stubbed in system module.

            return Result.Success;
        }

        [CmifCommand(1)]
        public Result LoadCurrentSetting()
        {
            // NOTE: Stubbed in system module.

            return Result.Success;
        }

        [CmifCommand(2)]
        public Result SetCurrentBrightnessSetting(float brightness)
        {
            if (float.IsNaN(brightness) || float.IsInfinity(brightness))
            {
                brightness = 0.0f;
            }

            _currentBrightnessSetting = brightness;

            return Result.Success;
        }

        [CmifCommand(3)]
        public Result GetCurrentBrightnessSetting(out float brightness)
        {
            if (float.IsNaN(_currentBrightnessSetting) || float.IsInfinity(_currentBrightnessSetting))
            {
                brightness = 0.0f;
            }
            else
            {
                brightness = _currentBrightnessSetting;
            }

            return Result.Success;
        }

        [CmifCommand(4)]
        public Result ApplyCurrentBrightnessSettingToBacklight()
        {
            // NOTE: Stubbed in system module.

            return Result.Success;
        }

        [CmifCommand(5)]
        public Result GetBrightnessSettingAppliedToBacklight(out float brightness)
        {
            if (float.IsNaN(_currentBrightnessSetting) || float.IsInfinity(_currentBrightnessSetting))
            {
                brightness = 0.0f;
            }
            else
            {
                brightness = _currentBrightnessSetting;
            }

            return Result.Success;
        }

        [CmifCommand(6)]
        public Result SwitchBacklightOn(ulong fadeTime)
        {
            _backlightEnabled = true;

            return Result.Success;
        }

        [CmifCommand(7)]
        public Result SwitchBacklightOff(ulong fadeTime)
        {
            _backlightEnabled = false;

            return Result.Success;
        }

        [CmifCommand(8)]
        public Result GetBacklightSwitchStatus(out uint status)
        {
            status = _backlightEnabled ? 1u : 0u;

            return Result.Success;
        }

        [CmifCommand(9)]
        public Result EnableDimming()
        {
            _dimmingEnabled = true;

            return Result.Success;
        }

        [CmifCommand(10)]
        public Result DisableDimming()
        {
            _dimmingEnabled = false;

            return Result.Success;
        }

        [CmifCommand(11)]
        public Result IsDimmingEnabled(out bool dimmingEnabled)
        {
            dimmingEnabled = _dimmingEnabled;

            return Result.Success;
        }

        [CmifCommand(12)]
        public Result EnableAutoBrightnessControl()
        {
            _autoBrightnessControlEnabled = true;

            return Result.Success;
        }

        [CmifCommand(13)]
        public Result DisableAutoBrightnessControl()
        {
            _autoBrightnessControlEnabled = false;

            return Result.Success;
        }

        [CmifCommand(14)]
        public Result IsAutoBrightnessControlEnabled(out bool autoBrightnessEnabled)
        {
            autoBrightnessEnabled = _autoBrightnessControlEnabled;

            return Result.Success;
        }

        [CmifCommand(15)]
        public Result SetAmbientLightSensorValue(float value)
        {
            _ambientLightSensorValue = value;

            return Result.Success;
        }

        [CmifCommand(16)]
        public Result GetAmbientLightSensorValue(out uint isOverLimit, out float lux)
        {
            isOverLimit = 0;
            lux = _ambientLightSensorValue;

            return Result.Success;
        }

        [CmifCommand(17)]
        public Result SetBrightnessReflectionDelayLevel(float unknown0, float unknown1)
        {
            // NOTE: Stubbed in system module.

            return Result.Success;
        }

        [CmifCommand(18)]
        public Result GetBrightnessReflectionDelayLevel(out float unknown1, float unknown0)
        {
            // NOTE: Stubbed in system module.

            unknown1 = 0.0f;

            return Result.Success;
        }

        [CmifCommand(19)]
        public Result SetCurrentBrightnessMapping(float unknown0, float unknown1, float unknown2)
        {
            // NOTE: Stubbed in system module.

            return Result.Success;
        }

        [CmifCommand(20)]
        public Result GetCurrentBrightnessMapping(out float unknown0, out float unknown1, out float unknown2)
        {
            // NOTE: Stubbed in system module.

            unknown0 = 0.0f;
            unknown1 = 0.0f;
            unknown2 = 0.0f;

            return Result.Success;
        }

        [CmifCommand(21)]
        public Result SetCurrentAmbientLightSensorMapping(float unknown0, float unknown1, float unknown2)
        {
            // NOTE: Stubbed in system module.

            return Result.Success;
        }

        [CmifCommand(22)]
        public Result GetCurrentAmbientLightSensorMapping(out float unknown0, out float unknown1, out float unknown2)
        {
            // NOTE: Stubbed in system module.

            unknown0 = 0.0f;
            unknown1 = 0.0f;
            unknown2 = 0.0f;

            return Result.Success;
        }

        [CmifCommand(23)]
        public Result IsAmbientLightSensorAvailable(out bool available)
        {
            available = true;

            return Result.Success;
        }

        [CmifCommand(24)]
        public Result SetCurrentBrightnessSettingForVrMode(float currentBrightnessSettingForVrMode)
        {
            if (float.IsNaN(currentBrightnessSettingForVrMode) || float.IsInfinity(currentBrightnessSettingForVrMode))
            {
                _currentBrightnessSettingForVrMode = 0.0f;
            }
            else
            {
                _currentBrightnessSettingForVrMode = currentBrightnessSettingForVrMode;
            }

            return Result.Success;
        }

        [CmifCommand(25)]
        public Result GetCurrentBrightnessSettingForVrMode(out float currentBrightnessSettingForVrMode)
        {
            if (float.IsNaN(_currentBrightnessSettingForVrMode) || float.IsInfinity(_currentBrightnessSettingForVrMode))
            {
                currentBrightnessSettingForVrMode = 0.0f;
            }
            else
            {
                currentBrightnessSettingForVrMode = _currentBrightnessSettingForVrMode;
            }

            return Result.Success;
        }

        [CmifCommand(26)]
        public Result EnableVrMode()
        {
            _vrModeEnabled = true;

            // NOTE: The service checks _vrModeEnabled field value in a thread and then changes the screen brightness.
            //       Since we don't support that, it's fine to do nothing.

            return Result.Success;
        }

        [CmifCommand(27)]
        public Result DisableVrMode()
        {
            _vrModeEnabled = false;

            // NOTE: The service checks _vrModeEnabled field value in a thread and then changes the screen brightness.
            //       Since we don't support that, it's fine to do nothing.

            return Result.Success;
        }

        [CmifCommand(28)]
        public Result IsVrModeEnabled(out bool vrModeEnabled)
        {
            vrModeEnabled = _vrModeEnabled;

            return Result.Success;
        }

        [CmifCommand(29)]
        public Result IsAutoBrightnessControlSupported(out bool supported)
        {
            supported = true;

            return Result.Success;
        }
    }
}
