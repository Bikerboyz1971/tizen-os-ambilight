using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using static System.FormattableString;

namespace Service
{
    // Pilote direct Samsung Tizen -> Boitier LSC Smart Connect (Tuya v3.5, TCP 6668) :
    // - Thread dedie avec boite aux lettres 1-slot (aucun blocage de Capture.cs, abandon des trames obsoletes)
    // - Connexion TCP persistante, handshake 3 passes (0x03 -> 0x04 -> 0x05) et Heartbeat (0x09)
    // - Lissage temporel RGB exponentiel + coupures de scene rapides
    // - Envoi DPS 61 par groupes de couleurs proches, avec fallback unitaire et cadence adaptative.
    // - Comptage et gestion adaptative des erreurs 904, 905 et 914 (avec anti-verrouillage sur 914)
    sealed class LscTuyaOutput : IDisposable
    {
        private const int ConnectTimeoutMs = 3000;
        private const int SendTimeoutMs = 2000;
        private const int HandshakeTimeoutMs = 3000;
        private const int HeartbeatIntervalMs = 9000;
        private const int MaxBackoffMs = 15000;
        private const int KeyLockoutMs = 60000; // pause de securite apres 3 erreurs 914 consecutives
        private const int SafeIntervalMs = 250; // maximum 4 commandes/s en mode de secours

        private readonly LscTuyaSettings _settings;
        private readonly Action<string, string> _log;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private Thread _worker;
        private Socket _socket;
        private byte[] _localKeyBytes;
        private byte[] _sessionKey;
        private uint _seq;
        private byte[] _rxBuf = new byte[8192];
        private int _rxLen;

        private EdgeFrame _pendingFrame;
        private int _pendingTestConn;
        private long _testColorsUntilTicks;

        private double[] _smoothRgb;
        private byte[] _lastSentRgb;
        private bool[] _lastSentValid;
        private long _lastControlAt;
        private long _calibrationSentFor;
        private bool _powered;
        private int _stopping;
        private int _roundRobinCursor;
        private byte _lastAvgLuma;

        private volatile bool _connected;
        private volatile bool _sessionReady;
        private volatile string _lastError;
        private long _nextConnectTicks;
        private int _backoffMs = 1000;
        private int _consecutive914;
        private int _dynamicMinIntervalMs;
        private bool _allowGroups = true;
        private bool _groupSent;
        private int _stableCommands;
        private int[] _waitingCycles;
        // The old maxFps was a cycle budget (up to 3 commands/cycle).
        // Keep its saved values; 2 ~= 4 commands/s, 4 ~= 8 commands/s.
        private int TargetIntervalMs => Math.Max(_allowGroups ? 125 : SafeIntervalMs,
            1000 / (2 * Math.Clamp(_settings.MaxFps, 1, 25)));
        private int StartIntervalMs => Math.Max(SafeIntervalMs, TargetIntervalMs);

        private long _framesSent;
        private long _commandsSent;
        private long _framesDropped;
        private long _sendErrors;
        private int _err904;
        private int _err905;
        private int _err914;

        public LscTuyaOutput(LscTuyaSettings settings, Action<string, string> log)
        {
            _settings = settings;
            _log = log;
            _dynamicMinIntervalMs = StartIntervalMs;
        }

        public LscTuyaSettings Settings => _settings;
        public string Endpoint => Invariant($"{_settings.Host}:{_settings.Port}");
        public bool IsConnected => _connected && _sessionReady;

        public void Start()
        {
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "LSC-Tuya35" };
            _worker.Start();
        }

        public void Offer(EdgeFrame frame)
        {
            if (frame == null || Volatile.Read(ref _stopping) != 0) return;
            if (!_settings.AutoActivate)
                return;

            var overwritten = Interlocked.Exchange(ref _pendingFrame, frame);
            if (overwritten != null)
                Interlocked.Increment(ref _framesDropped);
            Signal();
        }

