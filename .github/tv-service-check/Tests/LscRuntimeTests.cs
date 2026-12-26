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
            var striped = (byte[])rgb.Clone();
            for (int j = 0; j < 5; j++) { striped[j*3] = (byte)(j%2 == 0 ? 255 : 0); striped[j*3+1] = (byte)(j%2 == 0 ? 0 : 255); }
            var nearest = LscTuyaOutput.MapEdgesToZones(new EdgeFrame(5,2,striped),20,false,0,true);
            bool originalColors = true;
            for (int j = 0; j < 20; j++) originalColors &= nearest[j*3] + nearest[j*3+1] + nearest[j*3+2] == 255 &&
                (nearest[j*3] == 255 || nearest[j*3+1] == 255 || nearest[j*3+2] == 255);
            Check(originalColors, "LSC anti-clockwise nearest samples never invent an interpolated hue");
            var candidates = new List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> { (0, 200, 0,0,0,1), (1, 100,0,0,0,8) };
            Check(LscTuyaOutput.SelectZone(candidates).zoneIndex == 1, "LSC older change cannot starve");

            var groupedCandidates = new List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> { (0, 255, 0,0,0,1), (5, 11,0,0,0,2) };
            Check(LscTuyaOutput.SelectZone(groupedCandidates, true).zoneIndex == 0, "LSC grouped scheduler prioritises visible change");
            groupedCandidates[1] = (5,11,0,0,0,3);
            Check(LscTuyaOutput.SelectZone(groupedCandidates, true).zoneIndex == 5, "LSC group fairness after 3 cycles");
            Check(LscTuyaOutput.RecoveredInterval(2000,250,3,2000) == 2000, "LSC recovery requires four stable writes");
            Check(LscTuyaOutput.RecoveredInterval(2000,250,4,1999) == 2000, "LSC recovery requires quiet period");
            Check(LscTuyaOutput.RecoveredInterval(2000,250,4,2000) == 1000 &&
                LscTuyaOutput.RecoveredInterval(1000,250,4,2000) == 500 &&
                LscTuyaOutput.RecoveredInterval(500,250,4,2000) == 250 &&
                LscTuyaOutput.RecoveredInterval(250,250,4,2000) == 250, "LSC bounded recovery 2000 to 250 ms");
            Check(LscTuyaOutput.TransportCooldownMs(1) == 8000 &&
                LscTuyaOutput.TransportCooldownMs(2) == 16000 &&
                LscTuyaOutput.TransportCooldownMs(3) == 30000 &&
                LscTuyaOutput.TransportCooldownMs(100) == 30000, "LSC bounded cooldown after repeated TCP loss");
            Check(LscTuyaOutput.TransportRecoveryInterval(1) == 500 &&
                LscTuyaOutput.TransportRecoveryInterval(3) == 750, "LSC adaptive recovery interval");
            Check(LscTuyaOutput.TurboInterval(0) == 250 && LscTuyaOutput.TurboInterval(1) == 200 &&
                LscTuyaOutput.TurboInterval(2) == 167 && LscTuyaOutput.TurboInterval(99) == 167, "LSC Turbo bounded pacing");
            Check(LscTuyaOutput.AdvanceTurbo(0,true,11,10000,0,long.MaxValue) == 0 &&
                LscTuyaOutput.AdvanceTurbo(0,true,12,9999,0,long.MaxValue) == 0 &&
                LscTuyaOutput.AdvanceTurbo(0,false,16,60000,12,0) == 0, "LSC Turbo requires time, writes and no error");
            Check(LscTuyaOutput.AdvanceTurbo(0,true,12,10000,0,long.MaxValue) == 1 &&
                LscTuyaOutput.AdvanceTurbo(1,true,12,10000,0,long.MaxValue) == 1 &&
                LscTuyaOutput.AdvanceTurbo(1,true,12,10000,4,2001) == 1 &&
                LscTuyaOutput.AdvanceTurbo(1,true,12,10000,4,100) == 2 &&
                LscTuyaOutput.AdvanceTurbo(2,true,16,60000,12,0) == 2, "LSC Turbo 5/s without ACK, 6/s only with recent correlated replies");
            Check(LscTuyaOutput.TurboInterval(2,true) == 182 && LscTuyaOutput.TurboInterval(3,true) == 167 &&
                LscTuyaOutput.TurboInterval(4,true) == 143 && LscTuyaOutput.TurboInterval(99,true) == 143,
                "LSC Turbo Plus bounded 5.5, 6, 7 cadence");
            Check(LscTuyaOutput.AdvanceTurboPlus(1,true,16,19999,0,long.MaxValue) == 1 &&
                LscTuyaOutput.AdvanceTurboPlus(1,true,16,20000,0,long.MaxValue) == 1 &&
                LscTuyaOutput.AdvanceTurboPlus(2,true,16,20000,0,long.MaxValue) == 2 &&
                LscTuyaOutput.AdvanceTurboPlus(2,true,16,20000,4,50) == 3 &&
                LscTuyaOutput.AdvanceTurboPlus(3,true,16,20000,7,50) == 3 &&
                LscTuyaOutput.AdvanceTurboPlus(3,true,16,20000,8,50) == 4 &&
                LscTuyaOutput.AdvanceTurboPlus(4,true,16,20000,16,50) == 4 &&
                LscTuyaOutput.AdvanceTurboPlus(1,false,16,20000,16,50) == 1,
                "LSC Turbo Plus requires sustained traffic then confirmed feedback");
            Check(LscTuyaOutput.RequiresFeedback(2,true) && LscTuyaOutput.RequiresFeedback(3,true) &&
                LscTuyaOutput.RequiresFeedback(4,true) && LscTuyaOutput.RequiresFeedback(2,false),
                "LSC acceleration above 5/s requires correlated feedback");
            Check(LscTuyaOutput.CalibrationEnd(6000,700,true) == 2700 &&
                LscTuyaOutput.CalibrationEnd(6000,5000,true) == 6000 &&
                LscTuyaOutput.CalibrationEnd(6000,700,false) == 6000, "LSC short calibration hold is bounded");
            Check(LscTuyaOutput.NeedsRefresh(true,0,15,4000,true) &&
                !LscTuyaOutput.NeedsRefresh(true,0,15,3999,true) &&
                !LscTuyaOutput.NeedsRefresh(true,0,15,4000,false) &&
                LscTuyaOutput.NeedsRefresh(false,0,15,0,false), "LSC refresh only stale Turbo groups or actual changes");
            var weighted = new byte[] {0,255,0, 100,100,100};
            LscTuyaOutput.DominantGroupColors(weighted, new[] {new[] {0,1}, null});
            Check(weighted[1] == 255 && weighted[0] == 0 && weighted[1] == weighted[4], "LSC actual dominant green is not diluted");
            byte[] mixed = {0,255,0, 0,255,0, 0,0,255};
            LscTuyaOutput.DominantGroupColors(mixed, new[] {new[] {0,1,2}, null, null});
            Check(mixed[7] == 255 && mixed[8] == 0, "LSC Green/blue never blends into artificial cyan");
            byte[] neutral = {200,200,200, 200,200,200, 200,200,200, 0,0,255};
            LscTuyaOutput.DominantGroupColors(neutral, new[] {new[] {0,1,2,3}, null, null, null});
            Check(neutral[9] == 200 && neutral[10] == 200 && neutral[11] == 200, "LSC white majority not tinted by a lone blue sample");
            Check(LscTuyaOutput.SlowerTransportFloor(200)==250 && LscTuyaOutput.SlowerTransportFloor(250)==333 &&
                LscTuyaOutput.SlowerTransportFloor(333)==400 && LscTuyaOutput.SlowerTransportFloor(400)==500 &&
                LscTuyaOutput.FasterTransportFloor(500)==400 && LscTuyaOutput.FasterTransportFloor(250)==0,
                "LSC live transport loss lowers durable ceiling step by step");
            Check(!LscTuyaOutput.TransportAccelerationAllowed(0,599999,long.MaxValue) &&
                LscTuyaOutput.TransportAccelerationAllowed(0,600000,long.MaxValue) &&
                LscTuyaOutput.TransportAccelerationAllowed(0,10000,100) &&
                !LscTuyaOutput.TransportAccelerationAllowed(250,600000,100),
                "LSC no-feedback acceleration waits ten minutes; protective floor takes precedence");
            Check(LscTuyaOutput.ScaleBrightness(500, .8, 150) == 600 && LscTuyaOutput.ScaleBrightness(1000, 1, 200) == 1000 && LscTuyaOutput.ScaleBrightness(500, 1, 0) == 0, "LSC side gain clamps LED brightness");
            Check(LscTuyaOutput.BalancedBlue(255,255,255,90) == 230 && LscTuyaOutput.BalancedBlue(0,0,255,80) == 255 &&
                LscTuyaOutput.BalancedBlue(255,255,255,100) == 255 && LscTuyaOutput.BalancedBlue(0,0,0,70) == 0, "White balance neutral, warm and saturated colors");
            Check(LscTuyaOutput.AdvanceTurboPlus(0,true,12,6000,8,50) == 1 &&
                LscTuyaOutput.AdvanceTurboPlus(1,true,16,10000,8,50) == 2 &&
                LscTuyaOutput.AdvanceTurboPlus(1,true,16,10000,0,long.MaxValue) == 1, "Turbo Plus ramps faster only with feedback");
            Check(LscTuyaOutput.FeedbackLost(1,true,4,1000,4001) && !LscTuyaOutput.FeedbackLost(1,true,4,0,5000) && LscTuyaOutput.FeedbackLost(2,true,4,1000,4001), "Feedback watchdog distinguishes silent firmware from lost replies");
            LscGainsConfigTest();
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
                LscTuyaOutput.DominantGroupColors(grouped, groups);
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
            LscGroupedReconnectTest(5);
            LscGroupedReconnectTest(7);
            LscGroupedReconnectTest(8);
            LscStartupRetryTest();
            LscColorTransitionTest();
            LscCalibrationResumeTest(7);
            LscCalibrationResumeTest(8);
            LscCalibrationResumeTest(8, 2);
            LscTurboPlusFeedbackTest();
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
                using var diagnostic = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                var d = diagnostic.RootElement;
                Check(d.GetProperty("effectiveGroups").GetInt32() == 20 && d.GetProperty("intervalMs").GetInt32() >= 250 &&
                    d.GetProperty("actualIntervalMs").GetInt64() >= 220 && d.GetProperty("writeMs").GetInt64() >= 0 &&
                    d.GetProperty("frameAgeMs").GetInt64() >= 0, "LSC status exposes actual fallback and measured timing");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscGainsConfigTest()
        {
            var dir = TempDir();
            string saved = Path.Combine(dir, "outputs.json");
            string packagePath = RepoPath("tv/service/res/ambilight.json");
            const string input = "{\"esp32\":{\"enabled\":false},\"hyperhdr\":{\"enabled\":false,\"host\":\"\",\"port\":19400},\"lscTuya\":{\"enabled\":true,\"host\":\"192.0.2.1\",\"deviceId\":\"synthetic\",\"localKey\":\"0123456789abcdef\",\"gainLeft\":135,\"gainTop\":80,\"gainRight\":160}}";
            var err = OutputConfig.ParseCommand(input, null, out var cfg);
            Check(err == null && cfg.LscTuya.GainForSide(2) == 160, "LSC gains command parses");
            cfg.Save(saved);
            using var oldShape = JsonDocument.Parse(File.ReadAllText(saved));
            Check(!oldShape.RootElement.GetProperty("lscTuya").TryGetProperty("gainLeft", out _) && oldShape.RootElement.GetProperty("lscTuya").GetProperty("localKey").GetString() == "0123456789abcdef", "LSC saved credentials remain 1.6.4 compatible");
            var loaded = OutputConfig.LoadEffective(packagePath, saved);
            Check(loaded.LscTuya.GainLeft == 135 && loaded.LscTuya.GainTop == 80 && loaded.LscTuya.GainRight == 160 && loaded.LscTuya.Enabled, "LSC sidecar persistence");
            cfg.LscTuya.BlueLeft = 90; cfg.LscTuya.BlueTop = 85; cfg.LscTuya.BlueRight = 105; cfg.Save(saved);
            loaded = OutputConfig.LoadEffective(packagePath, saved);
            Check(loaded.LscTuya.BlueLeft == 90 && loaded.LscTuya.BlueTop == 85 && loaded.LscTuya.BlueRight == 105 && loaded.LscTuya.GainLeft == 135, "White balance independent sidecar roundtrip");
            Check(OutputConfig.ParseCommand(input.Replace("\"gainLeft\":135", "\"blueLeft\":69,\"gainLeft\":135"), null, out _) != null, "White balance rejects out of range values");
            cfg.LscTuya.MaxFps = 7;
            cfg.Save(saved);
            using var turboSaved = JsonDocument.Parse(File.ReadAllText(saved));
            Check(turboSaved.RootElement.GetProperty("lscTuya").GetProperty("maxFps").GetInt32() == 5,
                "LSC Turbo rollback sees normal Rapide mode");
            loaded = OutputConfig.LoadEffective(packagePath, saved);
            Check(loaded.LscTuya.MaxFps == 7 && loaded.LscTuya.LocalKey == "0123456789abcdef",
                "LSC Turbo opt-in survives reload with key");
            cfg.LscTuya.MaxFps = 8; cfg.Save(saved);
            using var plusSaved = JsonDocument.Parse(File.ReadAllText(saved));
            using var plusSidecar = JsonDocument.Parse(File.ReadAllText(saved + ".lsc-gains.json"));
            Check(plusSaved.RootElement.GetProperty("lscTuya").GetProperty("maxFps").GetInt32() == 5 &&
                plusSidecar.RootElement.GetProperty("turbo").GetBoolean() &&
                plusSidecar.RootElement.GetProperty("turboPlus").GetBoolean(), "LSC Plus rollback retains normal Turbo in 1.6.8");
            loaded = OutputConfig.LoadEffective(packagePath, saved);
            Check(loaded.LscTuya.MaxFps == 8 && loaded.LscTuya.LocalKey == "0123456789abcdef", "LSC Plus persists key and mode");
            cfg.LscTuya.MaxFps = 5; cfg.Save(saved);
            Check(OutputConfig.LoadEffective(packagePath, saved).LscTuya.MaxFps == 5, "LSC Turbo opt-out persists");
            File.WriteAllText(saved + ".lsc-gains.json", "{\"gainLeft\":999}");
            loaded = OutputConfig.LoadEffective(packagePath, saved);
            Check(loaded.LscTuya.GainLeft == 100 && loaded.LscTuya.LocalKey == "0123456789abcdef" && loaded.LscTuya.Enabled, "LSC corrupt sidecar leaves key and connection intact");
            Check(OutputConfig.ParseCommand(input.Replace("135", "201"), null, out _) != null, "LSC rejects out-of-range gain");
        }

        private static void LscGroupedReconnectTest(int mode)
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(() => {
                using (var first = listener.AcceptTcpClient())
                {
                    first.ReceiveTimeout = 5000;
                    var stream = first.GetStream(); var session = LscMockHandshake(stream, key);
                    if (LscMockReadDps(stream, session).bytes.Length <= 13) throw new IOException("expected group before TCP loss");
                }
                using (var second = listener.AcceptTcpClient())
                {
                    second.ReceiveTimeout = 5000;
                    var stream = second.GetStream(); var session = LscMockHandshake(stream, key);
                    var a = LscMockReadDps(stream, session); long at = Environment.TickCount64;
                    var b = LscMockReadDps(stream, session);
                    if (a.bytes.Length <= 13 || b.bytes.Length <= 13 || Environment.TickCount64 - at < 480)
                        throw new IOException("grouped reconnect did not keep groups and cooldown");
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port, DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = mode };
            using (var output = new LscTuyaOutput(settings, (_, _) => {}))
            {
                output.Start(); long end = Environment.TickCount64 + 15000;
                while (!server.IsCompleted && Environment.TickCount64 < end) { output.Offer(SolidEdge(0,255,0)); Thread.Sleep(25); }
                Check(server.Status == TaskStatus.RanToCompletion, $"LSC mode {mode} TCP reconnect retains grouped mode and 500 ms cooldown");
                if (mode == 7 || mode == 8)
                {
                    using var status = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                    string detail = status.RootElement.GetProperty("lastError").GetString();
                    Check(detail.Contains("Protection TCP") && !detail.Contains("Turbo suspendu"),
                        "LSC Turbo stays selected under a durable adaptive cap after real TCP loss");
                }
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        // Reproduces startup timeout before any DPS: 905 must not suspend Turbo
        // permanently, and the next session must send the fresh image.
        private static void LscStartupRetryTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var release = new ManualResetEventSlim(false);
            using var gotColor = new ManualResetEventSlim(false);
            var server = Task.Run(() => {
                using (var first = listener.AcceptTcpClient())
                {
                    // Accept TCP, but deliberately never negotiate.
                    Thread.Sleep(3500);
                }
                using (var second = listener.AcceptTcpClient())
                {
                    second.ReceiveTimeout = 5000;
                    var stream = second.GetStream();
                    var session = LscMockHandshake(stream, key);
                    var a = LscMockReadDps(stream, session);
                    if (a.bytes.Length <= 13 || BinaryPrimitives.ReadUInt16BigEndian(a.bytes.AsSpan(5,2)) != 120)
                        throw new IOException("expected fresh grouped green after startup retry");
                    gotColor.Set();
                    release.Wait(5000);
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port, DeviceId = "synthetic",
                LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = 8 };
            using (var output = new LscTuyaOutput(settings, (_, _) => {}))
            {
                output.Start(); long end = Environment.TickCount64 + 15000;
                bool sawHandshakeError = false;
                while (!gotColor.IsSet && !server.IsCompleted && Environment.TickCount64 < end)
                {
                    using var status = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                    var root = status.RootElement;
                    if (root.GetProperty("err905").GetInt32() > 0)
                    {
                        string detail = root.GetProperty("lastError").GetString() ?? "";
                        sawHandshakeError |= detail.Contains("905 Negociation Tuya 0x03/0x04") &&
                            !detail.Contains("Turbo suspendu");
                    }
                    output.Offer(root.GetProperty("err905").GetInt32() == 0 ? SolidEdge(255,0,0) : SolidEdge(0,255,0));
                    Thread.Sleep(25);
                }
                using var recovered = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                var r = recovered.RootElement;
                Check(sawHandshakeError && gotColor.IsSet && r.GetProperty("sessionReady").GetBoolean() &&
                    !(r.GetProperty("lastError").GetString() ?? "").Contains("Turbo suspendu") &&
                    r.GetProperty("effectiveGroups").GetInt32() == 3,
                    "LSC startup handshake timeout is identified and recovered without permanent Turbo suspension");
                release.Set();
                server.Wait(5000);
            }
            listener.Stop();
        }

        private static void LscColorTransitionTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback,0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            int stage = 0;
            var server = Task.Run(() => {
                using var client = listener.AcceptTcpClient();
                client.ReceiveTimeout = 4000;
                var stream = client.GetStream();
                var session = LscMockHandshake(stream,key);
                int[] hues = {60,240,120};
                for (int step=0; step<hues.Length; step++)
                {
                    Volatile.Write(ref stage,step);
                    var zones = new HashSet<int>();
                    long start = Environment.TickCount64;
                    while (zones.Count < 20 && Environment.TickCount64 - start < 3000)
                    {
                        var packet = LscMockReadDps(stream,session);
                        int hue = BinaryPrimitives.ReadUInt16BigEndian(packet.bytes.AsSpan(5,2));
                        if (hue != hues[step])
                        {
                            if (step > 0 && hue == hues[step-1]) continue;
                            throw new IOException("unexpected blended hue during scene change");
                        }
                        for (int j=12;j<packet.bytes.Length;j++) zones.Add(packet.bytes[j]);
                    }
                    if (zones.Count!=20) throw new IOException("scene change failed to reach all 20 physical segments");
                }
            });
            var settings = new LscTuyaSettings { Enabled=true,Host="127.0.0.1",Port=port,DeviceId="synthetic",
                LocalKey="0123456789abcdef",Segments=20,SmoothingMs=80,MaxFps=8,Clockwise=false };
            using (var output = new LscTuyaOutput(settings,(_,_)=>{}))
            {
                output.Start(); long end=Environment.TickCount64+14000;
                while (!server.IsCompleted && Environment.TickCount64<end)
                {
                    int n=Volatile.Read(ref stage);
                    output.Offer(n==0?SolidEdge(255,255,0):n==1?SolidEdge(0,0,255):SolidEdge(0,255,0));
                    Thread.Sleep(25);
                }
                Check(server.Status==TaskStatus.RanToCompletion,"LSC anti-clockwise live yellow/blue/green changes reach all segments without blended hue");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscCalibrationResumeTest(int mode, int pattern = 0)
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = Task.Run(() =>
            {
                long firstAt = Environment.TickCount64;
                using (var first = listener.AcceptTcpClient())
                {
                    first.ReceiveTimeout = 10000;
                    var stream = first.GetStream(); var session = LscMockHandshake(stream, key);
                    var hues = new HashSet<int>();
                    var values = new List<int>();
                    var sats = new List<int>();
                    long prior = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        var packet = LscMockReadDps(stream, session);
                        long at = Environment.TickCount64;
                        if (prior != 0 && at - prior < 220) throw new IOException("calibration faster than safe cadence");
                        prior = at;
                        hues.Add(BinaryPrimitives.ReadUInt16BigEndian(packet.bytes.AsSpan(5,2)));
                        sats.Add(BinaryPrimitives.ReadUInt16BigEndian(packet.bytes.AsSpan(7,2)));
                        values.Add(BinaryPrimitives.ReadUInt16BigEndian(packet.bytes.AsSpan(9,2)));
                    }
                    if (pattern == 0 && !hues.SetEquals(new[] {0,120,240})) throw new IOException("calibration colors invalid");
                    if (pattern == 2 && !(values[0] == 0 && values[1] == 800 && values[2] == 0 && sats[1] >= 90 && sats[1] <= 110))
                        throw new IOException("top-only warm white calibration wrong");
                    while (stream.ReadByte() >= 0) { } // wait for intentional session close
                    if (mode == 8 && Environment.TickCount64 - firstAt > 5000)
                        throw new IOException("Turbo Plus calibration did not resume early");
                }
                using (var second = listener.AcceptTcpClient())
                {
                    second.ReceiveTimeout = 5000;
                    var stream = second.GetStream(); var session = LscMockHandshake(stream, key);
                    for (int i = 0; i < 3; i++)
                    {
                        var packet = LscMockReadDps(stream, session);
                        if (BinaryPrimitives.ReadUInt16BigEndian(packet.bytes.AsSpan(5,2)) != 60)
                            throw new IOException("live yellow not restored after calibration");
                    }
                }
            });
            var settings = new LscTuyaSettings { Enabled = true, Host = "127.0.0.1", Port = port,
                DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20, SmoothingMs = 0, MaxFps = mode, BlueTop = pattern == 2 ? 90 : 100 };
            using (var output = new LscTuyaOutput(settings, (_, _) => {}))
            {
                // Actual capture sources reuse the same immutable object while edge colors stay unchanged.
                // The old timestamp expires well before the test's live-resume phase.
                var reused = SolidEdge(255,255,0);
                output.TriggerTestColors(pattern); output.Start();
                long end = Environment.TickCount64 + 15000;
                while (!server.IsCompleted && Environment.TickCount64 < end)
                { output.Offer(reused); Thread.Sleep(25); }
                Check(server.Status == TaskStatus.RanToCompletion, $"LSC mode {mode} resumes all 3 live colors after calibration from reused capture object");
                if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            }
            listener.Stop();
        }

        private static void LscTurboPlusFeedbackTest()
        {
            var key = Encoding.ASCII.GetBytes("0123456789abcdef");
            var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var output = new LscTuyaOutput(new LscTuyaSettings { Enabled = true, Host = "127.0.0.1",
                Port = port, DeviceId = "synthetic", LocalKey = "0123456789abcdef", Segments = 20,
                SmoothingMs = 0, MaxFps = 8 }, (_, _) => {});
            var server = Task.Run(() =>
            {
                using var client = listener.AcceptTcpClient();
                client.ReceiveTimeout = 5000;
                var stream = client.GetStream(); var session = LscMockHandshake(stream, key);
                var seen = new HashSet<int>(); long prior = 0;
                long end = Environment.TickCount64 + 75000;
                while (Environment.TickCount64 < end)
                {
                    var packet = LscMockReadDps(stream, session);
                    var reply = Tuya35Protocol.EncodeFrameV35(session, packet.seq, Tuya35Protocol.CmdControlNew, new byte[]{0,0,0,0});
                    stream.Write(reply,0,reply.Length);
                    using var status = JsonDocument.Parse(StatusJson.Build(output.WriteStatus));
                    int interval = status.RootElement.GetProperty("intervalMs").GetInt32();
                    long now = Environment.TickCount64;
                    if (prior != 0 && now - prior < 125) throw new IOException("Turbo Plus wire pacing below absolute floor");
                    prior = now; seen.Add(interval);
                    if (interval == 143 && seen.IsSupersetOf(new[] {250,200,182,167,143})) return;
                }
                throw new IOException("Turbo Plus stage sequence did not complete");
            });
            output.Start();
            long until = Environment.TickCount64 + 80000;
            int n = 0;
            while (!server.IsCompleted && Environment.TickCount64 < until)
            {
                // A changing deterministic color stream, not a stale static frame.
                n++;
                output.Offer(SolidEdge((byte)(n*29), (byte)(n*47), (byte)(n*71)));
                Thread.Sleep(25);
            }
            Check(server.Status == TaskStatus.RanToCompletion, "LSC Turbo Plus reaches all five paced stages with correlated mock responses");
            if (server.IsFaulted) Console.WriteLine(server.Exception?.GetBaseException().Message);
            listener.Stop();
        }

        private static byte[] LscMockHandshake(NetworkStream stream, byte[] key)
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
