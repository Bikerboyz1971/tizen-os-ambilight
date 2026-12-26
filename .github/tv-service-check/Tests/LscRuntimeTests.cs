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
            LscAdaptiveTests();
            LscAuthGuardTests();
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

            // PPI three-side capture must preserve the frame layout and all LSC colors.
            // Synthetic values for each physical position represent native pixel returns.
            foreach (var size in new[] {(h:4, v:3), (h:5, v:2), (h:1, v:1), (h:8, v:5)})
            {
                int h = size.h, v = size.v;
                var all = Capture.MeasurementIndices(h, v, false);
                var three = Capture.MeasurementIndices(h, v, true);
                bool valid = all.Length == 2*(h+v) && three.Length == h+2*v;
                var full = new byte[all.Length*3];
                var partial = new byte[full.Length];
                foreach (int i in all)
                    for (int c = 0; c < 3; c++) full[i*3+c] = (byte)(13+i*5+c);
                foreach (int i in three)
                {
                    valid &= i < h+v || i >= 2*h+v;
                    Array.Copy(full,i*3,partial,i*3,3);
                }
                var fourFrame = new EdgeFrame(h,v,full);
                var threeFrame = new EdgeFrame(h,v,partial,false);
                foreach (bool clockwise in new[] {true,false})
                    foreach (int offset in new[] {0,3,-2})
                    {
                        var a = LscTuyaOutput.MapEdgesToZones(fourFrame,20,clockwise,offset);
                        var b = LscTuyaOutput.MapEdgesToZones(threeFrame,20,clockwise,offset);
                        valid &= a.AsSpan().SequenceEqual(b);
                    }
                Check(valid && fourFrame.HasBottom && !threeFrame.HasBottom, $"LSC three-edge PPI layout and RGB equality H={h} V={v}");
            }
            Check(Capture.MeasurementIndices(4,3,true).Length == 10 &&
                  Capture.MeasurementIndices(4,3,false).Length == 14, "LSC S95C: 5 batches instead of 7 with 2 slots");

            // Run the real measurement loop with a fake 2-slot PPI. Switch from four
            // sides to three and back while it is running; assert exact reads, pixels
            // and flags. No native library or hardware is needed.
            using (var stop = new CancellationTokenSource())
            {
                var coords = new (int x, int y)[14];
                for (int i = 0; i < coords.Length; i++) coords[i] = (i, i+100);
                var programmed = new int[2];
                var reads = new List<int>();
                var snapshots = new List<EdgeFrame>();
                var readCounts = new List<int>();
                bool omit = false;
                int Set(int slot, int x, int y) { programmed[slot] = x; return y == x+100 ? 0 : -1; }
                int Get(int slot, out Capture.VEPPIRgbMeasure m)
                {
                    int i = programmed[slot]; reads.Add(i);
                    m = new Capture.VEPPIRgbMeasure { mean_R=(i+1)*4, mean_G=(i+2)*4, mean_B=(i+3)*4 };
                    return 0;
                }
                Capture.RunMeasurementLoop(4,3,coords,2,Set,Get,frame =>
                {
                    snapshots.Add(frame);
                    readCounts.Add(reads.Count);
                    var plan = Capture.MeasurementIndices(4,3,omit);
                    Check(reads.ToArray().AsSpan().SequenceEqual(plan), "PPI native read order equals active plan");
                    reads.Clear();
                    omit = !omit;
                    if (snapshots.Count == 3) stop.Cancel();
                }, (_,_) => {}, new CaptureStatus(), () => 0, 0, stop.Token, () => omit);
                Check(readCounts.Count == 3 && readCounts[0] == 14 && readCounts[1] == 10 && readCounts[2] == 14,
                    "PPI live output change measures 14 -> 10 -> 14 points");
                Check(snapshots[0].HasBottom && !snapshots[1].HasBottom && snapshots[2].HasBottom &&
                    snapshots[0].Rgb.AsSpan().SequenceEqual(snapshots[2].Rgb), "PPI full frame restored without stale bottom");
                Check(LscTuyaOutput.MapEdgesToZones(snapshots[0],20,false,0).AsSpan().SequenceEqual(
                    LscTuyaOutput.MapEdgesToZones(snapshots[1],20,false,0)), "PPI actual three-side loop preserves LSC RGB");
            }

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
            LscReconnectPreservesModeTest();
            LscHandoverTest();
            LscHeartbeatRecoveryTest();
            LscStaleMailboxTest();
            LscIsolatedAuthFailureTest();
            LscAuthProbeTimeoutTest();
            LscRepeatedAuthFailureFallbackTest();
        }

        private static void LscAdaptiveTests()
        {
            var p = new LscTuyaOutput.AdaptivePacing(250);
            p.SessionStarted(0);
            p.ControlWritten(500, 101);
            Check(p.IntervalMs == 250, "LSC adaptive tolerates one moderate slow socket write");
            p.ControlWritten(1000, 101);
            Check(p.IntervalMs == 500, "LSC adaptive slows after two slow local writes");
            p.Pressure(1200);
            p.Pressure(1300);
            p.Pressure(1400);
            Check(p.IntervalMs == 2000, "LSC adaptive pressure bounded at 2000ms");
            p.SessionStarted(2000);
            Check(p.IntervalMs == 2000, "LSC adaptive preserves cooldown after reconnect");
            for (int i = 0; i < 16; i++) p.ControlWritten(2100 + i * 100, 1);
            Check(p.IntervalMs == 2000, "LSC adaptive cannot recover before stable-time window");
            p.ControlWritten(12000, 1);
            Check(p.IntervalMs == 1900, "LSC adaptive additive recovery after time and writes");
            p.Pressure(12001);
            for (int i = 0; i < 15; i++) p.ControlWritten(22000 + i * 100, 0);
            Check(p.IntervalMs == 2000, "LSC adaptive requires sixteen writes, not just idle time");
            p.ControlWritten(24000, 0);
            Check(p.IntervalMs == 1900, "LSC adaptive resumes after sufficient write samples");
            var floor = new LscTuyaOutput.AdaptivePacing(500);
            floor.SessionStarted(0);
            for (int i = 1; i < 100; i++) floor.ControlWritten(i * 1000, 0);
            Check(floor.IntervalMs == 500, "LSC adaptive preserves selected cadence floor");
            var fast = new LscTuyaOutput.AdaptivePacing(250);
            fast.SessionStarted(0);
            fast.ControlWritten(100, 250);
            Check(fast.IntervalMs == 500, "LSC adaptive immediate response to severe slow write");
            Check(LscTuyaOutput.IsFresh(1000, 3000) && !LscTuyaOutput.IsFresh(1000, 3001)
                && !LscTuyaOutput.IsFresh(1000, 999), "LSC stale mailbox boundary and monotonic clock");
            var previous = new byte[] {255,0,0, 255,0,0, 255,0,0};
            var next = new byte[] {0,0,255, 0,0,255, 0,0,255};
            Check(LscTuyaOutput.IsChromaticCut(previous,next), "LSC chromatic cut with small luma shift");
            next = new byte[] {0,0,255, 255,0,0, 255,0,0};
            Check(!LscTuyaOutput.IsChromaticCut(previous,next) && !LscTuyaOutput.IsChromaticCut(null,next),
                "LSC chromatic detector ignores local changes and first image");
            using var output = new LscTuyaOutput(new LscTuyaSettings(), (_,_) => {});
            using var before = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
            Check(!before.RootElement.TryGetProperty("captureAgeMs", out _) &&
                before.RootElement.GetProperty("sessions").GetInt64() == 0,
                "LSC adaptive status distinguishes no capture and no session");
            output.Offer(SolidEdge(255,0,0));
            using var after = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
            Check(after.RootElement.TryGetProperty("captureAgeMs", out _) &&
                after.RootElement.GetProperty("controlIntervalMs").GetInt32() >= 250,
                "LSC adaptive status reports capture separate from session");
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

        // A dropped TCP session and a failed negotiation must not permanently
        // downgrade the previously working three-group render mode.
        private static void LscReconnectPreservesModeTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            var server = Task.Run(() =>
            {
                using (var c = listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout = 7000;
                    var session = LscMockHandshake(c.GetStream(), key);
                    if (LscMockReadDps(c.GetStream(), session).bytes.Length <= 13)
                        throw new IOException("expected group before outage");
                }
                using (var c = listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout = 7000;
                    // Accept TCP, consume start, never answer. Verify client closes
                    // bounded handshake before it opens another connection.
                    var start = LscMockRead(c.GetStream(), key);
                    if (start.Command != Tuya35Protocol.CmdSessKeyNegStart)
                        throw new IOException("expected negotiation");
                    if (c.GetStream().ReadByte() != -1) throw new IOException("expected closure");
                }
                Volatile.Write(ref stage, 1);
                using (var c = listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout = 7000;
                    var session = LscMockHandshake(c.GetStream(), key);
                    var p = LscMockReadDps(c.GetStream(), session);
                    if (p.bytes.Length <= 13 || BinaryPrimitives.ReadUInt16BigEndian(p.bytes.AsSpan(5,2)) != 240)
                        throw new IOException("expected grouped latest blue after outage");
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = 5 };
            using (var output = new LscTuyaOutput(settings, (_,_) => {}))
            {
                output.Start();
                long end = Environment.TickCount64 + 18000;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                {
                    output.Offer(Volatile.Read(ref stage) == 0 ? SolidEdge(255,0,0) : SolidEdge(0,0,255));
                    Thread.Sleep(25);
                }
                Check(server.Status == TaskStatus.RanToCompletion, "LSC timeout reconnect keeps grouped mode and latest frame");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        // Emulates Service_App changing mode during negotiation. The second worker
        // must never start while the first still owns its connecting socket.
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

        private static void LscHeartbeatRecoveryTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            var server = Task.Run(() =>
            {
                using (var c = listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout = 10000;
                    var stream = c.GetStream();
                    var session = LscMockHandshake(stream, key);
                    LscMockReadDps(stream, session);
                    Volatile.Write(ref stage, 1);
                    Tuya35Protocol.DecodedPacket hb;
                    do { hb = LscMockRead(stream, session); } while (hb.Command != Tuya35Protocol.CmdHeartbeat);
                    var reply = Tuya35Protocol.EncodeFrameV35(session, hb.Sequence, hb.Command, new byte[]{0,0,0,0});
                    stream.Write(reply, 0, reply.Length);
                    Volatile.Write(ref stage, 2);
                    do { hb = LscMockRead(stream, session); } while (hb.Command != Tuya35Protocol.CmdHeartbeat);
                    Volatile.Write(ref stage, 3);
                    // No response now; keep TCP open and wait for the watchdog.
                    while (stream.ReadByte() != -1) { }
                    Volatile.Write(ref stage, 4);
                }
                using (var c = listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout = 7000;
                    var session = LscMockHandshake(c.GetStream(), key);
                    if (LscMockReadDps(c.GetStream(), session).bytes.Length <= 13)
                        throw new IOException("heartbeat recovery downgraded mode");
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = 5 };
            using (var output = new LscTuyaOutput(settings, (_,_) => {}))
            {
                output.Start();
                long end = Environment.TickCount64 + 22000;
                int requested = 0;
                long retryAt = 0;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                {
                    int current = Volatile.Read(ref stage);
                    if (current == 0 || current >= 4)
                        output.Offer(SolidEdge(255,0,0));
                    if ((current == 1 || current == 2) && current != requested && Environment.TickCount64 >= retryAt)
                    { output.TriggerTestConnection(); requested = current; retryAt = Environment.TickCount64 + 500; }
                    Thread.Sleep(25);
                }
                Check(server.Status == TaskStatus.RanToCompletion, "LSC known heartbeat silence recovers without competing session");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        // A handshake lasting longer than the frame validity window must not
        // replay red or power the strip. A subsequent fresh blue frame resumes.
        private static void LscStaleMailboxTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            var server = Task.Run(() =>
            {
                using var c = listener.AcceptTcpClient();
                c.ReceiveTimeout = 5000;
                var stream = c.GetStream();
                var session = LscMockHandshake(stream, key, 2200);
                Thread.Sleep(500);
                if (stream.DataAvailable) throw new IOException("stale frame caused a control command");
                Volatile.Write(ref stage, 1);
                if (LscMockReadZone(stream, session).hue != 240)
                    throw new IOException("expected fresh blue after expired red");
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 1, SmoothingMs = 0, MaxFps = 2 };
            using (var output = new LscTuyaOutput(settings, (_,_) => {}))
            {
                output.Offer(SolidEdge(255,0,0));
                output.Start();
                long end = Environment.TickCount64 + 11000;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                {
                    if (Volatile.Read(ref stage) == 1) output.Offer(SolidEdge(0,0,255));
                    Thread.Sleep(25);
                }
                using var status = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                Check(server.Status == TaskStatus.RanToCompletion &&
                    status.RootElement.GetProperty("staleFrames").GetInt64() >= 1,
                    "LSC loopback expires stale mailbox during negotiation; resumes with fresh blue");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscAuthGuardTests()
        {
            var guard = new LscTuyaOutput.SessionAuthGuard();
            Check(!guard.Reject(100) && guard.Pending && !guard.Expired(4099),
                "LSC 914 one invalid packet opens a bounded verification window");
            guard.MarkProbed();
            Check(guard.Probed && guard.Expired(4100), "LSC 914 verification cannot wait forever");
            guard.Reset();
            Check(!guard.Pending && !guard.Probed && !guard.Expired(100000), "LSC 914 authenticated RX resets suspect");
            Check(!guard.Reject(0) && !guard.Reject(10) && guard.Reject(20),
                "LSC 914 three consecutive rejects require recovery");
            var group = new LscTuyaOutput.GroupAuthGuard();
            Check(!group.SessionFailed(0,true) && !group.SessionFailed(1200,false)
                && group.SessionFailed(3000,true), "LSC 914 repeated grouped session failures select precise fallback");
            group = new LscTuyaOutput.GroupAuthGuard();
            Check(!group.SessionFailed(1,true) && !group.SessionFailed(600002,true),
                "LSC 914 isolated grouped faults more than ten minutes apart do not downgrade");
            Check(!LscTuyaOutput.HeartbeatDue(9000, 0, 8999) &&
                LscTuyaOutput.HeartbeatDue(15000,0,14999) &&
                LscTuyaOutput.HeartbeatDue(10000,0,100), "LSC active vs idle heartbeat cadence");
            guard.Reset();
            bool stable = true;
            // Fifteen simulated minutes of intermittent invalid packets, each
            // followed by a valid current-key packet. No accumulating failure.
            for (long now = 0; now < 900000; now += 9000)
            {
                stable &= !guard.Reject(now) && !guard.Expired(now + 100);
                guard.Reset();
            }
            Check(stable && !guard.Pending, "LSC simulated 15 min isolated 914 events do not accumulate");
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var session = Encoding.ASCII.GetBytes("fedcba9876543210");
            var local = Tuya35Protocol.EncodeFrameV35(key, 1, Tuya35Protocol.CmdSessKeyNegFinish, new byte[4]);
            var buf = new byte[8192];
            Buffer.BlockCopy(local,0,buf,0,local.Length); int len=local.Length;
            Check(Tuya35Protocol.TryDecodeFrameV35(buf, ref len, session, out var pkt, out int err, out _,
                out var rejected, key) && pkt == null && err == 914 && rejected.LocalFinishAck &&
                rejected.LocalKeyAuthenticated && len == 0, "LSC late locally authenticated ACK never becomes a session packet");
            local[local.Length-5] ^= 1;
            Buffer.BlockCopy(local,0,buf,0,local.Length); len=local.Length;
            Check(Tuya35Protocol.TryDecodeFrameV35(buf, ref len, session, out pkt, out err, out _,
                out rejected, key) && pkt == null && err == 914 && !rejected.LocalKeyAuthenticated &&
                !rejected.LocalFinishAck, "LSC tampered negotiation ACK cannot be treated as authenticated");
        }

        private static LscTuyaSettings AuthSettings(int port) =>
            new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = 5 };

        private static void LscBadTag(NetworkStream stream, byte[] session, uint seq)
        {
            var bad = Tuya35Protocol.EncodeFrameV35(session, seq, Tuya35Protocol.CmdControlNew, new byte[4]);
            bad[bad.Length-5] ^= 1;
            stream.Write(bad,0,bad.Length);
        }

        private static void LscOkStatus(NetworkStream stream, byte[] session, uint seq, uint cmd)
        {
            var ok = Tuya35Protocol.EncodeFrameV35(session, seq, cmd, new byte[4]);
            stream.Write(ok,0,ok.Length);
        }

        private static void LscIsolatedAuthFailureTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage=0;
            using var release = new ManualResetEventSlim(false);
            var server = Task.Run(() =>
            {
                using var c=listener.AcceptTcpClient(); c.ReceiveTimeout=6000;
                var stream=c.GetStream();
                var session=LscMockHandshake(stream,key,0,true,true);
                var first=LscMockReadDps(stream,session);
                if(first.bytes.Length <= 13) throw new IOException("expected grouped render");
                LscBadTag(stream,session,first.seq);
                // No valid response yet: the client must issue a read-only query.
                Tuya35Protocol.DecodedPacket probe;
                do { probe=LscMockRead(stream,session); } while(probe.Command!=Tuya35Protocol.CmdDpQueryNew);
                LscOkStatus(stream,session,probe.Sequence,probe.Command);
                Volatile.Write(ref stage,1);
                var next=LscMockReadDps(stream,session);
                if(next.bytes.Length<=13) throw new IOException("isolated 914 downgraded the mode");
                Volatile.Write(ref stage,2);
                release.Wait(4000);
            });
            using (var output=new LscTuyaOutput(AuthSettings(port),(_,_)=>{}))
            {
                output.Start();
                long end=Environment.TickCount64+10000;
                while(Volatile.Read(ref stage)<2 && !server.IsCompleted && Environment.TickCount64<end)
                {
                    output.Offer(Volatile.Read(ref stage)==0?SolidEdge(255,0,0):SolidEdge(0,0,255));
                    Thread.Sleep(25);
                }
                bool received=SpinWait.SpinUntil(() => {
                    using var st=JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                    return st.RootElement.GetProperty("sessionVerified").GetBoolean();
                },1000);
                using var status=JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                var j=status.RootElement;
                Check(Volatile.Read(ref stage)==2 && received && j.GetProperty("sessions").GetInt64()==1 &&
                    j.GetProperty("sessionAuthErrors").GetInt32()==1 &&
                    j.GetProperty("lateFinishAcks").GetInt32()==1 &&
                    j.GetProperty("authRecoveries").GetInt32()==0 && !j.GetProperty("authSuspect").GetBoolean() &&
                    !j.GetProperty("preciseFallback").GetBoolean(),
                    "LSC loopback late ACK + isolated invalid tag + authenticated probe preserve one session and mode");
                release.Set();
                if(server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscAuthProbeTimeoutTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage=0;
            using var release=new ManualResetEventSlim(false);
            var server=Task.Run(() =>
            {
                using(var c=listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout=8000;
                    var stream=c.GetStream(); var session=LscMockHandshake(stream,key);
                    var first=LscMockReadDps(stream,session);
                    LscBadTag(stream,session,first.seq);
                    Tuya35Protocol.DecodedPacket probe;
                    do { probe=LscMockRead(stream,session); } while(probe.Command!=Tuya35Protocol.CmdDpQueryNew);
                    // Never validate the session. TCP stays open until recovery.
                    while(stream.ReadByte()!=-1) {}
                    Volatile.Write(ref stage,1);
                }
                using(var c=listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout=7000;
                    var session=LscMockHandshake(c.GetStream(),key);
                    var fresh=LscMockReadDps(c.GetStream(),session);
                    if(fresh.bytes.Length<=13) throw new IOException("single 914 timeout downgraded the mode");
                    Volatile.Write(ref stage,2); release.Wait(4000);
                }
            });
            using(var output=new LscTuyaOutput(AuthSettings(port),(_,_)=>{}))
            {
                output.Start();
                long end=Environment.TickCount64+14000;
                while(Volatile.Read(ref stage)<2 && !server.IsCompleted && Environment.TickCount64<end)
                {
                    output.Offer(Volatile.Read(ref stage)==0?SolidEdge(255,0,0):SolidEdge(0,0,255));
                    Thread.Sleep(25);
                }
                using var status=JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                var j=status.RootElement;
                Check(Volatile.Read(ref stage)==2 && j.GetProperty("sessions").GetInt64()==2 &&
                    j.GetProperty("authRecoveries").GetInt32()==1 && !j.GetProperty("preciseFallback").GetBoolean() &&
                    j.GetProperty("controlIntervalMs").GetInt32()==250,
                    "LSC loopback single corrupt frame plus silent probe reconnects boundedly without pacing penalty");
                release.Set();
                if(server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscRepeatedAuthFailureFallbackTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage=0;
            using var release=new ManualResetEventSlim(false);
            var server=Task.Run(() =>
            {
                for(int i=0;i<2;i++)
                    using(var c=listener.AcceptTcpClient())
                    {
                        c.ReceiveTimeout=7000;
                        var stream=c.GetStream();
                        var session=LscMockHandshake(stream,key);
                        var first=LscMockReadDps(stream,session);
                        if(first.bytes.Length<=13) throw new IOException("premature fallback");
                        for(int k=0;k<3;k++) LscBadTag(stream,session,first.seq+(uint)k);
                        while(stream.ReadByte()!=-1) {}
                    }
                using(var c=listener.AcceptTcpClient())
                {
                    c.ReceiveTimeout=7000;
                    var session=LscMockHandshake(c.GetStream(),key);
                    var first=LscMockReadDps(c.GetStream(),session);
                    if(first.bytes.Length!=13 || first.bytes[11]!=129)
                        throw new IOException("expected individual proven command format");
                    Volatile.Write(ref stage,1); release.Wait(4000);
                }
            });
            using(var output=new LscTuyaOutput(AuthSettings(port),(_,_)=>{}))
            {
                output.Start();
                long end=Environment.TickCount64+14000;
                while(Volatile.Read(ref stage)==0 && !server.IsCompleted && Environment.TickCount64<end)
                { output.Offer(SolidEdge(255,0,0)); Thread.Sleep(25); }
                using var status=JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                var j=status.RootElement;
                Check(Volatile.Read(ref stage)==1 && j.GetProperty("authRecoveries").GetInt32()==2 &&
                    j.GetProperty("sessions").GetInt64()==3 && j.GetProperty("preciseFallback").GetBoolean() &&
                    j.GetProperty("sessionAuthErrors").GetInt32()==6 && j.GetProperty("controlIntervalMs").GetInt32()==250,
                    "LSC loopback two repeated grouped 914 outages -> precise fallback without slowing");
                release.Set();
                if(server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static byte[] LscMockHandshake(NetworkStream stream, byte[] key, int delayMs = 0, bool lateFinish = false, bool extraNotification = false)
        {
            var first = LscMockRead(stream, key);
            if (first.Command != Tuya35Protocol.CmdSessKeyNegStart || first.Plaintext.Length != 16)
                throw new IOException("bad session start");
            byte[] nonce = Encoding.ASCII.GetBytes("fedcba9876543210");
            var body = new byte[48];
            Buffer.BlockCopy(nonce, 0, body, 0, 16);
            Buffer.BlockCopy(Tuya35Crypto.HmacSha256(key, first.Plaintext), 0, body, 16, 32);
            var reply = Tuya35Protocol.EncodeFrameV35(key, first.Sequence, Tuya35Protocol.CmdSessKeyNegResp, body);
            if (delayMs > 0) Thread.Sleep(delayMs);
            if (extraNotification) LscOkStatus(stream,key,first.Sequence,Tuya35Protocol.CmdStatus);
            stream.Write(reply, 0, reply.Length);
            var finish = LscMockRead(stream, key);
            if (finish.Command != Tuya35Protocol.CmdSessKeyNegFinish ||
                !Tuya35Crypto.FixedTimeEquals(finish.Plaintext, Tuya35Crypto.HmacSha256(key, nonce)))
                throw new IOException("bad session finish");
            if (lateFinish) LscOkStatus(stream,key,finish.Sequence,Tuya35Protocol.CmdSessKeyNegFinish);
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
