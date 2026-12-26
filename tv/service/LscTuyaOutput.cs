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
        private const int ActiveHeartbeatIntervalMs = 15000;
        private const int AuthProbeMinIntervalMs = 5000;
        private const int LateFinishWindowMs = 2000;
        private const int HeartbeatReplyTimeoutMs = 4000;
        private const int HandoverQuietMs = 1000;
        // Only one LSC writer (including a connecting worker) may own a TCP session.
        // Old workers are cancelled before Service_App starts their replacements.
        private static readonly SemaphoreSlim SessionOwner = new SemaphoreSlim(1, 1);
        private static long _lastOwnerReleaseAt;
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

        // Capture timestamp travels atomically with the one-slot mailbox.
        private sealed class CapturedFrame
        {
            public readonly EdgeFrame Frame;
            public readonly long At;
            public CapturedFrame(EdgeFrame frame, long at) { Frame = frame; At = at; }
        }
        private CapturedFrame _pendingFrame;
        private long _lastCaptureAt = -1;
        private long _staleFrames;
        private long _sessions;
        private const int MaxFrameAgeMs = 2000;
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
        private byte[] _previousTargetRgb;

        private volatile bool _connected;
        private volatile bool _sessionReady;
        private volatile string _lastError;
        private long _nextConnectTicks;
        private int _backoffMs = 1000;
        private int _consecutive914;
        private readonly AdaptivePacing _pacing;
        private readonly int[][] _preciseGroups;
        private readonly int[][] _selectedGroups;
        private volatile bool _groupFallback;
        private volatile string _groupFallbackReason;
        private volatile bool _sessionVerified;
        private volatile bool _authSuspect;
        private int _sessionAuthErrors;
        private int _handshakeAuthErrors;
        private int _authRecoveries;
        private int _lateFinishAcks;
        private bool _lateFinishSeen;
        private long _lastAuthProbeAt;
        private readonly SessionAuthGuard _authGuard = new SessionAuthGuard();
        private readonly GroupAuthGuard _groupAuthGuard = new GroupAuthGuard();
        private bool _groupSent;
        private int[] _waitingCycles;
        private long _sessionReadyAt;
        private bool _heartbeatReplyObserved;
        private bool _heartbeatOutstanding;
        private long _heartbeatSentAt;
        private long _lastAuthenticatedRxAt;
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
            _pacing = new AdaptivePacing(TargetIntervalMs);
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

            long now = Environment.TickCount64;
            Interlocked.Exchange(ref _lastCaptureAt, now);
            var overwritten = Interlocked.Exchange(ref _pendingFrame, new CapturedFrame(frame, now));
            if (overwritten != null)
                Interlocked.Increment(ref _framesDropped);
            Signal();
        }

        public void TriggerTestConnection()
        {
            Interlocked.Exchange(ref _pendingTestConn, 1);
            // The worker owns deadlines. Repeated UI requests must not bypass backoff.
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
            w.WriteNumber("sessionAuthErrors", Volatile.Read(ref _sessionAuthErrors));
            w.WriteNumber("handshakeAuthErrors", Volatile.Read(ref _handshakeAuthErrors));
            w.WriteNumber("authRecoveries", Volatile.Read(ref _authRecoveries));
            w.WriteNumber("lateFinishAcks", Volatile.Read(ref _lateFinishAcks));
            w.WriteBoolean("sessionVerified", _sessionVerified);
            w.WriteBoolean("authSuspect", _authSuspect);
            w.WriteBoolean("preciseFallback", _groupFallback);
            w.WriteNumber("controlIntervalMs", _pacing.IntervalMs);
            w.WriteNumber("sessions", Interlocked.Read(ref _sessions));
            w.WriteNumber("staleFrames", Interlocked.Read(ref _staleFrames));
            long captureAt = Interlocked.Read(ref _lastCaptureAt);
            if (captureAt >= 0) w.WriteNumber("captureAgeMs", Math.Max(0, Environment.TickCount64 - captureAt));
            w.WriteBoolean("autoActivate", _settings.AutoActivate);
            w.WriteString("lastError", _groupFallback ? "Repli Precis (" + (_groupFallbackReason ?? "securite") + "). " + (_lastError ?? "") : _lastError);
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
                    // A connection check on an established session uses its existing heartbeat.
                    // It must not tear down the healthy socket or reset authentication lockout.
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
                    if (!_authSuspect && now - _sessionReadyAt >= 30000) _backoffMs = 1000;
                    if (_authGuard.Expired(now))
                    {
                        RecoverAuthSession("Pas de reponse authentifiee apres une erreur 914.");
                        continue;
                    }
                    // One read-only, encrypted query to check the session after a
                    // bad frame. A valid reply, even an unsupported-command reply,
                    // proves the current session key works; no plaintext is trusted.
                    if (_authGuard.Pending && !_authGuard.Probed &&
                        now - _lastAuthProbeAt >= AuthProbeMinIntervalMs)
                    {
                        SendFrame(_sessionKey, Tuya35Protocol.CmdDpQueryNew, ReadOnlySpan<byte>.Empty);
                        _authGuard.MarkProbed();
                        _lastAuthProbeAt = Environment.TickCount64;
                    }
                    // Only require a heartbeat reply once this controller has demonstrated
                    // that it sends one; some Tuya variants intentionally omit acknowledgements.
                    if (_heartbeatOutstanding && now - _heartbeatSentAt >= HeartbeatReplyTimeoutMs)
                    {
                        _heartbeatOutstanding = false;
                        if (!_authSuspect && _heartbeatReplyObserved && _lastAuthenticatedRxAt < _heartbeatSentAt)
                            throw new TimeoutException("Session silencieuse apres heartbeat (905).");
                    }
                    if (!_authSuspect && !_heartbeatOutstanding &&
                        (testRequested || HeartbeatDue(now, lastHeartbeatAt, _lastControlAt)))
                    {
                        SendFrame(_sessionKey, Tuya35Protocol.CmdHeartbeat, ReadOnlySpan<byte>.Empty);
                        _heartbeatSentAt = Environment.TickCount64;
                        _heartbeatOutstanding = true;
                        lastHeartbeatAt = _heartbeatSentAt;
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
                    if (now - _lastControlAt < _pacing.IntervalMs) continue;
                    var pending = Volatile.Read(ref _pendingFrame);
                    if (pending == null) continue;
                    if (!IsFresh(pending.At, now))
                    {
                        if (Interlocked.CompareExchange(ref _pendingFrame, null, pending) == pending)
                            Interlocked.Increment(ref _staleFrames);
                        continue;
                    }
                    // Power is paced too: keep the mailbox live for the next eligible
                    // cycle instead of holding a frame while waiting to send.
                    if (!_powered) { EnsurePower(); continue; }
                    pending = Interlocked.Exchange(ref _pendingFrame, null);
                    if (pending == null) continue;
                    if (!IsFresh(pending.At, Environment.TickCount64))
                    {
                        Interlocked.Increment(ref _staleFrames);
                        continue;
                    }
                    ProcessAndSendFrame(pending.Frame, lastCycleAt == 0 ? 140 : (int)Math.Min(elapsed, 1000));
                    lastCycleAt = Environment.TickCount64;
                }
                catch (SocketException sex)
                {
                    if (token.IsCancellationRequested) break;
                    Interlocked.Increment(ref _err905);
                    if (_authSuspect) RecoverAuthSession("914 suivie d'une fermeture TCP.");
                    else FailAndBackoff(905, $"Erreur reseau TCP (905): {sex.SocketErrorCode}");
                }
                catch (TimeoutException tex)
                {
                    if (token.IsCancellationRequested) break;
                    Interlocked.Increment(ref _err905);
                    if (_authSuspect) RecoverAuthSession("914 suivie d'un delai TCP expire.");
                    else FailAndBackoff(905, $"Delai expire (905): {tex.Message}");
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested) break;
                    FailAndBackoff(0, ex.Message);
                }
            }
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

            // Publish the connecting socket before waiting so cancellation closes it as well.
            // No later assignment may resurrect a socket from an already stopped worker.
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
            _groupSent = false;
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
                if (errCode == Tuya35Protocol.ErrOffline)
                    throw new TimeoutException(errMsg ?? "Negociation Tuya sans reponse (905).");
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
            _cts.Token.ThrowIfCancellationRequested();
            _heartbeatOutstanding = false;
            _lastAuthenticatedRxAt = 0;
            _authGuard.Reset();
            _authSuspect = false;
            _sessionVerified = false;
            _lateFinishSeen = false;
            _lastAuthProbeAt = Environment.TickCount64 - AuthProbeMinIntervalMs;
            _pacing.SessionStarted(Environment.TickCount64);
            Interlocked.Increment(ref _sessions);
            _sessionReady = true;
            _sessionReadyAt = Environment.TickCount64;
            Volatile.Write(ref _consecutive914, 0);
            _lastSentRgb = null;
            _smoothRgb = null;
            _previousTargetRgb = null;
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
            Interlocked.Increment(ref _handshakeAuthErrors);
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
                bool sceneCut = Math.Abs(avgLuma - _lastAvgLuma) > 51
                    || IsChromaticCut(_previousTargetRgb, targetRgb);
                _lastAvgLuma = avgLuma;

                int tau = sceneCut ? Math.Min(40, _settings.SmoothingMs) : _settings.SmoothingMs;
                double alpha = tau <= 0 ? 1.0 : (1.0 - Math.Exp(-dtMs / (double)tau));
                for (int i = 0; i < targetRgb.Length; i++)
                    _smoothRgb[i] += (targetRgb[i] - _smoothRgb[i]) * alpha;
            }

            _previousTargetRgb = targetRgb;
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
            DrainIncoming(_socket, _sessionKey);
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
                SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain);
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
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain);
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

        private void DisableGroupedAfterError(string reason = "commande groupee refusee")
        {
            if (!_groupSent || _groupFallback) return;
            _groupFallbackReason = reason;
            _groupFallback = true;
            _lastSentRgb = null;
            _smoothRgb = null;
            _previousTargetRgb = null;
            _log("LscTuyaFallback", "Grouped mode disabled after error; precise mode active.");
        }

        private void SendFrame(byte[] key, uint cmd, ReadOnlySpan<byte> plaintext)
        {
            if (cmd == Tuya35Protocol.CmdControlNew)
            {
                long delay = _pacing.IntervalMs - (Environment.TickCount64 - _lastControlAt);
                if (delay > 0) _cts.Token.WaitHandle.WaitOne((int)delay);
                _cts.Token.ThrowIfCancellationRequested();
            }
            var sock = _socket ?? throw new SocketException((int)SocketError.NotConnected);
            uint seq = ++_seq;
            byte[] frame = Tuya35Protocol.EncodeFrameV35(key, seq, cmd, plaintext);
            int sent = 0;
            long writeStarted = Environment.TickCount64;
            while (sent < frame.Length)
            {
                int n = sock.Send(frame, sent, frame.Length - sent, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                sent += n;
            }
            if (cmd == Tuya35Protocol.CmdControlNew)
            {
                _lastControlAt = Environment.TickCount64;
                int before = _pacing.IntervalMs;
                _pacing.ControlWritten(_lastControlAt, _lastControlAt - writeStarted);
                if (_pacing.IntervalMs != before)
                {
                    if (_pacing.IntervalMs < before && !_authSuspect) _lastError = null;
                    _log("LscTuyaAdaptive", Invariant($"intervalMs={_pacing.IntervalMs} writeMs={_lastControlAt - writeStarted}"));
                }
            }
        }

        private Tuya35Protocol.DecodedPacket WaitHandshakePacket(Socket sock, byte[] key, int timeoutMs, out int errCode, out string errDetail)
        {
            errCode = Tuya35Protocol.ErrOffline;
            errDetail = "Delai de reponse handshake 0x04 depasse (905).";
            long deadline = Environment.TickCount64 + timeoutMs;
            int unexpected = 0;
            bool failedAuth = false;
            while (Environment.TickCount64 < deadline && unexpected < 8)
            {
                if (Tuya35Protocol.TryDecodeFrameV35(_rxBuf, ref _rxLen, key, out var pkt,
                    out int err, out string detail, out var reject, null))
                {
                    if (pkt != null && pkt.Command == Tuya35Protocol.CmdSessKeyNegResp)
                    {
                        errCode = Tuya35Protocol.ErrNone;
                        errDetail = null;
                        return pkt;
                    }
                    // Only an unauthenticated response identified as 0x04 is
                    // evidence to classify a failed negotiation as 914.
                    if (err == Tuya35Protocol.ErrKeyVer && reject?.Command == Tuya35Protocol.CmdSessKeyNegResp)
                    {
                        failedAuth = true;
                        errCode = err;
                        errDetail = detail;
                    }
                    else if (!failedAuth && err == Tuya35Protocol.ErrPayload)
                    {
                        errCode = err;
                        errDetail = detail;
                    }
                    unexpected++;
                    continue;
                }

                if (_rxLen >= _rxBuf.Length) _rxLen = 0;
                _cts.Token.ThrowIfCancellationRequested();
                int remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
                sock.ReceiveTimeout = remaining;
                int n;
                try { n = sock.Receive(_rxBuf, _rxLen, _rxBuf.Length - _rxLen, SocketFlags.None); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut ||
                                                ex.SocketErrorCode == SocketError.WouldBlock)
                { break; }
                if (n <= 0) break;
                _rxLen += n;
            }
            return null;
        }

        private void DrainIncoming(Socket sock, byte[] key)
        {
            if (sock == null || key == null) return;
            // Decode pending complete messages even when no new socket bytes arrive.
            // Bound each RX turn so noisy input cannot starve the frame writer.
            for (int budget = 32; budget > 0; budget--)
            {
                _cts.Token.ThrowIfCancellationRequested();
                if (Tuya35Protocol.TryDecodeFrameV35(_rxBuf, ref _rxLen, key, out var pkt, out int err, out string detail,
                    out var rejected, _localKeyBytes))
                {
                    if (err == Tuya35Protocol.ErrPayload)
                    {
                        Interlocked.Increment(ref _err904);
                        // Malformed RX does not prove that the grouped LED command is unsupported.
                        ThrottleOnProtocolError(904, detail, false);
                    }
                    else if (err == Tuya35Protocol.ErrKeyVer)
                    {
                        long now = Environment.TickCount64;
                        // Some variants may send their final negotiation ACK using
                        // the local key. It is authenticated locally, but never
                        // accepted as a session packet or a proof of liveness.
                        if (!_lateFinishSeen && rejected?.LocalFinishAck == true &&
                            now - _sessionReadyAt <= LateFinishWindowMs)
                        {
                            _lateFinishSeen = true;
                            Interlocked.Increment(ref _lateFinishAcks);
                            _log("LscTuyaLateFinish", "ACK 0x05 cle locale ignore; session inchangee.");
                            continue;
                        }
                        Interlocked.Increment(ref _err914);
                        Interlocked.Increment(ref _sessionAuthErrors);
                        _authSuspect = true;
                        _lastError = "914 : verification de la session en cours.";
                        string tag = rejected == null ? "unknown" :
                            Invariant($"cmd=0x{rejected.Command:X2} localAuth={rejected.LocalKeyAuthenticated}");
                        _log("LscTuyaSessionAuth", Invariant($"{tag} (entete non fiable si localAuth=false)"));
                        if (_authGuard.Reject(now))
                        {
                            RecoverAuthSession("914 : trois trames invalides consecutives.");
                            return;
                        }
                        // Isolated invalid ciphertext is discarded; do not close a
                        // healthy session before a bounded cryptographic check.
                        continue;
                    }
                    else if (pkt != null)
                    {
                        _lastAuthenticatedRxAt = Environment.TickCount64;
                        _sessionVerified = true;
                        if (_authGuard.Pending)
                        {
                            _authGuard.Reset();
                            _authSuspect = false;
                            _lastError = null;
                            _log("LscTuyaSessionVerified", "Session confirmee; aucune reconnexion requise.");
                        }
                        if (pkt.Command == Tuya35Protocol.CmdHeartbeat && (!pkt.ReturnCode.HasValue || pkt.ReturnCode.Value == 0))
                        {
                            _heartbeatReplyObserved = true;
                            _heartbeatOutstanding = false;
                        }
                        if (pkt.ReturnCode is uint rc && rc != 0)
                        {
                            Interlocked.Increment(ref _err904);
                            // A rejected read-only verification query still authenticates
                            // the session. It cannot prove a rendering command failed.
                            if (pkt.Command == Tuya35Protocol.CmdControlNew)
                                ThrottleOnProtocolError(904, Invariant($"Code retour boitier non nul ({rc})."), true);
                            else _log("LscTuyaReply", Invariant($"cmd=0x{pkt.Command:X2} code={rc}"));
                        }
                    }
                    continue;
                }
                if (!sock.Poll(0, SelectMode.SelectRead)) break;
                if (_rxLen >= _rxBuf.Length) _rxLen = 0;
                int n = sock.Receive(_rxBuf, _rxLen, _rxBuf.Length - _rxLen, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                _rxLen += n;
            }
        }

        private void ThrottleOnProtocolError(int code, string detail, bool rejectGroup)
        {
            if (rejectGroup) DisableGroupedAfterError();
            _pacing.Pressure(Environment.TickCount64);
            _lastSentRgb = null;
            _lastError = Invariant($"Erreur {code}: {detail ?? "charge utile refusee"} (cadence ajustee)");
            _log("LscTuyaThrottle", Invariant($"code={code} intervalMs={_pacing.IntervalMs}"));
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

        internal static bool IsFresh(long capturedAt, long now) =>
            capturedAt <= now && now - capturedAt <= MaxFrameAgeMs;

        // Whole-scene chromatic cuts can have almost identical average luma.
        // Require strong RGB variation in a majority of zones, not one local flash.
        internal static bool IsChromaticCut(byte[] previous, byte[] current)
        {
            if (previous == null || current == null || previous.Length != current.Length || current.Length < 3)
                return false;
            int changed = 0;
            int zones = current.Length / 3;
            for (int i = 0; i < zones * 3; i += 3)
            {
                int delta = Math.Max(Math.Abs(current[i] - previous[i]),
                    Math.Max(Math.Abs(current[i + 1] - previous[i + 1]), Math.Abs(current[i + 2] - previous[i + 2])));
                if (delta >= 96) changed++;
            }
            return changed * 2 > zones;
        }

        // A successful local write is NOT an acknowledgement from the LEDs.
        // Decisions are bounded by the previous 4 commands/s safety ceiling.
        internal sealed class AdaptivePacing
        {
            private readonly int _target;
            private int _interval;
            private long _stableSince;
            private int _writes;
            private int _slowWrites;
            public int IntervalMs => Volatile.Read(ref _interval);

            public AdaptivePacing(int target)
            {
                _target = Math.Clamp(target, SafeControlIntervalMs, 2000);
                _interval = _target;
            }

            public void SessionStarted(long now)
            {
                _stableSince = now;
                _writes = 0;
                _slowWrites = 0;
            }

            public void Pressure(long now)
            {
                Volatile.Write(ref _interval, Math.Min(2000, Math.Max(500, IntervalMs * 2)));
                SessionStarted(now);
            }

            public void ControlWritten(long now, long writeMs)
            {
                if (writeMs >= 100)
                {
                    _writes = 0;
                    _stableSince = now;
                    if (++_slowWrites >= 2 || writeMs >= 250) Pressure(now);
                    return;
                }
                _slowWrites = 0;
                if (_writes < 16) _writes++;
                if (_writes >= 16 && now - _stableSince >= 10000)
                {
                    Volatile.Write(ref _interval, Math.Max(_target, IntervalMs - 100));
                    SessionStarted(now);
                }
            }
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

        // Heartbeat when idle; while controls already flow, reduce extra traffic.
        internal static bool HeartbeatDue(long now, long lastHeartbeatAt, long lastControlAt)
        {
            bool active = now - lastControlAt < HeartbeatIntervalMs;
            return now - lastHeartbeatAt >= (active ? ActiveHeartbeatIntervalMs : HeartbeatIntervalMs);
        }

        internal sealed class SessionAuthGuard
        {
            private int _consecutive;
            private long _firstAt;
            public bool Pending => _consecutive > 0;
            public bool Probed { get; private set; }

            public bool Reject(long now)
            {
                if (!Pending) _firstAt = now;
                return ++_consecutive >= 3;
            }

            public bool Expired(long now) => Pending && now - _firstAt >= 4000;
            public void MarkProbed() => Probed = true;
            public void Reset() { _consecutive = 0; _firstAt = 0; Probed = false; }
        }

        internal sealed class GroupAuthGuard
        {
            private int _failures;
            private long _lastFailure;
            public bool SessionFailed(long now, bool sentGrouped)
            {
                if (!sentGrouped) return false;
                if (_failures == 0 || now - _lastFailure > 600000) _failures = 0;
                _lastFailure = now;
                return ++_failures >= 2;
            }
        }

        private void RecoverAuthSession(string reason)
        {
            Interlocked.Increment(ref _authRecoveries);
            // After repeated 914-driven reconnects following grouped writes, use
            // the individually addressed DPS61 format validated on this device.
            // Network outages alone never change the mode.
            if (!_groupFallback && _groupAuthGuard.SessionFailed(Environment.TickCount64, _groupSent))
            {
                DisableGroupedAfterError("914 repetee apres envois groupes");
                _backoffMs = 1000;
            }
            FailAndBackoff(914, reason);
        }

        private void FailAndBackoff(int code, string reason)
        {
            // A transport failure does not invalidate the selected color mode.
            CloseSocket();
            // Keep the learned slowdown across re-negotiation.
            // Authentication failures are not evidence of congestion. Do not
            // ratchet the rendering rate down on every cryptographic recovery.
            if (code != 914) _pacing.Pressure(Environment.TickCount64);
            Interlocked.Increment(ref _sendErrors);
            _lastError = reason;
            int wait = _backoffMs;
            Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + wait);
            _backoffMs = Math.Min(_backoffMs * 2, MaxBackoffMs);
            _log("LscTuyaDisconnected", Invariant($"code={code} retryMs={wait} intervalMs={_pacing.IntervalMs}"));
        }

        private void CloseSocket()
        {
            _connected = false;
            _sessionReady = false;
            _sessionVerified = false;
            _authSuspect = false;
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