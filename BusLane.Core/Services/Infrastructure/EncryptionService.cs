namespace BusLane.Services.Infrastructure;

using System.Security.Cryptography;
using System.Text;
using Serilog;

/// <summary>
/// Encrypts sensitive data with AES-256-GCM and a random key stored per user.
/// Text written by older releases used AES-256-CBC and a key derived from machine and user names,
/// which can be guessed. It can still be read, but is never written again.
/// </summary>
public class EncryptionService : IEncryptionService
{
    private const string LegacyPrefix = "ENC:";
    // Older releases cannot decode this as base64, so after a downgrade they keep the entry untouched
    private const string EncryptionPrefix = "ENC:v2:";
    private const int KeySize = 256;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int BlockSize = 128;
    private const int SaltSize = 16;
    private const int IvSize = 16;
    private const int Iterations = 100000;

    private readonly string _legacyKeyPath;
    private readonly string _legacyEntropy;
    private readonly string _keyPath;
    private readonly object _keyLock = new();
    private byte[]? _key;

    public EncryptionService()
        : this(AppPaths.EncryptionKey, GetLegacyEntropy())
    {
    }

    internal EncryptionService(string legacyKeyPath, string legacyEntropy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyKeyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyEntropy);

        _legacyKeyPath = legacyKeyPath;
        _legacyEntropy = legacyEntropy;
        _keyPath = Path.ChangeExtension(legacyKeyPath, ".v2.key");
    }

    private static byte[] LoadKey(string keyPath)
    {
        var key = Convert.FromBase64String(File.ReadAllText(keyPath));
        if (key.Length != KeySize / 8)
        {
            throw new CryptographicException("Persisted encryption key has an invalid length.");
        }

        return key;
    }

    private byte[] GetKey(bool createIfMissing)
    {
        lock (_keyLock)
        {
            if (_key == null)
            {
                if (createIfMissing && !File.Exists(_keyPath))
                {
                    CreateKey();
                }

                _key = LoadKey(_keyPath);
            }

            return _key;
        }
    }

    private void CreateKey()
    {
        // Two BusLane processes may start together, and both must end up with the same key.
        // File.Move without overwrite is not enough: on Unix it can still replace a file created meanwhile.
        using var processLock = OpenLockFile($"{_keyPath}.lock");
        if (!File.Exists(_keyPath))
        {
            AppPaths.CreateSecureFile(
                _keyPath,
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySize / 8)));
        }
    }

    private static FileStream OpenLockFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static string GetLegacyEntropy()
    {
        var entropyBuilder = new StringBuilder();
        entropyBuilder.Append(Environment.MachineName);
        entropyBuilder.Append(Environment.UserName);
        entropyBuilder.Append("BusLane-v1-SecureStorage");
        entropyBuilder.Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return entropyBuilder.ToString();
    }

    private static byte[] DeriveMasterKey(string legacyEntropy)
    {
        var entropyBytes = Encoding.UTF8.GetBytes(legacyEntropy);
        var fixedSalt = "BusLane-Master-Key-Salt-2025"u8.ToArray();

        return Rfc2898DeriveBytes.Pbkdf2(
            entropyBytes, 
            fixedSalt, 
            Iterations, 
            HashAlgorithmName.SHA256,
            KeySize / 8);
    }
    
    public string Encrypt(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return plainText;

        try
        {
            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            var result = new byte[NonceSize + TagSize + plainBytes.Length];
            var nonce = result.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);

            using var aes = new AesGcm(GetKey(createIfMissing: true), TagSize);
            aes.Encrypt(
                nonce,
                plainBytes,
                result.AsSpan(NonceSize + TagSize),
                result.AsSpan(NonceSize, TagSize));

            return EncryptionPrefix + Convert.ToBase64String(result);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Encryption failed");
            throw new CryptographicException("Failed to encrypt data", ex);
        }
    }
    
    public string? Decrypt(string encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText))
            return encryptedText;
            
        // If not encrypted, return as-is (for backward compatibility)
        if (!IsEncrypted(encryptedText))
            return encryptedText;
            
        try
        {
            return IsLegacyEncrypted(encryptedText)
                ? DecryptLegacy(encryptedText)
                : DecryptCurrent(encryptedText);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Decryption failed - data may be corrupted or encrypted with different key");
            return null;
        }
    }

    private string DecryptCurrent(string encryptedText)
    {
        var data = Convert.FromBase64String(encryptedText[EncryptionPrefix.Length..]).AsSpan();
        var plainBytes = new byte[data.Length - NonceSize - TagSize];
        using var aes = new AesGcm(GetKey(createIfMissing: false), TagSize);
        aes.Decrypt(data[..NonceSize], data[(NonceSize + TagSize)..], data.Slice(NonceSize, TagSize), plainBytes);
        return Encoding.UTF8.GetString(plainBytes);
    }

    private string? DecryptLegacy(string encryptedText)
    {
        var masterKey = File.Exists(_legacyKeyPath) ? LoadKey(_legacyKeyPath) : DeriveMasterKey(_legacyEntropy);
        var encryptedData = Convert.FromBase64String(encryptedText[LegacyPrefix.Length..]);

        if (encryptedData.Length < SaltSize + IvSize + 1)
            return null;

        // Extract salt, IV, and encrypted bytes
        var salt = new byte[SaltSize];
        var iv = new byte[IvSize];
        var cipherBytes = new byte[encryptedData.Length - SaltSize - IvSize];

        Buffer.BlockCopy(encryptedData, 0, salt, 0, SaltSize);
        Buffer.BlockCopy(encryptedData, SaltSize, iv, 0, IvSize);
        Buffer.BlockCopy(encryptedData, SaltSize + IvSize, cipherBytes, 0, cipherBytes.Length);

        // Derive the same encryption key
        var key = Rfc2898DeriveBytes.Pbkdf2(
            masterKey,
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize / 8);

        // Decrypt using AES-256-CBC
        using var aes = Aes.Create();
        aes.KeySize = KeySize;
        aes.BlockSize = BlockSize;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key;
        aes.IV = iv;

        using var decryptor = aes.CreateDecryptor();
        var decryptedBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
        return Encoding.UTF8.GetString(decryptedBytes);
    }

    public bool IsEncrypted(string text)
    {
        return !string.IsNullOrEmpty(text) && text.StartsWith(LegacyPrefix, StringComparison.Ordinal);
    }

    public bool IsLegacyEncrypted(string text)
    {
        return IsEncrypted(text) && !text.StartsWith(EncryptionPrefix, StringComparison.Ordinal);
    }
}
