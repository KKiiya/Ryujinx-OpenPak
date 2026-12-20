namespace Ryujinx.Ava.Common
{
    /// <summary>
    /// The application identity this build presents to OpenPak. A release carries it in
    /// <see cref="OpenPakAppSecrets.AppToken"/> (written at release time); a development build,
    /// which carries none, reads it from a local file next to the program
    /// (openpak_client_id.txt, never committed) so that it can sign in as well.
    /// </summary>
    public static class OpenPakAppIdentity
    {
        public static string Id => _id.Value;

        private static readonly System.Lazy<string> _id = new(() =>
        {
            string baked = OpenPakAppSecrets.AppToken;

            if (!string.IsNullOrEmpty(baked))
            {
                return baked;
            }

            try
            {
                string file = System.IO.Path.Combine(System.AppContext.BaseDirectory, "openpak_client_id.txt");

                return System.IO.File.Exists(file) ? System.IO.File.ReadAllText(file).Trim() : "";
            }
            catch (System.Exception)
            {
                return "";
            }
        });
    }
}
