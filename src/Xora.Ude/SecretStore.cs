using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Xora.Ude
{
    /// <summary>
    /// Secrets Xora itself has to keep (only the Azure DevOps personal access token). Encrypted with Windows DPAPI
    /// for the current user (plus a fixed entropy), so the file is useless to another account or machine. Microsoft
    /// account tokens are never stored by Xora: PAC CLI keeps them in its own MSAL cache.
    /// </summary>
    public sealed class SecretStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Xora.Ude.SecretStore.v1");
        private readonly string folder;

        public SecretStore(string folder)
        {
            this.folder = folder;
        }

        public bool Has(string name) => File.Exists(PathOf(name));

        public void Set(string name, string secret)
        {
            if (string.IsNullOrEmpty(secret))
            {
                Remove(name);
                return;
            }

            Directory.CreateDirectory(folder);
            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(PathOf(name), data);
        }

        public string Get(string name)
        {
            var file = PathOf(name);
            if (!File.Exists(file))
            {
                return null;
            }

            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(file), Entropy, DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException)
            {
                return null; // another user's or machine's file
            }
        }

        public void Remove(string name)
        {
            var file = PathOf(name);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }

        private string PathOf(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new ArgumentException("Invalid secret name.", nameof(name));
            }

            return Path.Combine(folder, name + ".bin");
        }
    }
}
