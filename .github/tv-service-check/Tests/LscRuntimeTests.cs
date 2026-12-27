using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Service
{
    static partial class Program
    {
        private static EdgeFrame SolidEdge(byte r, byte g, byte b)
        {
            var rgb = new byte[42];
            for (int i = 0; i < rgb.Length; i += 3)
            { rgb[i] = r; rgb[i+1] = g; rgb[i+2] = b; }
            return new EdgeFrame(5, 2, rgb);
        }

        private static void LscRuntimeTests()
        {
            // Distinct per-edge colors: yellow bottom must never become a U-zone.
            var rgb = new byte[42];
            var colors = new byte[][] { new byte[]{255,0,0}, new byte[]{0,255,0}, new byte[]{255,255,0}, new byte[]{0,0,255} };
            var counts = new[] {5,2,5,2}; int cursor = 0;
            for (int side = 0; side < 4; side++)
                for (int j = 0; j < counts[side]; j++, cursor += 3)
                    Buffer.BlockCopy(colors[side], 0, rgb, cursor, 3);
            var frame = new EdgeFrame(5, 2, rgb);
            var mapped = LscTuyaOutput.MapEdgesToZones(frame, 20, true, 0);
            Check(mapped[2] == 255 && mapped[9*3] == 255 && mapped[19*3+1] == 255, "LSC U starts left, top red, ends right");
            bool noBottom = true;
            for (int i = 0; i < 20; i++) if (mapped[i*3] == 255 && mapped[i*3+1] == 255) noBottom = false;
            Check(noBottom, "LSC U excludes bottom");
            var reversed = LscTuyaOutput.MapEdgesToZones(frame, 20, false, 0);
            var shifted = LscTuyaOutput.MapEdgesToZones(frame, 20, true, 1);
            Check(reversed[1] == 255 && shifted[5] == 255 && shifted[1] == 255, "LSC U direction and start offset");
            var candidates = new List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> { (0, 200, 0,0,0,1), (1, 100,0,0,0,8) };
            Check(LscTuyaOutput.SelectZone(candidates).zoneIndex == 1, "LSC older change cannot starve");

            // Grouping geometry: partition every actual segment once, even reversed/offset.
            foreach (int mode in new[] {3,6})
            {
                var groups = LscTuyaOutput.BuildZoneGroups(20, false, 3, mode);
                var seen = new HashSet<int>(); int count = 0; bool unique = true;
                foreach (var group in groups)
                {
                    if (group == null) continue;
                    count++;
                    foreach (int z in group) unique &= seen.Add(z);
                }
                Check(count == mode && unique && seen.Count == 20, $"LSC {mode} groups cover 20 zones exactly once");
                var grouped = LscTuyaOutput.MapEdgesToZones(frame, 20, false, 3);
                LscTuyaOutput.AverageGroupColors(grouped, groups);
                bool same = true;
                foreach (var group in groups)
                    if (group != null)
                        foreach (int z in group)
                            for (int c = 0; c < 3; c++) same &= grouped[z*3+c] == grouped[group[0]*3+c];
                Check(same, $"LSC {mode} groups have uniform color");
            }
            Check(Convert.ToHexString(Tuya35Protocol.BuildGroupedSegmentPayloadBytes(new[] {1,5,10},120,1000,500)).ToLowerInvariant()
                == "0001001401007803e801f48301050a", "LSC grouped wire vector");
            Check(Convert.ToHexString(Tuya35Protocol.BuildGroupedSegmentPayloadBytes(new[] {1},120,1000,500)).ToLowerInvariant()
                == "0001001401007803e801f48101", "LSC singleton wire compatibility");
            bool invalid = false;
            try { Tuya35Protocol.BuildGroupedSegmentPayloadBytes(new[] {1,1}, 0,0,0); }
            catch (ArgumentException) { invalid = true; }
            Check(invalid, "LSC rejects duplicated group indices");

            // Actual loopback TCP session; no real IP or credentials. Verify the writer
            // progresses without ACK, resends on rejection, and recovers after FIN.
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            var server = Task.Run(() =>
            {
                using (var client = listener.AcceptTcpClient())
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    var session = LscMockHandshake(stream, key);
                    var red = LscMockReadZone(stream, session);
                    if (red.hue != 0) throw new IOException("expected red");
                    // Deliberately omit ACK, real firmware ACK behavior is unconfirmed.
                    Volatile.Write(ref stage, 1);
                    var green = LscMockReadZone(stream, session);
                    if (green.hue != 120) throw new IOException("expected green after missing ACK");
                    var rejected = Tuya35Protocol.EncodeFrameV35(session, green.seq, Tuya35Protocol.CmdControlNew, new byte[]{0,0,0,1});
                    stream.Write(rejected, 0, rejected.Length);
                    var retried = LscMockReadZone(stream, session);
                    if (retried.hue != 120) throw new IOException("expected rejected zone resend");
                    Volatile.Write(ref stage, 2);
                }
                using (var client = listener.AcceptTcpClient())
                {
                    client.ReceiveTimeout = 5000;
                    var session = LscMockHandshake(client.GetStream(), key);
                    var blue = LscMockReadZone(client.GetStream(), session);
                    if (blue.hue != 240) throw new IOException("expected blue after reconnect");
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 1, SmoothingMs = 0, MaxFps = 2 };
            using (var output = new LscTuyaOutput(settings, (_, _) => {}))
            {
                output.Start();
                long end = Environment.TickCount64 + 15000;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                {
                    int s = Volatile.Read(ref stage);
                    output.Offer(s == 0 ? SolidEdge(255,0,0) : s == 1 ? SolidEdge(0,255,0) : SolidEdge(0,0,255));
                    Thread.Sleep(25);
                }
                Check(server.Status == TaskStatus.RanToCompletion, "LSC loopback no ACK / rejection / reconnect and current color");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
            LscGroupedRuntimeTest();
            LscResetRecoveryTest(5);
            LscResetRecoveryTest(6);
            LscAuthCooldownTest();
            LscHandoverTest();
            LscLateFinishAckTest();
        }

        private static void LscGroupedRuntimeTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(() =>
            {
                using var client = listener.AcceptTcpClient();
                client.ReceiveTimeout = 5000;
                var stream = client.GetStream();
                var session = LscMockHandshake(stream, key);
                var first = LscMockReadDps(stream, session);
                long firstAt = Environment.TickCount64;
                if (first.bytes.Length <= 13 || first.bytes[11] != 128 + first.bytes.Length - 12)
                    throw new IOException("expected a grouped command");
                // No ACK: another group must arrive at the same bounded cadence.
                var second = LscMockReadDps(stream, session);
                if (second.bytes.Length <= 13 || Environment.TickCount64 - firstAt < 220)
                    throw new IOException("group cadence or format invalid");
                var reject = Tuya35Protocol.EncodeFrameV35(session, second.seq, Tuya35Protocol.CmdControlNew, new byte[]{0,0,0,1});
                stream.Write(reject, 0, reject.Length);
                var fallback = LscMockReadDps(stream, session);
                if (fallback.bytes.Length != 13 || fallback.bytes[11] != 129)
                    throw new IOException("expected immediate fallback to individual zone");
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = 5 };
            using (var output = new LscTuyaOutput(settings, (_, _) => {}))
            {
                output.Start();
                long end = Environment.TickCount64 + 12000;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                { output.Offer(SolidEdge(255,0,0)); Thread.Sleep(25); }
                Check(server.Status == TaskStatus.RanToCompletion, "LSC grouped loopback pacing / no ACK / explicit reject -> singleton");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static JsonDocument LscRuntimeStatus(LscTuyaOutput output)
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms)) output.WriteStatus(writer);
            return JsonDocument.Parse(ms.ToArray());
        }

        // Recreate the 905 ConnectionReset observed on the TV. On both grouped
        // modes, the next successful sessions must use the original singleton format.
        private static void LscResetRecoveryTest(int mode)
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            using var release = new ManualResetEventSlim(false);
            var server = Task.Run(() =>
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    using var client = listener.AcceptTcpClient();
                    client.ReceiveTimeout = 8000;
                    var stream = client.GetStream();
                    var session = LscMockHandshake(stream, key);
                    var p = LscMockReadDps(stream, session);
                    int hue = BinaryPrimitives.ReadUInt16BigEndian(p.bytes.AsSpan(5,2));
                    if (attempt == 0 ? p.bytes.Length <= 13 : p.bytes.Length != 13 || p.bytes[11] != 129)
                        throw new IOException("unexpected group format after TCP reset");
                    if (hue != (attempt == 0 ? 0 : attempt == 1 ? 120 : 240))
                        throw new IOException("old color replayed after reset");
                    Volatile.Write(ref stage, attempt + 1);
                    if (attempt < 3)
                        client.Client.LingerState = new LingerOption(true, 0);
                    else
                        release.Wait(5000);
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = mode };
            using (var output = new LscTuyaOutput(settings, (_,_) => {}))
            {
                output.Start();
                long end = Environment.TickCount64 + 32000;
                while (Volatile.Read(ref stage) < 4 && !server.IsCompleted && Environment.TickCount64 < end)
                {
                    int n = Volatile.Read(ref stage);
                    output.Offer(n == 0 ? SolidEdge(255,0,0) : n == 1 ? SolidEdge(0,255,0) : SolidEdge(0,0,255));
                    Thread.Sleep(25);
                }
                using (var doc = LscRuntimeStatus(output))
                {
                    var r = doc.RootElement;
                    Check(Volatile.Read(ref stage) == 4 && r.GetProperty("sessions").GetInt64() == 4
                        && r.GetProperty("err905").GetInt32() >= 3 && r.GetProperty("preciseFallback").GetBoolean()
                        && r.GetProperty("lastDisconnect").ValueKind == JsonValueKind.String
                        && r.GetProperty("firstFault").GetString().StartsWith("905 ")
                        && r.GetProperty("firstBreak").GetString() == r.GetProperty("firstFault").GetString()
                        && r.GetProperty("connectionAttempts").GetInt64() == 4
                        && r.GetProperty("sessionReady").GetBoolean(),
                        $"LSC mode {mode}: three resets -> precise + latest color + retained diagnostics");
                }
                // Connection test is observational: it cannot tear down the healthy session.
                output.TriggerTestConnection();
                Thread.Sleep(400);
                using (var doc = LscRuntimeStatus(output))
                    Check(doc.RootElement.GetProperty("sessions").GetInt64() == 4 &&
                        doc.RootElement.GetProperty("sessionReady").GetBoolean(), "LSC healthy connection test does not restart TCP");
                release.Set();
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscAuthCooldownTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(() =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    using var client = listener.AcceptTcpClient();
                    client.ReceiveTimeout = 8000;
                    var stream = client.GetStream();
                    var session = LscMockHandshake(stream, key);
                    var p = LscMockReadDps(stream, session);
                    if (attempt == 0 ? p.bytes.Length <= 13 : p.bytes.Length != 13)
                        throw new IOException("expected immediate precise fallback after 914");
                    var invalid = Tuya35Protocol.EncodeFrameV35(session, p.seq, Tuya35Protocol.CmdControlNew, new byte[4]);
                    invalid[invalid.Length - 5] ^= 0x80; // corrupt tag, not the TCP frame boundaries
                    stream.Write(invalid, 0, invalid.Length);
                    // Read until the client closes; it may already have queued a control.
                    while (stream.ReadByte() != -1) { }
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = 5 };
            using (var output = new LscTuyaOutput(settings, (_,_) => {}))
            {
                output.Start();
                long end = Environment.TickCount64 + 24000;
                bool paused = false;
                while (!server.IsFaulted && Environment.TickCount64 < end)
                {
                    output.Offer(SolidEdge(0,255,0));
                    using var doc = LscRuntimeStatus(output);
                    var r = doc.RootElement;
                    paused = r.GetProperty("err914").GetInt32() == 3 && r.GetProperty("retryInSeconds").GetInt64() >= 55
                        && r.GetProperty("preciseFallback").GetBoolean();
                    if (paused) break;
                    Thread.Sleep(25);
                }
                Check(paused, "LSC repeated 914 over three brief negotiated sessions -> auth cooldown");
                output.TriggerTestConnection();
                Thread.Sleep(400);
                using (var doc = LscRuntimeStatus(output))
                    Check(doc.RootElement.GetProperty("retryInSeconds").GetInt64() >= 54, "LSC manual test respects auth cooldown");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            // The original cooldown and diagnostic evidence must survive a mode change.
            using (var replacement = new LscTuyaOutput(settings, (_,_) => {}))
            {
                replacement.Start();
                replacement.TriggerTestConnection();
                Thread.Sleep(1500);
                using var doc = LscRuntimeStatus(replacement);
                var r = doc.RootElement;
                Check(r.GetProperty("retryInSeconds").GetInt64() >= 50 &&
                    r.GetProperty("firstFault").GetString().StartsWith("914 ") &&
                    r.GetProperty("firstBreak").GetString().Contains("DPS"),
                    "LSC existing auth cooldown and first break retained on driver replacement");
                Check(!listener.Pending(), "LSC no duplicate negotiation during inherited cooldown");
            }
            listener.Stop();
        }

        private static void LscHandoverTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            var server = Task.Run(() =>
            {
                using (var first = listener.AcceptTcpClient())
                {
                    first.ReceiveTimeout = 7000;
                    LscMockRead(first.GetStream(), key);
                    Volatile.Write(ref stage, 1);
                    if (first.GetStream().ReadByte() != -1) throw new IOException("old socket still active");
                    long closedAt = Environment.TickCount64;
                    using var next = listener.AcceptTcpClient();
                    next.ReceiveTimeout = 7000;
                    if (Environment.TickCount64 - closedAt < 700) throw new IOException("no handover quiet period");
                    var session = LscMockHandshake(next.GetStream(), key);
                    if (LscMockReadDps(next.GetStream(), session).bytes.Length <= 13)
                        throw new IOException("replacement lost selected mode");
                }
            });
            var oldSettings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, MaxFps = 2 };
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, MaxFps = 5 };
            using (var old = new LscTuyaOutput(oldSettings, (_,_) => {}))
            using (var next = new LscTuyaOutput(settings, (_,_) => {}))
            {
                old.Start();
                bool started = SpinWait.SpinUntil(() => Volatile.Read(ref stage) == 1, 6000);
                Check(started, "LSC old worker reached negotiation");
                old.RequestStop();
                next.Start();
                long end = Environment.TickCount64 + 10000;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                { next.Offer(SolidEdge(0,255,0)); Thread.Sleep(25); }
                Check(server.Status == TaskStatus.RanToCompletion, "LSC mode change closes old transport before replacement");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscLateFinishAckTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var release = new ManualResetEventSlim(false);
            int stage=0;
            var server = Task.Run(() =>
            {
                using var c=listener.AcceptTcpClient(); c.ReceiveTimeout=7000;
                var st=c.GetStream();
                var session=LscMockHandshake(st,key,true);
                var first=LscMockReadDps(st,session);
                if(first.bytes.Length<=13)throw new IOException("unexpected group fallback after valid final ACK");
                Volatile.Write(ref stage,1);
                release.Wait(4000);
            });
            var settings = new LscTuyaSettings { Enabled=true, Host="127.0.0.1", Port=port,
                DeviceId="synthetic", LocalKey="0123456789abcdef", Segments=20, MaxFps=5, SmoothingMs=0 };
            using(var output=new LscTuyaOutput(settings,(_,_)=>{}))
            {
                output.Start();
                long end=Environment.TickCount64+10000;
                while(Volatile.Read(ref stage)==0 && !server.IsCompleted && Environment.TickCount64<end)
                {output.Offer(SolidEdge(255,0,0));Thread.Sleep(25);}
                using var doc=LscRuntimeStatus(output);
                var r=doc.RootElement;
                Check(Volatile.Read(ref stage)==1 && r.GetProperty("lateFinishAcks").GetInt32()==1 &&
                    r.GetProperty("err914").GetInt32()==0 && r.GetProperty("sessions").GetInt64()==1 &&
                    r.GetProperty("firstFault").ValueKind==JsonValueKind.Null &&
                    !r.GetProperty("preciseFallback").GetBoolean(),
                    "LSC authenticated matching delayed 0x05 ACK does not break session or mode");
                release.Set();
                if(server.IsFaulted)Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static byte[] LscMockHandshake(NetworkStream stream, byte[] key, bool lateFinishAck = false)
        {
            var first = LscMockRead(stream, key);
            if (first.Command != Tuya35Protocol.CmdSessKeyNegStart || first.Plaintext.Length != 16)
                throw new IOException("bad session start");
            byte[] nonce = Encoding.ASCII.GetBytes("fedcba9876543210");
            var body = new byte[48];
            Buffer.BlockCopy(nonce, 0, body, 0, 16);
            Buffer.BlockCopy(Tuya35Crypto.HmacSha256(key, first.Plaintext), 0, body, 16, 32);
            var reply = Tuya35Protocol.EncodeFrameV35(key, first.Sequence, Tuya35Protocol.CmdSessKeyNegResp, body);
            stream.Write(reply, 0, reply.Length);
            var finish = LscMockRead(stream, key);
            if (finish.Command != Tuya35Protocol.CmdSessKeyNegFinish ||
                !Tuya35Crypto.FixedTimeEquals(finish.Plaintext, Tuya35Crypto.HmacSha256(key, nonce)))
                throw new IOException("bad session finish");
            if (lateFinishAck)
            {
                var ack=Tuya35Protocol.EncodeFrameV35(key,finish.Sequence,Tuya35Protocol.CmdSessKeyNegFinish,new byte[4]);
                stream.Write(ack,0,ack.Length);
            }
            return Tuya35Crypto.DeriveSessionKeyV35(key, first.Plaintext, nonce);
        }

        private static (int hue, uint seq) LscMockReadZone(NetworkStream stream, byte[] session)
        {
            var p = LscMockReadDps(stream, session);
            var b = p.bytes;
            if (b.Length != 13 || b[11] != 129 || b[12] != 1)
                throw new IOException("not the validated single-zone format");
            return (BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(5,2)), p.seq);
        }

        private static (byte[] bytes, uint seq) LscMockReadDps(NetworkStream stream, byte[] session)
        {
            while (true)
            {
                var p = LscMockRead(stream, session);
                if (p.Command != Tuya35Protocol.CmdControlNew) continue;
                using var doc = JsonDocument.Parse(p.Plaintext.AsMemory(15));
                var dps = doc.RootElement.GetProperty("data").GetProperty("dps");
                if (!dps.TryGetProperty(Tuya35Protocol.DpsSegmented, out var zone)) continue;
                return (Convert.FromBase64String(zone.GetString()), p.Sequence);
            }
        }

        private static Tuya35Protocol.DecodedPacket LscMockRead(NetworkStream stream, byte[] key)
        {
            byte[] buf = new byte[8192];
            int len = Tuya35Protocol.HeaderBytes;
            stream.ReadExactly(buf.AsSpan(0,len));
            int total = len + checked((int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(14,4))) + Tuya35Protocol.FooterBytes;
            stream.ReadExactly(buf.AsSpan(len,total-len));
            if (BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(0,4)) != Tuya35Protocol.PrefixV35 ||
                BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(total-4,4)) != Tuya35Protocol.SuffixV35)
                throw new IOException("bad wire boundaries");
            int cipherLen = total - 50;
            var plain = Tuya35Crypto.DecryptGcm(key, buf.AsSpan(18,12), buf.AsSpan(30,cipherLen),
                buf.AsSpan(30+cipherLen,16), buf.AsSpan(4,14));
            return new Tuya35Protocol.DecodedPacket
            {
                Sequence = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(6,4)),
                Command = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(10,4)),
                Plaintext = plain
            };
        }
    }
}
