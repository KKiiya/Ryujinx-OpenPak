namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// [OpenPak] Application credential template. The official release bakes the registered
    /// application token here into OpenPakAppSecrets.cs (which is gitignored). In custom/dev
    /// builds, this defaults to empty string and can be filled with a developer app id from
    /// https://openpak.org/developers.
    /// </summary>
    public static class OpenPakAppSecrets
    {
        public const string AppToken = "";
    }
}
