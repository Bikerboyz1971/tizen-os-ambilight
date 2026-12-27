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
    // - DPS61 unitaire ou groupes TEST (3/6), dernier frame disponible, plafond 4 cmd/s, repli sur erreur.
    // - Ruban TEST en U (gauche, haut, droite), sans zone basse.
    // - Comptage et gestion adaptative des erreurs 904, 905 et 914 (avec anti-verrouillage sur 914)
    sealed class LscTuyaOutput : IDisposable
    {
        private const int ConnectTimeoutMs = 3000;
        private const int SendTimeoutMs = 2000;
        private const int HandshakeTimeoutMs = 3000;
        private const int HeartbeatIntervalMs = 9000;
        private const int HandoverQuietMs = 1000;
        private const int LateFinishWindowMs = 2000;
        private const int AuthStableMs = 30000;
        private const int MaxFrameAgeMs = 2000;
        // A replaced worker must finish closing its connection before a new worker negotiates.
        private static readonly SemaphoreSlim SessionOwner = new SemaphoreSlim(1, 1);
        private static long _lastOwnerReleaseAt;
        // Only mutated by the worker holding SessionOwner. Keep the first evidence
        // and existing retry deadlines across settings changes within this service.
        private sealed class EndpointHistory
        {
            public string FirstFault;
            public string FirstBreak;
            public string LastDisconnect;
            public long RetryAt;
            public int BackoffMs = 1000;
            public int Consecutive914;
            public long Attempts;
        }
        private static readonly Dictionary<string, EndpointHistory> Histories =
            new Dictionary<string, EndpointHistory>(StringComparer.Ordinal);
        private EndpointHistory _history;
        private volatile string _firstFault;
        private volatile string _firstBreak;
        private long _attempts;
        private uint _finishSeq;
        private bool _lateFinishSeen;
        private int _lateFinishAcks;
        private string _stage = "idle";
        private string _lastTx = "none";
        private string _lastRx = "none";
        private long _lastTxAt;
        private long _lastRxAt;
        private int _sessionDps;
        private int _sessionGrouped;
        private int _sessionHeartbeatTx;
        private int _sessionHeartbeatRx;
        private int _sessionRx;
        private const int MaxBackoffMs = 15000;
        private const int KeyLockoutMs = 60000; // pause de securite apres 3 erreurs 914 consecutives
        private const int SafeControlIntervalMs = 250; // jamais plus de 4 commandes TCP/s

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

        private sealed class CapturedFrame
        {
            public readonly EdgeFrame Frame;
            public readonly long At;
            public CapturedFrame(EdgeFrame frame, long at) { Frame = frame; At = at; }
        }
        private CapturedFrame _pendingFrame;
        private long _staleFrames;
        private long _sessions;
        private long _longestSessionMs;
        private volatile string _lastDisconnect;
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
        private int _stableCommands;
        private readonly int[][] _preciseGroups;
        private readonly int[][] _selectedGroups;
        private volatile bool _groupFallback;
        private bool _groupSent;
        private int[] _waitingCycles;
        private long _sessionReadyAt;
        private int TargetIntervalMs => Math.Max(SafeControlIntervalMs, 500 / Math.Max(1, _settings.MaxFps));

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
            _dynamicMinIntervalMs = TargetIntervalMs;
            int zones = Math.Clamp(settings.Segments, 1, 20);
            _preciseGroups = BuildZoneGroups(zones, settings.Clockwise, settings.StartOffset, 0);
            // 5/6 are explicit mode selections in the pre-existing maxFps field.
            // Legacy values, including 2 and 4, still mean precise. No config migration.
            int mode = settings.MaxFps == 5 ? 3 : settings.MaxFps == 6 ? 6 : 0;
            _selectedGroups = mode == 0 ? _preciseGroups : BuildZoneGroups(zones, settings.Clockwise, settings.StartOffset, mode);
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

            var overwritten = Interlocked.Exchange(ref _pendingFrame, new CapturedFrame(frame, Environment.TickCount64));
            if (overwritten != null)
                Interlocked.Increment(ref _framesDropped);
            Signal();
        }

        public void TriggerTestConnection()
        {
            Interlocked.Exchange(ref _pendingTestConn, 1);
            Signal();
        }

        public void TriggerTestColors()
        {
            Interlocked.Exchange(ref _testColorsUntilTicks, Environment.TickCount64 + 6000);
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
            long now = Environment.TickCount64;
            long sessionAt = Interlocked.Read(ref _sessionReadyAt);
            long currentMs = _sessionReady && sessionAt != 0 ? Math.Max(0, now - sessionAt) : 0;
            w.WriteNumber("sessions", Interlocked.Read(ref _sessions));
            w.WriteNumber("sessionSeconds", currentMs / 1000);
            w.WriteNumber("longestSessionSeconds", Math.Max(currentMs, Interlocked.Read(ref _longestSessionMs)) / 1000);
            w.WriteNumber("retryInSeconds", _sessionReady ? 0 : (Math.Max(0, Interlocked.Read(ref _nextConnectTicks) - now) + 999) / 1000);
            w.WriteNumber("controlIntervalMs", Volatile.Read(ref _dynamicMinIntervalMs));
            w.WriteNumber("staleFrames", Interlocked.Read(ref _staleFrames));
            w.WriteBoolean("preciseFallback", _groupFallback);
            w.WriteString("lastDisconnect", _lastDisconnect);
            w.WriteString("firstFault", _firstFault);
            w.WriteString("firstBreak", _firstBreak);
            w.WriteNumber("connectionAttempts", Interlocked.Read(ref _attempts));
            w.WriteNumber("lateFinishAcks", Volatile.Read(ref _lateFinishAcks));
            w.WriteString("lastError", _groupFallback ? "Repli Precise (commande groupee ou connexion en erreur). " + (_lastError ?? "") : _lastError);
            w.WriteEndObject();
        }

        private void WorkerLoop()
        {
            var token = _cts.Token;
            bool ownsSession = false;
            try
            {
                SessionOwner.Wait(token);
                ownsSession = true;
                long quiet = HandoverQuietMs - (Environment.TickCount64 - Interlocked.Read(ref _lastOwnerReleaseAt));
                if (quiet > 0) token.WaitHandle.WaitOne((int)quiet);
                token.ThrowIfCancellationRequested();
                if (!Histories.TryGetValue(Endpoint, out _history))
                {
                    _history = new EndpointHistory();
                    Histories.Add(Endpoint, _history);
                }
                _firstFault = _history.FirstFault;
                _firstBreak = _history.FirstBreak;
                _lastDisconnect = _history.LastDisconnect;
                Interlocked.Exchange(ref _attempts, _history.Attempts);
                Interlocked.Exchange(ref _nextConnectTicks, _history.RetryAt);
                _backoffMs = _history.BackoffMs;
                _consecutive914 = _history.Consecutive914;
                RunSessionLoop(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                CloseSocket();
                if (ownsSession)
                {
                    Interlocked.Exchange(ref _lastOwnerReleaseAt, Environment.TickCount64);
                    SessionOwner.Release();
                }
            }
        }

        private void RunSessionLoop(CancellationToken token)
        {
            var waits = new WaitHandle[] { _wake, token.WaitHandle };
            long lastHeartbeatAt = 0;
            long lastCycleAt = 0;
            bool probePending = false;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    bool testRequested = Interlocked.Exchange(ref _pendingTestConn, 0) == 1;
                    // A healthy session already has its original periodic heartbeat.
                    // An offline check waits for the scheduled retry; no bypass of cooldown.
                    probePending |= testRequested && !_sessionReady;

                    if (_socket == null || !_sessionReady)
                    {
                        if (!_settings.AutoActivate && !probePending && Interlocked.Read(ref _testColorsUntilTicks) <= Environment.TickCount64)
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
                        probePending = false;
                        ConnectAndNegotiate();
                        lastHeartbeatAt = Environment.TickCount64;
                        lastCycleAt = 0;
                        continue;
                    }

                    WaitHandle.WaitAny(waits, 25);
                    if (token.IsCancellationRequested) break;

                    DrainIncoming(_socket, _sessionKey);
                    if (!_sessionReady) continue;

                    long now = Environment.TickCount64;
                    if (now - _sessionReadyAt >= 10000)
                    {
                        _backoffMs = 1000;
                        _history.BackoffMs = 1000;
                    }
                    // Completing the handshake alone is not proof of a stable session.
                    // Preserve the original 5/60s auth cooldown across immediate reconnect failures.
                    if (now - _sessionReadyAt >= AuthStableMs)
                    {
                        Volatile.Write(ref _consecutive914, 0);
                        _history.Consecutive914 = 0;
                    }
                    if (now - lastHeartbeatAt >= HeartbeatIntervalMs)
                    {
                        SendFrame(_sessionKey, Tuya35Protocol.CmdHeartbeat, ReadOnlySpan<byte>.Empty, "HB");
                        _sessionHeartbeatTx++;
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
                    if (now - _lastControlAt < _dynamicMinIntervalMs) continue;
                    var captured = Interlocked.Exchange(ref _pendingFrame, null);
                    if (captured == null) continue;
                    if (now - captured.At > MaxFrameAgeMs)
                    {
                        Interlocked.Increment(ref _staleFrames);
                        continue;
                    }

                    EnsurePower();
                    // Power-up may have waited for pacing. Prefer the latest capture, not a queued old one.
                    var latest = Interlocked.Exchange(ref _pendingFrame, null);
                    if (latest != null) captured = latest;
                    if (Environment.TickCount64 - captured.At > MaxFrameAgeMs)
                    {
                        Interlocked.Increment(ref _staleFrames);
                        continue;
                    }
                    ProcessAndSendFrame(captured.Frame, lastCycleAt == 0 ? 140 : (int)Math.Min(elapsed, 1000));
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
            _sessionDps = _sessionGrouped = _sessionHeartbeatTx = _sessionHeartbeatRx = _sessionRx = 0;
            _lastTx = _lastRx = "none";
            _lastTxAt = _lastRxAt = 0;
            _rxLen = 0;
            _seq = 0;
            _lateFinishSeen = false;
            _stage = "TCP connect";
            Interlocked.Exchange(ref _attempts, ++_history.Attempts);
            _localKeyBytes = Tuya35Crypto.ParseLocalKey(_settings.LocalKey);

            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                SendTimeout = SendTimeoutMs,
                ReceiveTimeout = HandshakeTimeoutMs
            };

            Interlocked.Exchange(ref _socket, sock);
            try
            {
                _cts.Token.ThrowIfCancellationRequested();
                var connectTask = sock.ConnectAsync(_settings.Host, _settings.Port);
                if (!connectTask.Wait(ConnectTimeoutMs, _cts.Token))
                    throw new TimeoutException(Invariant($"Connexion TCP vers {Endpoint} > {ConnectTimeoutMs} ms"));
                _cts.Token.ThrowIfCancellationRequested();
            }
            catch (AggregateException ex) when (ex.InnerException is SocketException)
            {
                throw (SocketException)ex.InnerException;
            }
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
            _stage = "RX handshake 0x04";
            var resp = WaitHandshakePacket(sock, _localKeyBytes, HandshakeTimeoutMs, out int errCode, out string errMsg);
            if (resp == null)
            {
                if (errCode == Tuya35Protocol.ErrKeyVer)
                {
                    Interlocked.Increment(ref _err914);
                    Handle914Lockout(errMsg ?? "Cle locale rejetee par le boitier (914).");
                    return;
                }
                if (errCode == Tuya35Protocol.ErrOffline)
                    throw new TimeoutException(errMsg ?? "Negociation TCP interrompue.");
                Interlocked.Increment(ref _err904);
                FailAndBackoff(904, errMsg ?? "Pas de reponse 0x04 lors de la negociation Tuya 3.5 (904).");
                return;
            }

            if (resp.Command != Tuya35Protocol.CmdSessKeyNegResp || resp.Plaintext.Length != 48 || (resp.ReturnCode.HasValue && resp.ReturnCode.Value != 0))
            {
                Interlocked.Increment(ref _err904);
                FailAndBackoff(904, Invariant($"Reponse handshake inattendue cmd=0x{resp.Command:X2} len={resp.Plaintext.Length} (904)."));
                return;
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
            _finishSeq = _seq;

            // Derivation de la cle de session AES-128-GCM
            _sessionKey = Tuya35Crypto.DeriveSessionKeyV35(_localKeyBytes, clientNonce, deviceNonce);
            _cts.Token.ThrowIfCancellationRequested();
            Interlocked.Exchange(ref _sessionReadyAt, Environment.TickCount64);
            Interlocked.Increment(ref _sessions);
            _sessionReady = true;
            _stableCommands = 0;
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
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, initPlain, "POWER");

            _powered = true;
        }

        private void Handle914Lockout(string message)
        {
            RecordFault(914, message, true);
            DisableGroupedAfterError();
            CloseSocket();
            Interlocked.Increment(ref _sendErrors);
            _lastError = message;
            _lastDisconnect = message;
            int c = Interlocked.Increment(ref _consecutive914);
            _history.Consecutive914 = c;
            int delay = c >= 3 ? KeyLockoutMs : 5000;
            _history.RetryAt = Environment.TickCount64 + delay;
            Interlocked.Exchange(ref _nextConnectTicks, _history.RetryAt);
            _log("LscTuyaAuthError", Invariant($"code=914 consecutive={c} retryMs={delay}"));
        }

        private void ProcessAndSendFrame(EdgeFrame frame, int dtMs)
        {
            int zones = Math.Clamp(_settings.Segments, 1, 20);
            byte[] targetRgb = MapEdgesToZones(frame, zones, _settings.Clockwise, _settings.StartOffset);
            var groups = _groupFallback ? _preciseGroups : _selectedGroups;
            if (groups != _preciseGroups)
                AverageGroupColors(targetRgb, groups);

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
                if (groups[idx] == null) continue;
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

            // Une seule commande par cycle, unitaire ou groupee: 4 cmd/s maximum.
            var item = SelectZone(candidates);
            var members = groups[item.zoneIndex];
            SendZoneDps61(members, item.r, item.g, item.b, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            // Cache de transmission (pas un ACK). En cas de rejet, tout est invalide.
            foreach (int z in members)
            {
                _lastSentRgb[z * 3] = item.r;
                _lastSentRgb[z * 3 + 1] = item.g;
                _lastSentRgb[z * 3 + 2] = item.b;
                _lastSentValid[z] = true;
                _waitingCycles[z] = 0;
            }
            _roundRobinCursor = (item.zoneIndex + 1) % zones;
            Interlocked.Increment(ref _framesSent);
            int before = _err904;
            DrainIncoming(_socket, _sessionKey);
            if (_sessionReady && _err904 == before && ++_stableCommands >= 16)
            {
                _stableCommands = 0;
                _dynamicMinIntervalMs = Math.Max(TargetIntervalMs, _dynamicMinIntervalMs - 50);
                _lastError = null;
            }
        }

        internal static (int zoneIndex, int delta, byte r, byte g, byte b, int age) SelectZone(
            List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> candidates)
        {
            var best = candidates[0];
            foreach (var c in candidates)
            {
                bool older = (c.age >= 8 || best.age >= 8) && c.age != best.age;
                if (older ? c.age > best.age : c.delta > best.delta) best = c;
            }
            return best;
        }

        private void SendCalibrationPattern()
        {
            int zones = Math.Clamp(_settings.Segments, 1, 20);
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int valPermille = Math.Clamp((int)Math.Round(_settings.Brightness * 1000.0), 150, 1000);

            // Ruban en U: gauche bleu, haut rouge, droite vert.
            int[] sideHues = { 240, 0, 120 };
            var groups = _groupFallback ? _preciseGroups : _selectedGroups;
            for (int z = 0; z < zones; z++)
            {
                if (Environment.TickCount64 >= Interlocked.Read(ref _testColorsUntilTicks)) break;
                int physicalZone = PhysicalZoneIndex(z, zones, _settings.Clockwise, _settings.StartOffset);
                var members = groups[physicalZone];
                if (members == null) continue;
                int side = ThreeSidePosition(z, zones).side;
                string b64 = SegmentBase64(members, sideHues[side], 1000, valPermille);
                var dps = new Dictionary<string, object> { [Tuya35Protocol.DpsSegmented] = b64 };
                byte[] plain = Tuya35Protocol.BuildControlNewPlaintext(dps, nowUnix);
                SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain, Invariant($"CALx{members.Length}"));
                _sessionDps++;
                if (members.Length > 1) _sessionGrouped++;
                Interlocked.Increment(ref _commandsSent);
                int before = _err904;
                DrainIncoming(_socket, _sessionKey);
                if (_err904 != before || !_sessionReady) break;
            }
            _lastSentRgb = null;
            Interlocked.Increment(ref _framesSent);
        }

        private void SendZoneDps61(int[] members, byte r, byte g, byte b, long unixTs)
        {
            var (h, s, v) = Tuya35Protocol.RgbToHsvTuya(r, g, b);
            int sScaled = Math.Clamp((int)Math.Round(s * _settings.Saturation), 0, 1000);
            int vScaled = Math.Clamp((int)Math.Round(v * _settings.Brightness), 0, 1000);

            string b64 = SegmentBase64(members, h, sScaled, vScaled);
            var dps = new Dictionary<string, object>
            {
                [Tuya35Protocol.DpsSegmented] = b64
            };
            byte[] plain = Tuya35Protocol.BuildControlNewPlaintext(dps, unixTs);
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain, Invariant($"DPSx{members.Length}"));
            _sessionDps++;
            if (members.Length > 1) _sessionGrouped++;
            Interlocked.Increment(ref _commandsSent);
        }

        private string SegmentBase64(int[] members, int h, int s, int v)
        {
            if (members.Length == 1) return Tuya35Protocol.BuildSegmentBase64(members[0] + 1, h, s, v);
            var indices = new int[members.Length];
            for (int i = 0; i < members.Length; i++) indices[i] = members[i] + 1;
            _groupSent = true;
            return Convert.ToBase64String(Tuya35Protocol.BuildGroupedSegmentPayloadBytes(indices, h, s, v));
        }

        private void DisableGroupedAfterError()
        {
            if (!_groupSent || _groupFallback) return;
            _groupFallback = true;
            _lastSentRgb = null;
            _smoothRgb = null;
            _stableCommands = 0;
            _log("LscTuyaFallback", "Grouped mode disabled after error; precise mode active.");
        }

        private void SendFrame(byte[] key, uint cmd, ReadOnlySpan<byte> plaintext, string traceLabel = null)
        {
            string label = traceLabel ?? Invariant($"0x{cmd:X2}");
            _stage = "TX " + label;
            if (cmd == Tuya35Protocol.CmdControlNew)
            {
                long delay = _dynamicMinIntervalMs - (Environment.TickCount64 - _lastControlAt);
                if (delay > 0) _cts.Token.WaitHandle.WaitOne((int)delay);
                _cts.Token.ThrowIfCancellationRequested();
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
            _lastTx = label;
            _lastTxAt = Environment.TickCount64;
            if (cmd == Tuya35Protocol.CmdControlNew) _lastControlAt = _lastTxAt;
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
                sock.ReceiveTimeout = (int)Math.Max(1, deadline - Environment.TickCount64);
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
            // Decode already-buffered complete messages before waiting for more
            // socket bytes, including data coalesced with the 0x04 response.
            // A bounded RX turn cannot starve the renderer.
            for (int budget = 32; budget > 0; budget--)
            {
                _cts.Token.ThrowIfCancellationRequested();
                if (Tuya35Protocol.TryDecodeFrameV35(_rxBuf, ref _rxLen, key, out var pkt, out int err,
                    out string detail, out var rejected, _localKeyBytes))
                {
                    if (err == Tuya35Protocol.ErrPayload)
                    {
                        _stage = "RX format";
                        Interlocked.Increment(ref _err904);
                        ThrottleOnProtocolError(904, detail);
                    }
                    else if (err == Tuya35Protocol.ErrKeyVer)
                    {
                        // Only an authenticated, matching, first 0x05 success ACK
                        // within the short negotiation window is benign. No invalid
                        // ciphertext is accepted as application data.
                        long now = Environment.TickCount64;
                        if (!_lateFinishSeen && rejected?.LocalFinishAck == true &&
                            rejected.Sequence == _finishSeq && now - _sessionReadyAt <= LateFinishWindowMs)
                        {
                            _lateFinishSeen = true;
                            Interlocked.Increment(ref _lateFinishAcks);
                            continue;
                        }
                        _stage = rejected == null ? "RX GCM" :
                            Invariant($"RX GCM cmd?0x{rejected.Command:X2}");
                        Interlocked.Increment(ref _err914);
                        _dynamicMinIntervalMs = Math.Max(500, _dynamicMinIntervalMs);
                        _stableCommands = 0;
                        Handle914Lockout(detail ?? "Session Tuya 3.5 desynchronisee (914).");
                        return;
                    }
                    else if (pkt != null)
                    {
                        _sessionRx++;
                        _lastRx = Invariant($"0x{pkt.Command:X2}");
                        _lastRxAt = Environment.TickCount64;
                        _stage = "RX " + _lastRx;
                        if (pkt.Command == Tuya35Protocol.CmdHeartbeat) _sessionHeartbeatRx++;
                        if (pkt.ReturnCode is uint rc && rc != 0)
                        {
                            Interlocked.Increment(ref _err904);
                            ThrottleOnProtocolError(904, Invariant($"Code retour boitier non nul ({rc})."));
                        }
                    }
                    continue;
                }
                _stage = "RX TCP";
                if (!sock.Poll(0, SelectMode.SelectRead)) break;
                if (_rxLen >= _rxBuf.Length) _rxLen = 0;
                int n = sock.Receive(_rxBuf, _rxLen, _rxBuf.Length - _rxLen, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                _rxLen += n;
            }
        }

        private void ThrottleOnProtocolError(int code, string detail)
        {
            RecordFault(code, detail ?? "charge utile refusee", false);
            DisableGroupedAfterError();
            _dynamicMinIntervalMs = Math.Min(2000, Math.Max(500, _dynamicMinIntervalMs * 2));
            _stableCommands = 0;
            _lastSentRgb = null;
            _lastError = Invariant($"Erreur {code}: {detail ?? "charge utile refusee"} (cadence ajustee)");
            _log("LscTuyaThrottle", Invariant($"code={code} intervalMs={_dynamicMinIntervalMs}"));
        }

        // Position along a 16:9 U: bottom-left -> top-left -> top-right -> bottom-right.
        // Screen sampling order is top/right/bottom/left. Bottom samples are intentionally excluded.
        // Representative indexed by physical zone. Non-representatives are null.
        // 3 = one group per side; 6 = two per side; 0 = exact, single-zone.
        internal static int[][] BuildZoneGroups(int zones, bool clockwise, int startOffset, int mode)
        {
            var byRep = new int[zones][];
            if (mode == 0)
            {
                for (int z = 0; z < zones; z++) byRep[z] = new[] { z };
                return byRep;
            }
            var buckets = new List<int>[mode];
            for (int i = 0; i < mode; i++) buckets[i] = new List<int>();
            for (int z = 0; z < zones; z++)
            {
                var (side, fraction) = ThreeSidePosition(z, zones);
                int bucket = mode == 3 ? side : side * 2 + (fraction >= 0.5 ? 1 : 0);
                buckets[bucket].Add(PhysicalZoneIndex(z, zones, clockwise, startOffset));
            }
            foreach (var b in buckets)
                if (b.Count != 0) byRep[b[0]] = b.ToArray();
            return byRep;
        }

        internal static void AverageGroupColors(byte[] rgb, int[][] groups)
        {
            foreach (var g in groups)
            {
                if (g == null || g.Length == 1) continue;
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    foreach (int z in g) sum += rgb[z * 3 + c];
                    byte avg = (byte)((sum + g.Length / 2) / g.Length);
                    foreach (int z in g) rgb[z * 3 + c] = avg;
                }
            }
        }

        internal static (int side, double fraction) ThreeSidePosition(int index, int zones)
        {
            double pos = (index + 0.5) * 34.0 / zones; // 9 + 16 + 9
            if (pos < 9) return (0, pos / 9);
            if (pos < 25) return (1, (pos - 9) / 16);
            return (2, (pos - 25) / 9);
        }

        internal static int PhysicalZoneIndex(int index, int zones, bool clockwise, int startOffset)
        {
            int logical = clockwise ? index : zones - 1 - index;
            return ((logical + startOffset) % zones + zones) % zones;
        }

        internal static byte[] MapEdgesToZones(EdgeFrame frame, int zones, bool clockwise, int startOffset)
        {
            var mapped = new byte[zones * 3];
            for (int z = 0; z < zones; z++)
            {
                var (side, fraction) = ThreeSidePosition(z, zones);
                int count = side == 1 ? frame.H : frame.V;
                int offset = side == 0 ? frame.LeftOffset : side == 1 ? frame.TopOffset : frame.RightOffset;
                double sample = Math.Clamp(fraction * count - 0.5, 0.0, count - 1.0);
                int lo = (int)Math.Floor(sample), hi = Math.Min(lo + 1, count - 1);
                double t = sample - lo;
                int dst = PhysicalZoneIndex(z, zones, clockwise, startOffset) * 3;
                for (int c = 0; c < 3; c++)
                    mapped[dst + c] = (byte)Math.Round(frame.Rgb[offset + lo * 3 + c] * (1 - t) + frame.Rgb[offset + hi * 3 + c] * t);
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

        private void RecordFault(int code, string reason, bool disconnect)
        {
            long now = Environment.TickCount64;
            // Only metadata, never keys, nonce, decrypted data, IP or payload.
            long seconds = _sessionReady ? Math.Max(0, now - _sessionReadyAt) / 1000 : 0;
            string detail = reason ?? "erreur";
            if (detail.Length > 100) detail = detail.Substring(0, 100);
            // Do not export exception text containing host/config details in the first-fault report.
            if (!_sessionReady) detail = "negociation/connexion";
            string txAge = _lastTxAt == 0 ? "-" : Invariant($"{now - _lastTxAt}ms");
            string rxAge = _lastRxAt == 0 ? "-" : Invariant($"{now - _lastRxAt}ms");
            string snapshot = Invariant($"{code} {_stage} / {seconds}s / DPS {_sessionDps} (grp {_sessionGrouped}) / HB {_sessionHeartbeatTx}/{_sessionHeartbeatRx} / RX {_sessionRx} / TX {_lastTx} {txAge} / RX {_lastRx} {rxAge}");
            if (_history.FirstFault == null)
            {
                _history.FirstFault = snapshot;
                _firstFault = snapshot;
            }
            // Keep the first established-session break separate from the first error.
            // A failed attempt at re-negotiation must not overwrite the original break.
            if (disconnect && _sessionReady && _history.FirstBreak == null)
            {
                _history.FirstBreak = snapshot;
                _firstBreak = snapshot;
            }
            if (disconnect) _history.LastDisconnect = reason;
            _log("LscTuyaTrace", snapshot + " / " + detail);
        }

        private void FailAndBackoff(int code, string reason)
        {
            RecordFault(code, reason, true);
            DisableGroupedAfterError();
            CloseSocket();
            _stableCommands = 0;
            _dynamicMinIntervalMs = Math.Min(2000, Math.Max(500, _dynamicMinIntervalMs * 2));
            Interlocked.Increment(ref _sendErrors);
            _lastError = reason;
            _lastDisconnect = reason;
            int wait = _backoffMs;
            _history.RetryAt = Environment.TickCount64 + wait;
            Interlocked.Exchange(ref _nextConnectTicks, _history.RetryAt);
            _backoffMs = Math.Min(_backoffMs * 2, MaxBackoffMs);
            _history.BackoffMs = _backoffMs;
            _log("LscTuyaDisconnected", Invariant($"code={code} retryMs={wait}"));
        }

        private void CloseSocket()
        {
            _connected = false;
            _sessionReady = false;
            long start = Interlocked.Exchange(ref _sessionReadyAt, 0);
            if (start != 0)
                Interlocked.Exchange(ref _longestSessionMs, Math.Max(Interlocked.Read(ref _longestSessionMs), Environment.TickCount64 - start));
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