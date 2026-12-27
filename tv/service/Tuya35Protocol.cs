using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Service
{
    // Protocole LAN Tuya v3.5 (trames 0x00006699 ... 0x00009966) et encodage DPS LSC Smart Connect.
    static class Tuya35Protocol
    {
        public const uint PrefixV35 = 0x00006699;
        public const uint SuffixV35 = 0x00009966;
        public const int HeaderBytes = 18; // prefix(4) + ver/res(2) + seq(4) + cmd(4) + len(4)
        public const int FooterBytes = 4;  // suffix(4)
        public const int MinFrameBytes = HeaderBytes + Tuya35Crypto.GcmIvSize + Tuya35Crypto.GcmTagSize + FooterBytes; // 50

        // Commandes LAN Tuya
        public const uint CmdSessKeyNegStart  = 0x03;
        public const uint CmdSessKeyNegResp   = 0x04;
        public const uint CmdSessKeyNegFinish = 0x05;
        public const uint CmdStatus           = 0x08;
        public const uint CmdHeartbeat        = 0x09;
        public const uint CmdDpQuery          = 0x0A;
        public const uint CmdControlNew       = 0x0D; // 13
        public const uint CmdDpQueryNew       = 0x10; // 16

        // Codes d'erreur normalises (alignes sur TinyTuya : 904, 905, 914)
        public const int ErrNone    = 0;
        public const int ErrPayload = 904; // Payload inattendu / malforme
        public const int ErrOffline = 905; // Peripherique injoignable / coupure TCP
        public const int ErrKeyVer  = 914; // Echec tag GCM / HMAC (cle locale ou version invalide)

        // DPS LSC Smart Connect valides sur materiel reel
        public const string DpsPower     = "20";
        public const string DpsMode      = "21";
        public const string DpsColourHsv = "24";
        public const string DpsSegmented = "61";

        private static readonly byte[] Version35Header = CreateVersion35Header();

        private static byte[] CreateVersion35Header()
        {
            var h = new byte[15]; // "3.5" + 12 octets nuls
            h[0] = (byte)'3';
            h[1] = (byte)'.';
            h[2] = (byte)'5';
            return h;
        }

        public sealed class DecodedPacket
        {
            public uint Sequence { get; set; }
            public uint Command { get; set; }
            public uint? ReturnCode { get; set; }
            public byte[] Plaintext { get; set; }
        }

        // Charge utile binaire DPS 61 validee sur LSC Smart Connect 1.0.1 :
        // struct.pack(">BBBBBHHHBB", 0, 1, 0, 20, 1, h, s, v, 129, zone) -> 13 octets
        public static byte[] BuildSegmentPayloadBytes(int zoneOneBased, int hueDeg, int satPermille, int valPermille, byte flag = 129)
        {
            if (zoneOneBased < 1 || zoneOneBased > 20)
                throw new ArgumentOutOfRangeException(nameof(zoneOneBased), "Zone doit etre comprise entre 1 et 20.");

            ushort h = (ushort)Math.Clamp(hueDeg, 0, 360);
            ushort s = (ushort)Math.Clamp(satPermille, 0, 1000);
            ushort v = (ushort)Math.Clamp(valPermille, 0, 1000);

            byte[] buf = new byte[13];
            buf[0] = 0;
            buf[1] = 1;
            buf[2] = 0;
            buf[3] = 20;
            buf[4] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(5, 2), h);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(7, 2), s);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(9, 2), v);
            buf[11] = flag;
            buf[12] = (byte)zoneOneBased;
            return buf;
        }

        // DPS61: one HSV for a list of distinct physical zones. Existing one-zone bytes
        // are unchanged. Multi-zone variant is experimental on the target firmware.
        public static byte[] BuildGroupedSegmentPayloadBytes(IReadOnlyList<int> zones, int hue, int sat, int val)
        {
            if (zones == null || zones.Count < 1 || zones.Count > 20)
                throw new ArgumentOutOfRangeException(nameof(zones));
            var first = BuildSegmentPayloadBytes(zones[0], hue, sat, val);
            var result = new byte[12 + zones.Count];
            Array.Copy(first, result, 12);
            result[11] = (byte)(128 + zones.Count);
            var seen = new HashSet<int>();
            for (int i = 0; i < zones.Count; i++)
            {
                int zone = zones[i];
                if (zone < 1 || zone > 20 || !seen.Add(zone))
                    throw new ArgumentException("Invalid or duplicate zone.", nameof(zones));
                result[12 + i] = (byte)zone;
            }
            return result;
        }

        public static string BuildSegmentBase64(int zoneOneBased, int hueDeg, int satPermille, int valPermille, byte flag = 129)
            => Convert.ToBase64String(BuildSegmentPayloadBytes(zoneOneBased, hueDeg, satPermille, valPermille, flag));

        // Construit le bloc clair d'une commande CONTROL_NEW (0x0D) en v3.5 :
        // [15 octets "3.5\0..."] + JSON UTF-8 {"protocol":5,"t":<unix>,"data":{"dps":{...}}}
        public static byte[] BuildControlNewPlaintext(IDictionary<string, object> dps, long unixTimestampSec)
        {
            var root = new Dictionary<string, object>
            {
                ["protocol"] = 5,
                ["t"] = unixTimestampSec,
                ["data"] = new Dictionary<string, object>
                {
                    ["dps"] = dps
                }
            };
            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(root);
            byte[] plain = new byte[Version35Header.Length + jsonBytes.Length];
            Buffer.BlockCopy(Version35Header, 0, plain, 0, Version35Header.Length);
            Buffer.BlockCopy(jsonBytes, 0, plain, Version35Header.Length, jsonBytes.Length);
            return plain;
        }

        // Encode une trame Tuya v3.5 (0x00006699) chiffree en AES-128-GCM avec AAD = frame[4..18].
        public static byte[] EncodeFrameV35(byte[] key, uint seq, uint cmd, ReadOnlySpan<byte> plaintext, byte[] ivOverride = null)
        {
            Span<byte> iv = stackalloc byte[Tuya35Crypto.GcmIvSize];
            if (ivOverride != null)
            {
                if (ivOverride.Length != Tuya35Crypto.GcmIvSize)
                    throw new ArgumentException("ivOverride doit faire 12 octets.", nameof(ivOverride));
                ivOverride.AsSpan().CopyTo(iv);
            }
            else
            {
                RandomNumberGenerator.Fill(iv);
            }

            uint lengthField = (uint)(Tuya35Crypto.GcmIvSize + plaintext.Length + Tuya35Crypto.GcmTagSize);
            int totalBytes = HeaderBytes + (int)lengthField + FooterBytes;
            byte[] frame = new byte[totalBytes];
            Span<byte> span = frame.AsSpan();

            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(0, 4), PrefixV35);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(4, 2), 0); // version(1)=0, reserved(1)=0
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(6, 4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(10, 4), cmd);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(14, 4), lengthField);

            ReadOnlySpan<byte> aad = span.Slice(4, 14);
            iv.CopyTo(span.Slice(18, Tuya35Crypto.GcmIvSize));

            Span<byte> cipherSpan = span.Slice(30, plaintext.Length);
            Span<byte> tagSpan = span.Slice(30 + plaintext.Length, Tuya35Crypto.GcmTagSize);
            Tuya35Crypto.EncryptGcm(key, iv, plaintext, aad, cipherSpan, tagSpan);

            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(totalBytes - 4, 4), SuffixV35);
            return frame;
        }

        // Describes a rejected packet without returning any unauthenticated data.
        public sealed class AuthReject
        {
            public uint Command { get; set; }
            public uint Sequence { get; set; }
            public bool LocalKeyAuthenticated { get; set; }
            public bool LocalFinishAck { get; set; }
        }

        // Extrait et dechiffre une trame Tuya v3.5 depuis un tampon de reception TCP.
        // Retourne true si une trame complete a ete consommee (meme en cas d'erreur protocolaire signalee par errorCode).
        public static bool TryDecodeFrameV35(
            byte[] rxBuffer,
            ref int rxLen,
            byte[] key,
            out DecodedPacket packet,
            out int errorCode,
            out string errorDetail) =>
            TryDecodeFrameV35(rxBuffer, ref rxLen, key, out packet, out errorCode, out errorDetail, out _, null);

        // A second key is used only to classify failed session packets. It never
        // turns a session authentication failure into an accepted packet.
        public static bool TryDecodeFrameV35(
            byte[] rxBuffer, ref int rxLen, byte[] key,
            out DecodedPacket packet, out int errorCode, out string errorDetail,
            out AuthReject rejected, byte[] diagnosticLocalKey)
        {
            rejected = null;
            packet = null;
            errorCode = ErrNone;
            errorDetail = null;

            ReadOnlySpan<byte> span = rxBuffer.AsSpan(0, rxLen);
            int prefixPos = FindPrefix6699(span);
            if (prefixPos < 0)
            {
                ConsumeBytes(rxBuffer, ref rxLen, Math.Max(0, rxLen - 3));
                return false;
            }
            if (prefixPos > 0)
            {
                Buffer.BlockCopy(rxBuffer, prefixPos, rxBuffer, 0, rxLen - prefixPos);
                rxLen -= prefixPos;
                span = rxBuffer.AsSpan(0, rxLen);
            }

            if (rxLen < HeaderBytes)
                return false;

            uint seq = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(6, 4));
            uint cmd = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(10, 4));
            uint lenField = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(14, 4));

            if (lenField < Tuya35Crypto.GcmIvSize + Tuya35Crypto.GcmTagSize || lenField > rxBuffer.Length - HeaderBytes - FooterBytes)
            {
                errorCode = ErrPayload;
                errorDetail = $"Longueur Tuya 3.5 invalide ({lenField}).";
                rxLen = 0;
                return true;
            }

            int totalFrame = HeaderBytes + (int)lenField + FooterBytes;
            if (rxLen < totalFrame)
                return false;

            uint suffix = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(totalFrame - 4, 4));
            if (suffix != SuffixV35)
            {
                errorCode = ErrPayload;
                errorDetail = $"Suffixe Tuya 3.5 invalide (0x{suffix:X8}).";
                ConsumeBytes(rxBuffer, ref rxLen, 4);
                return true;
            }

            ReadOnlySpan<byte> aad = span.Slice(4, 14);
            ReadOnlySpan<byte> iv = span.Slice(18, Tuya35Crypto.GcmIvSize);
            int cipherLen = (int)lenField - Tuya35Crypto.GcmIvSize - Tuya35Crypto.GcmTagSize;
            ReadOnlySpan<byte> cipher = span.Slice(30, cipherLen);
            ReadOnlySpan<byte> tag = span.Slice(30 + cipherLen, Tuya35Crypto.GcmTagSize);

            byte[] rawPlain;
            try
            {
                rawPlain = Tuya35Crypto.DecryptGcm(key, iv, cipher, tag, aad);
            }
            catch (CryptographicException)
            {
                rejected = new AuthReject { Command = cmd, Sequence = seq };
                if (diagnosticLocalKey != null && cmd == CmdSessKeyNegFinish)
                {
                    try
                    {
                        byte[] diagnostic = Tuya35Crypto.DecryptGcm(diagnosticLocalKey, iv, cipher, tag, aad);
                        rejected.LocalKeyAuthenticated = true;
                        rejected.LocalFinishAck = cmd == CmdSessKeyNegFinish &&
                            (diagnostic.Length == 0 || (diagnostic.Length == 4 &&
                            BinaryPrimitives.ReadUInt32BigEndian(diagnostic) == 0));
                        CryptographicOperations.ZeroMemory(diagnostic);
                    }
                    catch (CryptographicException) { }
                }
                errorCode = ErrKeyVer;
                errorDetail = "Echec d'authentification AES-GCM (914).";
                return true;
            }
            finally { ConsumeBytes(rxBuffer, ref rxLen, totalFrame); }

            uint? retCode = null;
            byte[] body = rawPlain;

            // Les trames appareil -> client debutent generalement par un retcode uint32 BE (souvent 0).
            if (cmd == CmdSessKeyNegResp)
            {
                if (rawPlain.Length == 52)
                {
                    retCode = BinaryPrimitives.ReadUInt32BigEndian(rawPlain.AsSpan(0, 4));
                    body = rawPlain.AsSpan(4, 48).ToArray();
                }
                else if (rawPlain.Length != 48)
                {
                    errorCode = ErrPayload;
                    errorDetail = $"Taille reponse handshake 0x04 inattendue ({rawPlain.Length} octets).";
                    return true;
                }
            }
            else if (rawPlain.Length >= 4)
            {
                uint candidate = BinaryPrimitives.ReadUInt32BigEndian(rawPlain.AsSpan(0, 4));
                if (rawPlain.Length == 4 || candidate == 0 || (rawPlain.Length > 4 && (rawPlain[4] == (byte)'{' || rawPlain[4] == (byte)'3')))
                {
                    retCode = candidate;
                    body = rawPlain.AsSpan(4).ToArray();
                }
            }

            packet = new DecodedPacket
            {
                Sequence = seq,
                Command = cmd,
                ReturnCode = retCode,
                Plaintext = body
            };
            return true;
        }

        private static void ConsumeBytes(byte[] buf, ref int len, int count)
        {
            int rem = len - count;
            if (rem > 0)
                Buffer.BlockCopy(buf, count, buf, 0, rem);
            len = Math.Max(0, rem);
        }

        private static int FindPrefix6699(ReadOnlySpan<byte> s)
        {
            for (int i = 0; i <= s.Length - 4; i++)
            {
                if (s[i] == 0x00 && s[i + 1] == 0x00 && s[i + 2] == 0x66 && s[i + 3] == 0x99)
                    return i;
            }
            return -1;
        }

        // Conversion RGB 8 bits -> HSV Tuya (H: 0..360, S: 0..1000, V: 0..1000)
        public static (int h, int s, int v) RgbToHsvTuya(byte r, byte g, byte b)
        {
            double rf = r / 255.0;
            double gf = g / 255.0;
            double bf = b / 255.0;
            double max = Math.Max(rf, Math.Max(gf, bf));
            double min = Math.Min(rf, Math.Min(gf, bf));
            double delta = max - min;

            double h = 0.0;
            if (delta > 1e-6)
            {
                if (max == rf) h = 60.0 * (((gf - bf) / delta) % 6.0);
                else if (max == gf) h = 60.0 * (((bf - rf) / delta) + 2.0);
                else h = 60.0 * (((rf - gf) / delta) + 4.0);
                if (h < 0.0) h += 360.0;
            }
            double s = max <= 1e-6 ? 0.0 : (delta / max);
            int hi = ((int)Math.Round(h)) % 360;
            int si = Math.Clamp((int)Math.Round(s * 1000.0), 0, 1000);
            int vi = Math.Clamp((int)Math.Round(max * 1000.0), 0, 1000);
            return (hi, si, vi);
        }
    }
}