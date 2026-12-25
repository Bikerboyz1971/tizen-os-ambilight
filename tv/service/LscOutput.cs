using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Service
{
    // Dedicated mailbox worker: never wait for the Tuya TCP connection on the capture thread.
    sealed class LscOutput : IDisposable
    {
        private readonly IPAddress _ip;
        private readonly byte[] _key;
        private readonly object _gate = new object();
        private readonly Thread _thread;
        private volatile bool _stopping;
        private EdgeFrame _latest;
        private long _lastFrameAt;
        private long _commands, _errors;
        private volatile string _state = "waiting";
        private static readonly int[][] Groups = {
            new[] {1,2,3,4,5}, new[] {6,7,8,9,10,11,12,13,14,15}, new[] {16,17,18,19,20}
        };

        private LscOutput(IPAddress ip, byte[] key)
        {
            _ip = ip;
            _key = key;
            _thread = new Thread(Run) { IsBackground = true, Name = "LSC" };
            _thread.Start();
        }

        // Personal configuration is injected into the package locally before signing.
        // An absent, disabled or malformed configuration never starts an output.
        public static LscOutput Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (!root.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True) return null;
                string address = root.GetProperty("ip").GetString();
                if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
                    throw new FormatException("Invalid local LSC address");
                var key = Encoding.UTF8.GetBytes(root.GetProperty("key").GetString() ?? "");
                if (key.Length != 16) throw new FormatException("Invalid key length");
                return new LscOutput(ip, key);
            }
            catch { Console.Error.WriteLine("[LSC] Configuration invalid (details hidden)"); return null; }
        }

        public void Offer(EdgeFrame frame)
        {
            if (_stopping) return;
            lock (_gate) { _latest = frame; _lastFrameAt = Environment.TickCount64; }
        }

        internal static (int H, int S, int V) Color(byte[] rgb, int offset, int count)
        {
            double r = 0, g = 0, b = 0;
            for (int i = offset; i < offset + count * 3; i += 3)
            { r += rgb[i]; g += rgb[i+1]; b += rgb[i+2]; }
            r /= count * 255.0; g /= count * 255.0; b /= count * 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), delta = max - min;
            double hue = delta == 0 ? 0 : max == r ? (g-b)/delta : max == g ? 2+(b-r)/delta : 4+(r-g)/delta;
            hue = (hue / 6 + 1) % 1;
            return ((int)Math.Round(hue * 24) * 15 % 360, (max == 0 ? 0 : (int)Math.Round(delta / max * 10) * 100), Math.Min(400, (int)Math.Round(max * 16) * 25));
        }

        internal static string Payload(IEnumerable<int> indices, (int H, int S, int V) color)
        {
            var ids = new List<int>(indices);
            if (ids.Count < 1 || ids.Count > 20 || ids.Exists(i => i < 1 || i > 20)) throw new ArgumentException("Invalid segment list");
            var raw = new byte[12 + ids.Count];
            raw[1] = 1; raw[3] = 20; raw[4] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(5), (ushort)color.H);
            BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(7), (ushort)color.S);
            BinaryPrimitives.WriteUInt16BigEndian(raw.AsSpan(9), (ushort)color.V);
            raw[11] = (byte)(128 + ids.Count);
            for (int i = 0; i < ids.Count; i++) raw[12 + i] = (byte)ids[i];
            return Convert.ToBase64String(raw);
        }

        private void Run()
        {
            using var device = new Tuya35(_key);
            bool connected = false;
            var previous = new (int H, int S, int V)?[3];
            int backoff = 500;
            long lastSend = 0;
            while (!_stopping)
            {
                long cycle = Environment.TickCount64;
                EdgeFrame frame;
                lock (_gate) frame = cycle - _lastFrameAt <= 2000 ? _latest : null;
                if (frame == null)
                {
                    if (connected)
                    {
                        // Pause/stale capture releases the LSC connection (app can take over).
                        // Do not change power state on a user-controlled light behind its back.
                        device.Dispose(); connected = false; Array.Clear(previous, 0, previous.Length);
                    }
                    _state = "waiting";
                    Sleep(250); continue;
                }
                try
                {
                    if (!connected || cycle - lastSend > 20000)
                    {
                        _state = "connecting";
                        device.Connect(_ip); connected = true;
                        Array.Clear(previous, 0, previous.Length);
                    }
                    // Snapshot is immutable; mapping mirrors the validated phone bridge.
                    var targets = new[] { Color(frame.Rgb, frame.LeftOffset, frame.V), Color(frame.Rgb, frame.TopOffset, frame.H), Color(frame.Rgb, frame.RightOffset, frame.V) };
                    var grouped = new Dictionary<(int H, int S, int V), List<int>>();
                    for (int i = 0; i < targets.Length; i++)
                    {
                        if (previous[i] == targets[i]) continue;
                        if (!grouped.TryGetValue(targets[i], out var ids)) grouped[targets[i]] = ids = new List<int>();
                        ids.AddRange(Groups[i]);
                    }
                    foreach (var target in grouped)
                    {
                        if (_stopping) break;
                        device.Set(61, Payload(target.Value, target.Key));
                        lastSend = Environment.TickCount64;
                        Interlocked.Increment(ref _commands);
                        for (int i = 0; i < targets.Length; i++)
                            if (targets[i] == target.Key) previous[i] = targets[i];
                    }
                    _state = "streaming"; backoff = 500;
                    Sleep((int)Math.Max(50, 500 - (Environment.TickCount64 - cycle)));
                }
                catch
                {
                    Interlocked.Increment(ref _errors);
                    device.Dispose(); connected = false;
                    Array.Clear(previous, 0, previous.Length);
                    _state = "retrying"; Sleep(backoff); backoff = Math.Min(5000, backoff * 2);
                }
            }
        }

        private void Sleep(int ms)
        {
            while (!_stopping && ms > 0) { int part = Math.Min(100, ms); Thread.Sleep(part); ms -= part; }
        }

        public void WriteStatus(Utf8JsonWriter w)
        {
            w.WriteStartObject(); w.WriteBoolean("enabled", true); w.WriteString("state", _state);
            w.WriteNumber("commands", Interlocked.Read(ref _commands)); w.WriteNumber("errors", Interlocked.Read(ref _errors));
            w.WriteEndObject();
        }

        public void Dispose()
        {
            _stopping = true;
            _thread.Join(1500);
        }
    }
}
