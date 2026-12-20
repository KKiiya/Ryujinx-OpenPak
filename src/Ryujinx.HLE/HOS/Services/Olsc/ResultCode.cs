namespace Ryujinx.HLE.HOS.Services.Olsc
{
    enum ResultCode
    {
        ModuleId = 179,
        ErrorCodeShift = 9,

        Success = 0,

        NullArgument = (100 << ErrorCodeShift) | ModuleId,
        NotInitialized = (101 << ErrorCodeShift) | ModuleId,

        SaveDataBackupInfoCacheNotFound = (1200 << ErrorCodeShift) | ModuleId,

        OpenPakUnavailable = (900 << ErrorCodeShift) | ModuleId,
        OpenPakNetworkError = (901 << ErrorCodeShift) | ModuleId,
        OpenPakServerRefused = (902 << ErrorCodeShift) | ModuleId,
        OpenPakNoLocalSave = (903 << ErrorCodeShift) | ModuleId,
        OpenPakInvalidIsland = (904 << ErrorCodeShift) | ModuleId,
        OpenPakNotDone = (905 << ErrorCodeShift) | ModuleId,
    }
}
