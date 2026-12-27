using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace WinGovernor.Services.Storage
{
    /// <summary>
    /// Stores a single BYOK API key encrypted with Windows DPAPI (CurrentUser scope).
    /// Plaintext keys are never written to disk, registry, or logs.
    /// </summary>
    internal sealed class AdvisorSecretStore
    {
        internal const string DefaultKeyPath = AppPreferences.DefaultKeyPath;
        internal const string ApiKeyValueName = "AdvisorApiKeyDpapi";

        private static readonly byte[] DefaultEntropy =
            Encoding.UTF8.GetBytes("WinGovernor.StorageAiAdvisor.ApiKey.v1");

        private readonly RegistryKey _root;
        private readonly string _subKeyPath;
        private readonly byte[] _entropy;

        public AdvisorSecretStore(
            RegistryKey? root = null,
            string? subKeyPath = null,
            byte[]? entropy = null)
        {
            _root = root ?? Registry.CurrentUser;
            _subKeyPath = string.IsNullOrWhiteSpace(subKeyPath) ? DefaultKeyPath : subKeyPath;
            _entropy = entropy ?? DefaultEntropy;
        }

        public bool HasApiKey()
        {
            try
            {
                using RegistryKey? key = _root.OpenSubKey(_subKeyPath);
                if (key?.GetValue(ApiKeyValueName) is not string encoded || string.IsNullOrWhiteSpace(encoded))
                    return false;
                return TryUnprotect(encoded) is { Length: > 0 };
            }
            catch
            {
                return false;
            }
        }

        public void SaveApiKey(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                ClearApiKey();
                return;
            }

            string trimmed = apiKey.Trim();
            byte[] plainBytes = Encoding.UTF8.GetBytes(trimmed);
            try
            {
                byte[] protectedBytes = ProtectedData.Protect(
                    plainBytes,
                    _entropy,
                    DataProtectionScope.CurrentUser);
                string encoded = Convert.ToBase64String(protectedBytes);

                using RegistryKey key = _root.CreateSubKey(_subKeyPath)
                    ?? throw new InvalidOperationException("Unable to open settings registry key for API key storage.");
                key.SetValue(ApiKeyValueName, encoded, RegistryValueKind.String);
            }
            finally
            {
                Array.Clear(plainBytes, 0, plainBytes.Length);
            }
        }

        public string? LoadApiKey()
        {
            try
            {
                using RegistryKey? key = _root.OpenSubKey(_subKeyPath);
                if (key?.GetValue(ApiKeyValueName) is not string encoded || string.IsNullOrWhiteSpace(encoded))
                    return null;
                return TryUnprotect(encoded);
            }
            catch
            {
                return null;
            }
        }

        public void ClearApiKey()
        {
            try
            {
                using RegistryKey? key = _root.OpenSubKey(_subKeyPath, writable: true);
                key?.DeleteValue(ApiKeyValueName, throwOnMissingValue: false);
            }
            catch
            {
            }
        }

        private string? TryUnprotect(string base64Ciphertext)
        {
            byte[]? plainBytes = null;
            try
            {
                byte[] cipherBytes = Convert.FromBase64String(base64Ciphertext);
                plainBytes = ProtectedData.Unprotect(
                    cipherBytes,
                    _entropy,
                    DataProtectionScope.CurrentUser);
                string value = Encoding.UTF8.GetString(plainBytes);
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (plainBytes != null)
                    Array.Clear(plainBytes, 0, plainBytes.Length);
            }
        }
    }
}