        public void TriggerTestConnection()
        {
            Interlocked.Exchange(ref _pendingTestConn, 1);
            Interlocked.Exchange(ref _nextConnectTicks, 0);
            Volatile.Write(ref _consecutive914, 0);
            Signal();
        }

        public void TriggerTestColors()
        {
            Interlocked.Exchange(ref _testColorsUntilTicks, Environment.TickCount64 + 6000);
            Interlocked.Exchange(ref _nextConnectTicks, 0);
            Signal();
        }

        public void WriteStatus(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteBoolean("enabled", true);
            w.WriteString("endpoint", Endpoint);
            w.WriteBoolean("connected", _connected);
            w.WriteBoolean("sessionReady", _sessionReady);
            w.WriteNumber("segments", _settings.Segments);
            w.WriteNumber("framesSent", Interlocked.Read(ref _framesSent));
            w.WriteNumber("commandsSent", Interlocked.Read(ref _commandsSent));
            w.WriteNumber("framesDropped", Interlocked.Read(ref _framesDropped));
            w.WriteNumber("sendErrors", Interlocked.Read(ref _sendErrors));
            w.WriteNumber("err904", Volatile.Read(ref _err904));
            w.WriteNumber("err905", Volatile.Read(ref _err905));
            w.WriteNumber("err914", Volatile.Read(ref _err914));
            w.WriteString("lastError", _lastError);
            w.WriteEndObject();
        }

