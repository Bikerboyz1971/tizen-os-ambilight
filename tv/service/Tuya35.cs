using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace Service
{
    // Tuya LAN protocol 3.5. Independent implementation; no cloud access or key logging.
    // Wire format, handshake and session derivation cross-checked against TinyTuya.
    sealed class Tuya35 : IDisposable
    {
        private readonly byte[] _localKey;
        private byte[] _session;
        private TcpClient _client;
        private NetworkStream _stream;
        private uint _seq;
        private const uint Prefix = 0x6699, Suffix = 0x9966;

        public Tuya35(byte[] localKey)
        {
            if (localKey == null || localKey.Length != 16) throw new ArgumentException("Expected 16-byte local key");
            _localKey = (byte[])localKey.Clone();
        }

        internal static byte[] RandomBytes(int size)
        {
            var bytes = new byte[size];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            return bytes;
        }

        internal static byte[] Gcm(bool encrypt, byte[] key, byte[] nonce, byte[] input, byte[] aad)
        {
            var cipher = new GcmBlockCipher(new AesEngine());
            cipher.Init(encrypt, new AeadParameters(new KeyParameter(key), 128, nonce, aad));
            var output = new byte[cipher.GetOutputSize(input.Length)];
            int count = cipher.ProcessBytes(input, 0, input.Length, output, 0);
            count += cipher.DoFinal(output, count);
            if (count != output.Length) throw new IOException("Unexpected GCM length");
            return output;
        }

        internal static byte[] Mac(byte[] key, byte[] bytes)
        {
            using var hmac = new HMACSHA256(key);
            return hmac.ComputeHash(bytes);
        }

        internal static byte[] SessionKey(byte[] key, byte[] local, byte[] remote)
        {
            if (local.Length != 16 || remote.Length != 16) throw new IOException("Invalid nonce");
            var xor = new byte[16];
            for (int i = 0; i < 16; i++) xor[i] = (byte)(local[i] ^ remote[i]);
            return Gcm(true, key, local.AsSpan(0, 12).ToArray(), xor, null).AsSpan(0, 16).ToArray();
        }

        internal static byte[] Pack(byte[] key, uint seq, uint cmd, byte[] plain, byte[] nonce)
        {
            if (nonce.Length != 12) throw new ArgumentException("Invalid IV");
            var result = new byte[18 + 12 + plain.Length + 16 + 4];
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), Prefix);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(6, 4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(10, 4), cmd);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(14, 4), (uint)(12 + plain.Length + 16));
            nonce.CopyTo(result, 18);
            Gcm(true, key, nonce, plain, result.AsSpan(4, 14).ToArray()).CopyTo(result, 30);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(result.Length - 4), Suffix);
            return result;
        }

        private static byte[] ReadExact(Stream stream, int length)
        {
            var bytes = new byte[length];
            for (int offset = 0; offset < length;)
            {
                int n = stream.Read(bytes, offset, length - offset);
                if (n == 0) throw new EndOfStreamException();
                offset += n;
            }
            return bytes;
        }

        internal static (uint Command, byte[] Plain) ReadPacket(Stream stream, byte[] key)
        {
            var header = ReadExact(stream, 18);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != Prefix) throw new IOException("Invalid packet prefix");
            uint cmd = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(10));
            uint len = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(14));
            if (len < 28 || len > 65536) throw new IOException("Invalid packet size");
            var body = ReadExact(stream, (int)len + 4);
            if (BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan((int)len)) != Suffix) throw new IOException("Invalid packet suffix");
            byte[] plain = Gcm(false, key, body.AsSpan(0, 12).ToArray(), body.AsSpan(12, (int)len - 12).ToArray(), header.AsSpan(4).ToArray());
            return (cmd, plain);
        }

        internal static byte[] ResponsePayload(byte[] plain)
        {
            if (plain.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(plain) != 0)
                throw new IOException("Device returned a nonzero or missing status");
            return plain.AsSpan(4).ToArray();
        }

        private void Send(uint cmd, byte[] plain, byte[] key)
        {
            var packet = Pack(key, ++_seq, cmd, plain, RandomBytes(12));
            _stream.Write(packet, 0, packet.Length);
        }

        private byte[] Receive(uint expectedCmd, byte[] key)
        {
            // Device may send unsolicited status before the command acknowledgement.
            for (int i = 0; i < 6; i++)
            {
                var response = ReadPacket(_stream, key);
                if (response.Command == expectedCmd) return ResponsePayload(response.Plain);
            }
            throw new IOException("Expected response not received");
        }

        public void Connect(IPAddress address, int port = 6668)
        {
            Dispose();
            try
            {
                _client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true, ReceiveTimeout = 1500, SendTimeout = 1500 };
                var task = _client.ConnectAsync(address, port);
                if (!task.Wait(2000)) throw new IOException("Connect timeout");
                _stream = _client.GetStream();
                _stream.ReadTimeout = 1500;
                _stream.WriteTimeout = 1500;
                _seq = 0;
                byte[] local = RandomBytes(16);
                Send(3, local, _localKey);
                byte[] reply = Receive(4, _localKey);
                if (reply.Length < 48) throw new IOException("Invalid negotiation reply");
                byte[] remote = reply.AsSpan(0, 16).ToArray();
                if (!CryptographicOperations.FixedTimeEquals(Mac(_localKey, local), reply.AsSpan(16, 32)))
                    throw new IOException("Negotiation authentication failed");
                Send(5, Mac(_localKey, remote), _localKey);
                _session = SessionKey(_localKey, local, remote);
            }
            catch { Dispose(); throw; }
        }

        internal static byte[] ControlPayload(int dp, object value)
        {
            string json = JsonSerializer.Serialize(new { protocol = 5, t = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                data = new { dps = new System.Collections.Generic.Dictionary<string, object> { [dp.ToString(System.Globalization.CultureInfo.InvariantCulture)] = value } } });
            byte[] body = Encoding.UTF8.GetBytes(json);
            var plain = new byte[15 + body.Length];
            Encoding.ASCII.GetBytes("3.5").CopyTo(plain, 0);
            body.CopyTo(plain, 15);
            return plain;
        }

        public void Set(int dp, object value)
        {
            if (_session == null) throw new IOException("No session");
            Send(13, ControlPayload(dp, value), _session);
            Receive(13, _session);
        }

        public void Dispose()
        {
            _client?.Close();
            _client = null;
            _stream = null;
            if (_session != null) Array.Clear(_session, 0, _session.Length);
            _session = null;
        }
    }
}
