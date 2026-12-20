using System;

namespace Ryujinx.Common
{
    /// <summary>
    /// </summary>
    public static class OpenPakGameVersion
    {
        /// <summary>
        /// </summary>
        public static bool IsExactly(string installed, string required)
        {
            if (string.IsNullOrWhiteSpace(installed) || string.IsNullOrWhiteSpace(required))
            {
                return false;
            }

            if (string.Equals(installed.Trim(), required.Trim(), StringComparison.Ordinal))
            {
                return true;
            }

            return TryParse(installed, out Version have) && TryParse(required, out Version need) && have == need;
        }

        /// <summary>
        /// </summary>
        public static bool TryParse(string text, out Version version)
        {
            version = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string s = text.Trim();
            if (s.Length > 1 && (s[0] == 'v' || s[0] == 'V'))
            {
                s = s[1..];
            }

            string[] parts = s.Split('.');
            if (parts.Length is < 1 or > 4)
            {
                return false;
            }

            int[] values = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (p.Length == 0 || p.Length > 9)
                {
                    return false;
                }

                foreach (char c in p)
                {
                    if (c is < '0' or > '9')
                    {
                        return false;
                    }
                }

                values[i] = int.Parse(p, System.Globalization.CultureInfo.InvariantCulture);
            }

            version = new Version(values[0], values[1], values[2], values[3]);

            return true;
        }
    }
}
