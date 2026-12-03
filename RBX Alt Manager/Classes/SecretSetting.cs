using System;
using System.Security.Cryptography;
using System.Text;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Encrypts small secrets (e.g. the default proxy with its password) for storage in RAMSettings.ini,
    /// using Windows DPAPI for the current user. Stored form: "dpapi:" + base64.
    /// Plain values from older versions are read as-is so they can be migrated on the next save.
    /// </summary>
    internal static class SecretSetting
    {
        private const string Prefix = "dpapi:";

        /// <summary>Returned when a stored value cannot be decrypted. Deliberately not a valid proxy, so routes fail closed.</summary>
        internal const string Undecryptable = "undecryptable://setting";

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RAM.SecretSetting.v1");

        public static bool IsProtected(string Stored) => Stored != null && Stored.StartsWith(Prefix, StringComparison.Ordinal);

        public static string Protect(string Value)
        {
            if (string.IsNullOrEmpty(Value)) return Value;

            return Prefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(Value), Entropy, DataProtectionScope.CurrentUser));
        }

        public static string Unprotect(string Stored)
        {
            if (string.IsNullOrEmpty(Stored) || !IsProtected(Stored)) return Stored;

            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(Stored.Substring(Prefix.Length)), Entropy, DataProtectionScope.CurrentUser)); }
            catch (FormatException) { return Undecryptable; }
            catch (CryptographicException) { return Undecryptable; }
        }
    }
}
