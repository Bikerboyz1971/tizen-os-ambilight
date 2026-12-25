using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Service;

static class Program
{
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }
    static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    static byte[] Range(int start, int count) => Enumerable.Range(start, count).Select(i => (byte)i).ToArray();
    static byte[] Response(byte[] payload) => new byte[4].Concat(payload).ToArray();
    static void Main()
    {
        byte[] key = Range(0, 16), local = Range(16, 16), remote = Range(48, 16), iv = Range(0, 12);
        // Independent expected bytes computed with Python cryptography AESGCM.
        Check(Hex(Tuya35.SessionKey(key, local, remote)) == "e40e238f2f6f96cf37fd7dd5e707cb1e", "session derivation");
        var packed = Tuya35.Pack(key, 9, 13, Encoding.UTF8.GetBytes("hello"), iv);
        Check(Hex(packed) == "000066990000000000090000000d00000021000102030405060708090a0bfb09cba209ebb8267ab9dfa4529a478ce7c513bf2300009966", "wire vector");
        var packet = Tuya35.ReadPacket(new MemoryStream(packed), key);
        Check(packet.Command == 13 && Encoding.UTF8.GetString(packet.Plain) == "hello", "authenticated unpack");
        packed[30] ^= 1;
        bool rejected = false;
        try { Tuya35.ReadPacket(new MemoryStream(packed), key); } catch { rejected = true; }
        Check(rejected, "tampered ciphertext rejected");
        Check(Hex(Convert.FromBase64String(LscOutput.Payload(new[] {1}, (120, 1000, 500)))) == "0001001401007803e801f48101", "known DP61 packet");
        Check(LscOutput.Color(new byte[] {0, 255, 0}, 0, 1) == (120, 1000, 400), "green, brightness cap");
        Check(LscOutput.Color(new byte[] {0, 0, 0}, 0, 1) == (0, 0, 0), "black");
        Check(LscOutput.Load("no-such-config.json") == null, "missing config disabled");
        Check(LscOutput.Load("tv/service/res/lsc.json") == null, "generic config disabled");
        // Exercise real TCP negotiation and acknowledgement with a local fake device.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var fake = Task.Run(() =>
        {
            using var client = listener.AcceptTcpClient();
            using var stream = client.GetStream();
            stream.ReadTimeout = 4000;
            var start = Tuya35.ReadPacket(stream, key);
            Check(start.Command == 3 && start.Plain.Length == 16, "client nonce");
            var reply = Tuya35.Pack(key, 1, 4, Response(remote.Concat(Tuya35.Mac(key, start.Plain)).ToArray()), Tuya35.RandomBytes(12));
            stream.Write(reply);
            var finish = Tuya35.ReadPacket(stream, key);
            Check(finish.Command == 5 && finish.Plain.SequenceEqual(Tuya35.Mac(key, remote)), "client HMAC");
            byte[] session = Tuya35.SessionKey(key, start.Plain, remote);
            var cmd = Tuya35.ReadPacket(stream, session);
            Check(cmd.Command == 13 && Encoding.ASCII.GetString(cmd.Plain, 0, 3) == "3.5", "encrypted control command");
            using var json = JsonDocument.Parse(cmd.Plain.AsMemory(15));
            Check(json.RootElement.GetProperty("data").GetProperty("dps").GetProperty("61").GetString() == "test", "DP61 JSON");
            stream.Write(Tuya35.Pack(session, 2, 13, Response(Array.Empty<byte>()), Tuya35.RandomBytes(12)));
        });
        using var device = new Tuya35(key);
        device.Connect(IPAddress.Loopback, port);
        device.Set(61, "test");
        Check(fake.Wait(5000), "TCP handshake and command ack");
    }
}