        private void WorkerLoop()
        {
            var token = _cts.Token;
            var waits = new WaitHandle[] { _wake, token.WaitHandle };
            long lastHeartbeatAt = 0;
            long lastCycleAt = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    bool testRequested = Interlocked.Exchange(ref _pendingTestConn, 0) == 1;
                    if (testRequested)
                    {
                        CloseSocket();
                        _backoffMs = 1000;
                    }

                    if (_socket == null || !_sessionReady)
                    {
                        if (!_settings.AutoActivate && !testRequested && Interlocked.Read(ref _testColorsUntilTicks) <= Environment.TickCount64)
                        {
                            WaitHandle.WaitAny(waits, 250);
                            continue;
                        }
                        long waitMs = Interlocked.Read(ref _nextConnectTicks) - Environment.TickCount64;
                        if (waitMs > 0)
                        {
                            WaitHandle.WaitAny(waits, (int)Math.Min(waitMs, 1000));
                            continue;
                        }
                        ConnectAndNegotiate();
                        lastHeartbeatAt = Environment.TickCount64;
                        lastCycleAt = 0;
                        continue;
                    }

                    WaitHandle.WaitAny(waits, 25);
                    if (token.IsCancellationRequested) break;

                    DrainIncoming(_socket, _sessionKey);

                    long now = Environment.TickCount64;
                    if (now - lastHeartbeatAt >= HeartbeatIntervalMs)
                    {
                        SendFrame(_sessionKey, Tuya35Protocol.CmdHeartbeat, ReadOnlySpan<byte>.Empty);
                        lastHeartbeatAt = now;
                    }

                    long testUntil = Interlocked.Read(ref _testColorsUntilTicks);
                    if (testUntil > now)
                    {
                        if (_calibrationSentFor != testUntil)
                        {
                            EnsurePower();
                            SendCalibrationPattern();
                            _calibrationSentFor = testUntil;
                            lastCycleAt = now;
                        }
                        continue;
                    }

                    if (!_settings.AutoActivate) continue;
                    long elapsed = now - lastCycleAt;
                    if (lastCycleAt > 0 && elapsed < _dynamicMinIntervalMs) continue;
                    var frame = Interlocked.Exchange(ref _pendingFrame, null);
                    if (frame == null) continue;

                    EnsurePower();
                    ProcessAndSendFrame(frame, lastCycleAt == 0 ? 140 : (int)Math.Min(elapsed, 1000));
                    lastCycleAt = Environment.TickCount64;
                }
                catch (SocketException sex)
                {
                    if (token.IsCancellationRequested) break;
                    Interlocked.Increment(ref _err905);
                    FailAndBackoff(905, $"Erreur reseau TCP (905): {sex.SocketErrorCode}");
                }
                catch (TimeoutException tex)
                {
                    if (token.IsCancellationRequested) break;
                    Interlocked.Increment(ref _err905);
                    FailAndBackoff(905, $"Delai expire (905): {tex.Message}");
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    FailAndBackoff(0, ex.Message);
                }
            }
            CloseSocket();
        }

        private void ConnectAndNegotiate()
        {
            _localKeyBytes = Tuya35Crypto.ParseLocalKey(_settings.LocalKey);

            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                SendTimeout = SendTimeoutMs,
                ReceiveTimeout = HandshakeTimeoutMs
            };

            try
            {
                var connectTask = sock.ConnectAsync(_settings.Host, _settings.Port);
                if (!connectTask.Wait(ConnectTimeoutMs))
                    throw new TimeoutException(Invariant($"Connexion TCP vers {Endpoint} > {ConnectTimeoutMs} ms"));
            }
            catch
            {
                sock.Dispose();
                throw;
            }

            if (_cts.IsCancellationRequested) { sock.Dispose(); return; }
            _socket = sock;
            _powered = false;
            _connected = true;
            _sessionReady = false;
            _rxLen = 0;
            _seq = 0;

            // Etape 1 : SESS_KEY_NEG_START (0x03) -> 16 octets clientNonce chiffres avec localKey
            byte[] clientNonce = new byte[Tuya35Crypto.NonceSize];
            RandomNumberGenerator.Fill(clientNonce);
            SendFrame(_localKeyBytes, Tuya35Protocol.CmdSessKeyNegStart, clientNonce);

            // Etape 2 : SESS_KEY_NEG_RESP (0x04) <- deviceNonce(16) || HMAC-SHA256(localKey, clientNonce)(32)
            var resp = WaitHandshakePacket(sock, _localKeyBytes, HandshakeTimeoutMs, out int errCode, out string errMsg);
            if (resp == null)
            {
                if (errCode == Tuya35Protocol.ErrKeyVer)
                {
                    Interlocked.Increment(ref _err914);
                    Handle914Lockout(errMsg ?? "Cle locale rejetee par le boitier (914).");
                    return;
                }
                if (errCode == Tuya35Protocol.ErrPayload)
                    Interlocked.Increment(ref _err904);
                throw new InvalidOperationException(errMsg ?? "Pas de reponse 0x04 lors de la negociation Tuya 3.5 (904).");
            }

            if (resp.Command != Tuya35Protocol.CmdSessKeyNegResp || resp.Plaintext.Length != 48 || (resp.ReturnCode.HasValue && resp.ReturnCode.Value != 0))
            {
                Interlocked.Increment(ref _err904);
                throw new InvalidOperationException(Invariant($"Reponse handshake inattendue cmd=0x{resp.Command:X2} len={resp.Plaintext.Length} (904)."));
            }

            ReadOnlySpan<byte> deviceNonce = resp.Plaintext.AsSpan(0, 16);
            ReadOnlySpan<byte> deviceHmac = resp.Plaintext.AsSpan(16, 32);
            byte[] expectedHmac = Tuya35Crypto.HmacSha256(_localKeyBytes, clientNonce);
            if (!Tuya35Crypto.FixedTimeEquals(deviceHmac, expectedHmac))
            {
                Interlocked.Increment(ref _err914);
                Handle914Lockout("HMAC handshake 0x04 invalide : verifier la cle locale (914).");
                return;
            }

            // Etape 3 : SESS_KEY_NEG_FINISH (0x05) -> HMAC-SHA256(localKey, deviceNonce)(32)
            byte[] finishHmac = Tuya35Crypto.HmacSha256(_localKeyBytes, deviceNonce);
            SendFrame(_localKeyBytes, Tuya35Protocol.CmdSessKeyNegFinish, finishHmac);

            // Derivation de la cle de session AES-128-GCM
            _sessionKey = Tuya35Crypto.DeriveSessionKeyV35(_localKeyBytes, clientNonce, deviceNonce);
            _sessionReady = true;
            _backoffMs = 1000;
            Volatile.Write(ref _consecutive914, 0);
            _dynamicMinIntervalMs = StartIntervalMs;
            _stableCommands = 0;
            _groupSent = false;
            _lastSentRgb = null;
            _smoothRgb = null;
            _lastError = null;

            _log("LscTuyaConnected", Invariant($"segments={_settings.Segments} maxFps={_settings.MaxFps}"));
        }

        private void EnsurePower()
        {
            if (_powered) return;
            // Do not turn on the strip for a connection-only test.
            var initDps = new Dictionary<string, object> { [Tuya35Protocol.DpsPower] = true };
            byte[] initPlain = Tuya35Protocol.BuildControlNewPlaintext(initDps, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, initPlain);

            _powered = true;
        }

        private void Handle914Lockout(string message)
        {
            CloseSocket();
            Interlocked.Increment(ref _sendErrors);
            _lastError = message;
            int c = Interlocked.Increment(ref _consecutive914);
            int delay = c >= 3 ? KeyLockoutMs : 5000;
            Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + delay);
            _log("LscTuyaAuthError", Invariant($"code=914 consecutive={c} retryMs={delay}"));
        }

        private void ProcessAndSendFrame(EdgeFrame frame, int dtMs)
        {
            int zones = Math.Clamp(_settings.Segments, 1, 20);
            byte[] targetRgb = MapEdgesToZones(frame, zones, _settings.Clockwise, _settings.StartOffset);

            if (_smoothRgb == null || _smoothRgb.Length != targetRgb.Length)
            {
                _smoothRgb = new double[targetRgb.Length];
                for (int i = 0; i < targetRgb.Length; i++) _smoothRgb[i] = targetRgb[i];
                _lastAvgLuma = ComputeAverageLuma(targetRgb);
            }
            else
            {
                byte avgLuma = ComputeAverageLuma(targetRgb);
                bool sceneCut = Math.Abs(avgLuma - _lastAvgLuma) > 51;
                _lastAvgLuma = avgLuma;

                int tau = sceneCut ? Math.Min(40, _settings.SmoothingMs) : _settings.SmoothingMs;
                double alpha = tau <= 0 ? 1.0 : (1.0 - Math.Exp(-dtMs / (double)tau));
                for (int i = 0; i < targetRgb.Length; i++)
                    _smoothRgb[i] += (targetRgb[i] - _smoothRgb[i]) * alpha;
            }

            if (_lastSentRgb == null || _lastSentRgb.Length != zones * 3)
            {
                _lastSentRgb = new byte[zones * 3];
                _lastSentValid = new bool[zones];
                _waitingCycles = new int[zones];
            }

            // Selectionne les zones ayant franchi le seuil de variation, triees par priorite visuelle
            var candidates = new List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)>(zones);
            for (int i = 0; i < zones; i++)
            {
                int idx = (_roundRobinCursor + i) % zones;
                byte r = (byte)Math.Clamp((int)Math.Round(_smoothRgb[idx * 3]), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(_smoothRgb[idx * 3 + 1]), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(_smoothRgb[idx * 3 + 2]), 0, 255);

                int dr = Math.Abs(r - _lastSentRgb[idx * 3]);
                int dg = Math.Abs(g - _lastSentRgb[idx * 3 + 1]);
                int db = Math.Abs(b - _lastSentRgb[idx * 3 + 2]);
                int maxDelta = Math.Max(dr, Math.Max(dg, db));

                if (!_lastSentValid[idx] || maxDelta >= Math.Max(1, _settings.ChangeThreshold))
                {
                    _waitingCycles[idx] = Math.Min(10000, _waitingCycles[idx] + 1);
                    candidates.Add((idx, _lastSentValid[idx] ? maxDelta : 256, r, g, b, _waitingCycles[idx]));
                }
                else _waitingCycles[idx] = 0;
            }

            if (candidates.Count == 0)
            {
                Interlocked.Increment(ref _framesDropped);
                return;
            }

            // One fresh batch per cycle; never spend several blocking sends on an old frame.
            // Age protects small changes from starvation during busy scenes.
            var group = SelectGroup(candidates, _allowGroups, Math.Clamp(_settings.ChangeThreshold - 1, 0, 12));
            var item = group[0];
            var indices = new List<int>(group.Count);
            foreach (var member in group) indices.Add(member.zoneIndex + 1);
            if (group.Count > 1) _groupSent = true;
            SendZoneDps61(indices, item.r, item.g, item.b, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            foreach (var member in group)
            {
                // Cache what we actually transmitted, not the member's approximated target.
                _lastSentRgb[member.zoneIndex * 3] = item.r;
                _lastSentRgb[member.zoneIndex * 3 + 1] = item.g;
                _lastSentRgb[member.zoneIndex * 3 + 2] = item.b;
                _lastSentValid[member.zoneIndex] = true;
                _waitingCycles[member.zoneIndex] = 0;
            }
            _roundRobinCursor = (item.zoneIndex + 1) % zones;
            Interlocked.Increment(ref _framesSent);
            DrainIncoming(_socket, _sessionKey);
            if (++_stableCommands >= 16)
            {
                _stableCommands = 0;
                _dynamicMinIntervalMs = Math.Max(TargetIntervalMs, _dynamicMinIntervalMs - 25);
            }
        }

        internal static List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> SelectGroup(
            List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> candidates, bool allowGroups, int tolerance)
        {
            // Stable tie ordering follows the caller's round-robin traversal.
            int best = 0;
            for (int i = 1; i < candidates.Count; i++)
            {
                var a = candidates[i]; var b = candidates[best];
                if ((a.age >= 8 || b.age >= 8) && a.age != b.age ? a.age > b.age : a.delta > b.delta)
                    best = i;
            }
            var seed = candidates[best];
            var group = new List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> { seed };
            if (allowGroups)
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (i == best) continue;
                    var c = candidates[i];
                    if (Math.Max(Math.Abs(c.r - seed.r), Math.Max(Math.Abs(c.g - seed.g), Math.Abs(c.b - seed.b))) <= tolerance)
                        group.Add(c);
                }
            return group;
        }

        private void SendCalibrationPattern()
        {
            int zones = Math.Clamp(_settings.Segments, 1, 20);
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int valPermille = Math.Clamp((int)Math.Round(_settings.Brightness * 1000.0), 150, 1000);

            // Motif de calibration : Haut=Rouge(0), Droite=Vert(120), Bas=Jaune(60), Gauche=Bleu(240)
            int[] sideHues = { 0, 120, 60, 240 };
            for (int z = 0; z < zones; z++)
            {
                int logical = _settings.Clockwise ? z : ((zones - z) % zones);
                int physicalZone = ((logical + _settings.StartOffset) % zones + zones) % zones + 1;
                int side = Math.Min(3, (z * 4) / zones);
                string b64 = Tuya35Protocol.BuildSegmentBase64(physicalZone, sideHues[side], 1000, valPermille);
                var dps = new Dictionary<string, object> { [Tuya35Protocol.DpsSegmented] = b64 };
                byte[] plain = Tuya35Protocol.BuildControlNewPlaintext(dps, nowUnix);
                long delay = SafeIntervalMs - (Environment.TickCount64 - _lastControlAt);
                if (delay > 0) _cts.Token.WaitHandle.WaitOne((int)delay);
                SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain);
                Interlocked.Increment(ref _commandsSent);
                long errorsBefore = Interlocked.Read(ref _sendErrors) + Volatile.Read(ref _err904);
                DrainIncoming(_socket, _sessionKey);
                if (Interlocked.Read(ref _sendErrors) + Volatile.Read(ref _err904) != errorsBefore)
                    break;
            }
            _lastSentRgb = null;
            Interlocked.Increment(ref _framesSent);
        }

        private void SendZoneDps61(IReadOnlyList<int> zones, byte r, byte g, byte b, long unixTs)
        {
            var (h, s, v) = Tuya35Protocol.RgbToHsvTuya(r, g, b);
            int sScaled = Math.Clamp((int)Math.Round(s * _settings.Saturation), 0, 1000);
            int vScaled = Math.Clamp((int)Math.Round(v * _settings.Brightness), 0, 1000);

            string b64 = Convert.ToBase64String(Tuya35Protocol.BuildGroupedSegmentPayloadBytes(zones, h, sScaled, vScaled));
            var dps = new Dictionary<string, object>
            {
                [Tuya35Protocol.DpsSegmented] = b64
            };
            byte[] plain = Tuya35Protocol.BuildControlNewPlaintext(dps, unixTs);
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain);
            Interlocked.Increment(ref _commandsSent);
        }

        private void SendFrame(byte[] key, uint cmd, ReadOnlySpan<byte> plaintext)
        {
            if (cmd == Tuya35Protocol.CmdControlNew)
            {
                long delay = _dynamicMinIntervalMs - (Environment.TickCount64 - _lastControlAt);
                if (delay > 0) _cts.Token.WaitHandle.WaitOne((int)delay);
                _cts.Token.ThrowIfCancellationRequested();
                _lastControlAt = Environment.TickCount64;
            }
            var sock = _socket ?? throw new SocketException((int)SocketError.NotConnected);
            uint seq = ++_seq;
            byte[] frame = Tuya35Protocol.EncodeFrameV35(key, seq, cmd, plaintext);
            int sent = 0;
            while (sent < frame.Length)
            {
                int n = sock.Send(frame, sent, frame.Length - sent, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                sent += n;
            }
        }

        private Tuya35Protocol.DecodedPacket WaitHandshakePacket(Socket sock, byte[] key, int timeoutMs, out int errCode, out string errDetail)
        {
            errCode = Tuya35Protocol.ErrNone;
            errDetail = null;
            sock.ReceiveTimeout = timeoutMs;
            long deadline = Environment.TickCount64 + timeoutMs;

            while (Environment.TickCount64 < deadline)
            {
                if (Tuya35Protocol.TryDecodeFrameV35(_rxBuf, ref _rxLen, key, out var pkt, out errCode, out errDetail))
                    return pkt;

                if (_rxLen >= _rxBuf.Length) _rxLen = 0;
                int n = sock.Receive(_rxBuf, _rxLen, _rxBuf.Length - _rxLen, SocketFlags.None);
                if (n <= 0)
                {
                    errCode = Tuya35Protocol.ErrOffline;
                    errDetail = "Connexion fermee par le boitier LSC (905).";
                    return null;
                }
                _rxLen += n;
            }
            errCode = Tuya35Protocol.ErrOffline;
            errDetail = "Delai de reponse handshake 0x04 depasse (905).";
            return null;
        }

        private void DrainIncoming(Socket sock, byte[] key)
        {
            if (sock == null || key == null) return;
            while (sock.Poll(0, SelectMode.SelectRead))
            {
                if (_rxLen >= _rxBuf.Length) _rxLen = 0;
                int n = sock.Receive(_rxBuf, _rxLen, _rxBuf.Length - _rxLen, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                _rxLen += n;

                while (Tuya35Protocol.TryDecodeFrameV35(_rxBuf, ref _rxLen, key, out var pkt, out int err, out string detail))
                {
                    if (err == Tuya35Protocol.ErrPayload)
                    {
                        Interlocked.Increment(ref _err904);
                        ThrottleOnProtocolError(904, detail);
                    }
                    else if (err == Tuya35Protocol.ErrKeyVer)
                    {
                        Interlocked.Increment(ref _err914);
                        throw new InvalidOperationException(detail ?? "Session Tuya 3.5 desynchronisee (914).");
                    }
                    else if (pkt?.ReturnCode is uint rc && rc != 0)
                    {
                        Interlocked.Increment(ref _err904);
                        ThrottleOnProtocolError(904, Invariant($"Code retour boitier non nul ({rc})."));
                    }
                }
            }
        }

        private void ThrottleOnProtocolError(int code, string detail)
        {
            if (_groupSent && _allowGroups)
            {
                _allowGroups = false;
                _log("LscTuyaFallback", "DPS61 group disabled after protocol error; single-zone mode.");
            }
            _stableCommands = 0;
            _dynamicMinIntervalMs = Math.Min(2000, Math.Max(500, _dynamicMinIntervalMs * 2));
            _lastSentRgb = null;
            _lastError = Invariant($"Erreur {code}: {detail ?? "charge utile refusee"} (cadence ajustee)");
            _log("LscTuyaThrottle", Invariant($"code={code} intervalMs={_dynamicMinIntervalMs}"));
        }

        private static byte[] MapEdgesToZones(EdgeFrame frame, int zones, bool clockwise, int startOffset)
        {
            int srcCount = frame.Rgb.Length / 3;
            byte[] mapped = new byte[zones * 3];
            int normOffset = ((startOffset % zones) + zones) % zones;

            for (int z = 0; z < zones; z++)
            {
                // Interpolation circulaire sur l'anneau horaire des 14 points (Haut -> Droite -> Bas -> Gauche)
                double ringPos = (z / (double)zones) * srcCount;
                int lo = ((int)Math.Floor(ringPos)) % srcCount;
                int hi = (lo + 1) % srcCount;
                double frac = ringPos - Math.Floor(ringPos);

                byte r = (byte)Math.Round(frame.Rgb[lo * 3] + (frame.Rgb[hi * 3] - frame.Rgb[lo * 3]) * frac);
                byte g = (byte)Math.Round(frame.Rgb[lo * 3 + 1] + (frame.Rgb[hi * 3 + 1] - frame.Rgb[lo * 3 + 1]) * frac);
                byte b = (byte)Math.Round(frame.Rgb[lo * 3 + 2] + (frame.Rgb[hi * 3 + 2] - frame.Rgb[lo * 3 + 2]) * frac);

                int dirIdx = clockwise ? z : ((zones - z) % zones);
                int dstZone = (dirIdx + normOffset) % zones;
                mapped[dstZone * 3] = r;
                mapped[dstZone * 3 + 1] = g;
                mapped[dstZone * 3 + 2] = b;
            }
            return mapped;
        }

        private static byte ComputeAverageLuma(byte[] rgb)
        {
            int count = rgb.Length / 3;
            if (count == 0) return 0;
            long sum = 0;
            for (int i = 0; i < rgb.Length; i += 3)
                sum += (54 * rgb[i] + 183 * rgb[i + 1] + 19 * rgb[i + 2]) >> 8;
            return (byte)(sum / count);
        }

        private void FailAndBackoff(int code, string reason)
        {
            if (_groupSent && _allowGroups)
            {
                _allowGroups = false;
                _log("LscTuyaFallback", "DPS61 group disabled after connection error; single-zone mode.");
            }
            _stableCommands = 0;
            CloseSocket();
            Interlocked.Increment(ref _sendErrors);
            _lastError = reason;
            int wait = _backoffMs;
            Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + wait);
            _backoffMs = Math.Min(_backoffMs * 2, MaxBackoffMs);
            _log("LscTuyaDisconnected", Invariant($"code={code} retryMs={wait}"));
        }

        private void CloseSocket()
        {
            _connected = false;
            _sessionReady = false;
            _sessionKey = null;
            var sock = Interlocked.Exchange(ref _socket, null);
            if (sock == null) return;
            try { sock.Shutdown(SocketShutdown.Both); } catch { }
            try { sock.Dispose(); } catch { }
        }

        private void Signal()
        {
            try { _wake.Set(); } catch (ObjectDisposedException) { }
        }

        public void RequestStop()
        {
            if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
            _cts.Cancel();
            Signal();
            CloseSocket();
        }

        public void Dispose()
        {
            RequestStop();
            if (_worker == null || _worker.Join(ConnectTimeoutMs + 1000))
            {
                _cts.Dispose();
                _wake.Dispose();
            }
        }
    }
}