using System;
using System.Security.Cryptography;
using System.Text;

namespace Service
{
    // Primitives cryptographiques Tuya v3.5 compatibles tizen60 (.NET Core 3.1) :
    // - AES-128-GCM (IV 12 octets, Tag 16 octets, AAD 14 octets sur trames 0x00006699)
    // - HMAC-SHA256 pour l'authentification mutuelle des nonces (0x04 / 0x05)
    // - Derivation de cle de session ephemere Tuya 3.5
    static class Tuya35Crypto
    {
        public const int KeySize = 16;
        public const int NonceSize = 16;
        public const int GcmIvSize = 12;
        public const int GcmTagSize = 16;

        public static byte[] ParseLocalKey(string localKey)
        {
            if (string.IsNullOrEmpty(localKey))
                throw new ArgumentException("Cle locale Tuya manquante.");
            byte[] raw = Encoding.UTF8.GetBytes(localKey);
            if (raw.Length != KeySize)
                throw new ArgumentException($"La cle locale Tuya doit comporter exactement {KeySize} octets (recu {raw.Length}).");
            return raw;
        }

        public static void EncryptGcm(
            byte[] key,
            ReadOnlySpan<byte> iv12,
            ReadOnlySpan<byte> plaintext,
            ReadOnlySpan<byte> aad,
            Span<byte> ciphertextOut,
            Span<byte> tag16Out)
        {
            if (key == null || key.Length != KeySize)
                throw new ArgumentException("Cle AES-128 invalide.", nameof(key));
            if (iv12.Length != GcmIvSize)
                throw new ArgumentException("IV GCM doit faire 12 octets.", nameof(iv12));
            if (tag16Out.Length != GcmTagSize)
                throw new ArgumentException("Tag GCM doit faire 16 octets.", nameof(tag16Out));

            using var aes = new AesGcm(key);
            aes.Encrypt(iv12, plaintext, ciphertextOut, tag16Out, aad);
        }

        public static byte[] DecryptGcm(
            byte[] key,
            ReadOnlySpan<byte> iv12,
            ReadOnlySpan<byte> ciphertext,
            ReadOnlySpan<byte> tag16,
            ReadOnlySpan<byte> aad)
        {
            if (key == null || key.Length != KeySize)
                throw new ArgumentException("Cle AES-128 invalide.", nameof(key));
            if (iv12.Length != GcmIvSize)
                throw new CryptographicException("IV GCM invalide.");
            if (tag16.Length != GcmTagSize)
                throw new CryptographicException("Tag GCM invalide.");

            byte[] plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key);
            aes.Decrypt(iv12, ciphertext, tag16, plaintext, aad);
            return plaintext;
        }

        // Derivation officielle Tuya v3.5 :
        // xor = clientNonce[0..16] ^ deviceNonce[0..16]
        // sessionKey = ciphertext de AES-128-GCM(key = localKey, iv = clientNonce[0..12], plaintext = xor, aad = vide)
        public static byte[] DeriveSessionKeyV35(byte[] localKey, ReadOnlySpan<byte> clientNonce16, ReadOnlySpan<byte> deviceNonce16)
        {
            if (clientNonce16.Length != NonceSize || deviceNonce16.Length != NonceSize)
                throw new ArgumentException("Les nonces Tuya 3.5 doivent faire 16 octets.");

            Span<byte> xored = stackalloc byte[NonceSize];
            for (int i = 0; i < NonceSize; i++)
                xored[i] = (byte)(clientNonce16[i] ^ deviceNonce16[i]);

            byte[] sessionKey = new byte[KeySize];
            Span<byte> tag = stackalloc byte[GcmTagSize];
            EncryptGcm(localKey, clientNonce16.Slice(0, GcmIvSize), xored, ReadOnlySpan<byte>.Empty, sessionKey, tag);
            return sessionKey;
        }

        public static byte[] HmacSha256(byte[] key, ReadOnlySpan<byte> data)
        {
            using var hmac = new HMACSHA256(key);
            return hmac.ComputeHash(data.ToArray());
        }

        public static bool FixedTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
    }
}