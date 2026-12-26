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
        private const int MaxBackoffMs = 15000;
        private const int KeyLockoutMs = 60000; // pause de securite apres 3 erreurs 914 consecutives
        private const int SafeControlIntervalMs = 250; // normal: 4 commandes TCP/s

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
        private int _testPattern; // 0 RGB, 1..3 white side, 4 white all
        private int _transportFloorMs;
        private long _lastLiveLossAt;
        private int _slowReplies;
        private uint _heartbeatSequence;
        private bool _heartbeatPending;
        private bool _heartbeatConfirmed;
        private int _missedHeartbeats;

        private double[] _smoothRgb;
        private byte[] _lastSentRgb;
        private bool[] _lastSentValid;
        private long _lastControlAt;
        private long _calibrationSentFor;
        private long _lastCaptureOfferAt;
        private long _resumeAfterCalibrationAt;
        private int _blankAfterCalibrationRemaining;
        private long[] _lastSentAt;
        private bool _powered;
        private int _stopping;
        private int _roundRobinCursor;
        private byte _lastAvgLuma;

        private volatile bool _connected;
        private volatile bool _sessionReady;
        private volatile string _lastError;
        private string _ioPhase = "Connexion TCP";
        private long _nextConnectTicks;
        private int _backoffMs = 1000;
        private int _consecutive914;
        private long _transportCooldownUntil;
        private int _transportFailureStreak;
        private readonly int[] _sideByPhysicalZone;
        private int _dynamicMinIntervalMs;
        private int _stableCommands;
        private long _lastThrottleAt;
        private long _lastDpsAt;
        private long _actualIntervalMs = -1;
        private long _writeMs = -1;
        private long _frameAgeMs = -1;
        private long _replyMs = -1;
        private long _calibrationMs = -1;
        private long _lastDpsStartedAt;
        private uint _lastDpsSequence;
        private readonly int[][] _preciseGroups;
        private readonly int[][] _selectedGroups;
        private volatile bool _groupFallback;
        private bool _groupSent;
        private int[] _waitingCycles;
        private long _sessionReadyAt;
        private int _turboStage;
        private volatile bool _turboBlocked;
        private bool _turboTopBlocked;
        private int _stageReplies;
        private uint _lastConfirmedDpsSequence;
        private long _lastMatchingReplyAt;
        private const int TurboFrameAgeMs = 450;
        private int MaxLiveFrameAgeMs => TurboRequested && !_groupFallback ? TurboFrameAgeMs : 1500;
        private bool TurboPlusRequested => _settings.MaxFps == 8;
        private bool TurboRequested => _settings.MaxFps == 7 || TurboPlusRequested;
        private const long DurableSessionMs = 600000;
        private int TargetIntervalMs => Math.Max(_transportFloorMs, TurboRequested && !_turboBlocked
            ? TurboInterval(_turboStage, TurboPlusRequested) : Math.Max(SafeControlIntervalMs, 500 / Math.Max(1, _settings.MaxFps)));

        // A live-session loss is evidence to reduce offered load, not to switch
        // to 20 individual commands or immediately retry the same high cadence.
        internal static int SlowerTransportFloor(int observedInterval) =>
            observedInterval < 250 ? 250 : observedInterval < 333 ? 333 :
            observedInterval < 400 ? 400 : 500;
        internal static int FasterTransportFloor(int floor) =>
            floor > 400 ? 400 : floor > 333 ? 333 : floor > 250 ? 250 : 0;
        internal static bool TransportAccelerationAllowed(int floor, long sessionAge, long replyAge) =>
            floor == 0 && (sessionAge >= DurableSessionMs || replyAge <= 2000);

        internal static int TurboInterval(int stage, bool plus = false)
            => stage <= 0 ? 250 : stage == 1 ? 200 : !plus ? 167 : stage == 2 ? 182 : stage == 3 ? 167 : 143;
        internal static bool RequiresFeedback(int stage, bool plus) => stage >= 2;
        internal static int AdvanceTurboPlus(int stage, bool eligible, int stable, long quietMs, int confirmedReplies, long replyAgeMs)
        {
            if (!eligible || stable < 12) return stage;
            bool feedback = confirmedReplies >= 8 && replyAgeMs <= 1000;
            if (quietMs < (feedback ? 6000 : 10000)) return stage;
            if (stage == 0) return 1;
            // No-ACK firmware must not exceed 5/s: physical freezes cannot be detected from writes alone.
            if (stage == 1) return stable >= 16 && feedback && quietMs >= 10000 ? 2 : 1;
            if (stage == 2) return confirmedReplies >= 4 && replyAgeMs <= 2000 ? 3 : 2;
            if (stage == 3) return confirmedReplies >= 8 && replyAgeMs <= 1000 ? 4 : 3;
            return stage;
        }
        internal static long CalibrationEnd(long originalDeadline, long completedAt, bool shortHold)
            => shortHold ? Math.Min(originalDeadline, completedAt + 2000) : originalDeadline;
        internal static int AdvanceTurbo(int stage, bool eligible, int stable, long quietMs, int confirmedReplies, long replyAgeMs)
        {
            if (!eligible || stable < 12 || quietMs < 10000) return stage;
            if (stage == 0) return 1;
            return stage == 1 && confirmedReplies >= 4 && replyAgeMs <= 2000 ? 2 : stage;
        }
        internal static bool NeedsRefresh(bool valid, int delta, int threshold, long ageMs, bool groupedTurbo)
            => !valid || delta >= Math.Max(1, threshold) || (groupedTurbo && ageMs >= 4000);

        private void ResetTurboStage()
        {
            _turboStage = 0;
            _stageReplies = 0;
            _slowReplies = 0;
            _lastMatchingReplyAt = 0;
            _lastConfirmedDpsSequence = 0;
            _stableCommands = 0;
            _lastThrottleAt = Environment.TickCount64;
            _dynamicMinIntervalMs = Math.Max(_dynamicMinIntervalMs, RecoveryTarget(_lastThrottleAt));
        }
        private void BlockTurbo()
        {
            if (!TurboRequested) return;
            _turboBlocked = true;
            _turboStage = 0;
        }
        private int RecoveryTarget(long now) => now < _transportCooldownUntil ? Math.Max(500, TargetIntervalMs) : TargetIntervalMs;

        // A single transport loss needs a brief recovery, not a minute-long penalty.
        // Repeated losses lengthen the cooldown; normal mode remains 250 ms.
        internal static int TransportCooldownMs(int failures) => failures <= 1 ? 8000 : failures == 2 ? 16000 : 30000;
        internal static int TransportRecoveryInterval(int failures) => failures <= 2 ? 500 : 750;
        private void RegisterTransportFailure(bool recoverable = false, bool connectionAttempt = false)
        {
            // Failed startup attempts are not evidence of overload. Hard protocol
            // or authentication errors retain the old safety latch.
            if (recoverable)
            {
                _transportFloorMs = Math.Max(_transportFloorMs, SlowerTransportFloor(Math.Max(_transportFloorMs, _dynamicMinIntervalMs)));
                _lastLiveLossAt = Environment.TickCount64;
                ResetTurboStage();
            }
            else if (!connectionAttempt) BlockTurbo();
            _transportFailureStreak = Math.Min(3, _transportFailureStreak + 1);
            long now = Environment.TickCount64;
            _transportCooldownUntil = now + TransportCooldownMs(_transportFailureStreak);
            _dynamicMinIntervalMs = Math.Max(TransportRecoveryInterval(_transportFailureStreak), _dynamicMinIntervalMs);
            _lastThrottleAt = now;
            _stableCommands = 0;
        }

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
            _sideByPhysicalZone = new int[zones];
            for (int z = 0; z < zones; z++) _sideByPhysicalZone[PhysicalZoneIndex(z, zones, settings.Clockwise, settings.StartOffset)] = ThreeSidePosition(z, zones).side;
            _preciseGroups = BuildZoneGroups(zones, settings.Clockwise, settings.StartOffset, 0);
            // 5/6/7 are explicit mode selections in the pre-existing maxFps field.
            // Legacy values, including 2 and 4, still mean precise. No config migration.
            int mode = settings.MaxFps == 5 || settings.MaxFps == 7 || settings.MaxFps == 8 ? 3 : settings.MaxFps == 6 ? 6 : 0;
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

            // Capture and FrameArbiter intentionally reuse immutable EdgeFrame objects for
            // unchanged RGB. CreatedAtTicks of that object is not the time of this observation.
            // Stamp the new delivery, share its immutable RGB, and bound only the wait to send.
            frame = new EdgeFrame(frame.H, frame.V, frame.Rgb);
            Interlocked.Exchange(ref _lastCaptureOfferAt, frame.CreatedAtTicks);
            // Single latest-frame slot, reject out-of-order deliveries.
            while (true)
            {
                var previous = Volatile.Read(ref _pendingFrame);
                if (previous != null && previous.CreatedAtTicks > frame.CreatedAtTicks)
                { Interlocked.Increment(ref _framesDropped); return; }
                if (Interlocked.CompareExchange(ref _pendingFrame, frame, previous) != previous) continue;
                if (previous != null) Interlocked.Increment(ref _framesDropped);
                break;
            }
            Signal();
        }

        public void TriggerTestConnection()
        {
            // An explicit connection test cancels any in-progress colour test.
            Interlocked.Exchange(ref _testColorsUntilTicks, 0);
            Interlocked.Exchange(ref _pendingTestConn, 1);
            Interlocked.Exchange(ref _nextConnectTicks, 0);
            Volatile.Write(ref _consecutive914, 0);
            Signal();
        }

        public void TriggerTestColors(int pattern = 0)
        {
            Volatile.Write(ref _testPattern, Math.Clamp(pattern, 0, 4));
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
            int groups = 0;
            foreach (var group in _groupFallback ? _preciseGroups : _selectedGroups)
                if (group != null) groups++;
            w.WriteNumber("effectiveGroups", groups);
            w.WriteNumber("intervalMs", Volatile.Read(ref _dynamicMinIntervalMs));
            WriteMeasurement(w, "actualIntervalMs", Interlocked.Read(ref _actualIntervalMs));
            WriteMeasurement(w, "writeMs", Interlocked.Read(ref _writeMs));
            WriteMeasurement(w, "frameAgeMs", Interlocked.Read(ref _frameAgeMs));
            WriteMeasurement(w, "replyMs", Interlocked.Read(ref _replyMs));
            WriteMeasurement(w, "calibrationMs", Interlocked.Read(ref _calibrationMs));
            string detail = _groupFallback ? "Repli Precise (commande groupee ou connexion en erreur). " + (_lastError ?? "") : _lastError;
            if (_turboBlocked) detail = "Turbo suspendu : protection protocole. " + (detail ?? "");
            if (_transportFloorMs > 0) detail = Invariant($"Protection TCP : {_transportFloorMs} ms min. ") + (detail ?? "");
            long now = Environment.TickCount64;
            if (Interlocked.Read(ref _testColorsUntilTicks) > now)
                detail = "Calibration temporaire. " + (detail ?? "");
            else if (_settings.AutoActivate && now - Interlocked.Read(ref _lastCaptureOfferAt) > 2500)
                detail = "Attente de nouvelles images TV. " + (detail ?? "");
            else if (TurboRequested && !_turboBlocked)
            {
                string mode = TurboPlusRequested ? "Turbo+" : "Turbo";
                detail = Invariant($"{mode} {1000.0 / Math.Max(1, _dynamicMinIntervalMs):0.0} cmd/s max. ") + (detail ?? "");
            }
            w.WriteString("lastError", detail);
            w.WriteEndObject();
        }

        private static void WriteMeasurement(Utf8JsonWriter w, string name, long value)
        {
            if (value < 0) w.WriteNull(name); else w.WriteNumber(name, value);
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
                        _calibrationSentFor = 0;
                        _backoffMs = 1000;
                        // Manual test starts a new session; retain protective latches.
                        ResetTurboStage();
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

                    int pollMs = 25;
                    // If a fresh frame is pending, wake exactly near the next paced
                    // send rather than rounding up to the next 25 ms polling slot.
                    if (TurboRequested && !_turboBlocked && Volatile.Read(ref _pendingFrame) != null)
                        pollMs = (int)Math.Clamp(_dynamicMinIntervalMs - (Environment.TickCount64 - _lastControlAt), 1, 25);
                    WaitHandle.WaitAny(waits, pollMs);
                    if (token.IsCancellationRequested) break;

                    DrainIncoming(_socket, _sessionKey);
                    if (!_sessionReady) continue;

                    long now = Environment.TickCount64;
                    if (now - _sessionReadyAt >= 10000) { _backoffMs = 1000; Volatile.Write(ref _consecutive914, 0); }
                    if (now - _sessionReadyAt >= DurableSessionMs && now - _lastLiveLossAt >= DurableSessionMs)
                    {
                        _transportFailureStreak = 0;
                        if (_transportFloorMs > 0 && !_turboBlocked)
                        {
                            _transportFloorMs = FasterTransportFloor(_transportFloorMs);
                            _lastLiveLossAt = now; // another complete stable window before further increase
                            ResetTurboStage();
                        }
                    }
                    if (now - lastHeartbeatAt >= HeartbeatIntervalMs)
                    {
                        if (TurboRequested && _heartbeatConfirmed && _heartbeatPending && ++_missedHeartbeats >= 2)
                        {
                            // Reconnect only if a previously responsive heartbeat stops replying.
                            _turboTopBlocked = true; RegisterTransportFailure(true); _lastSentRgb = null;
                            CloseSocket(); Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + 1000);
                            _log("LscTuyaRecovery", "Two previously supported heartbeats missed; fresh session.");
                            continue;
                        }
                        SendFrame(_sessionKey, Tuya35Protocol.CmdHeartbeat, ReadOnlySpan<byte>.Empty);
                        lastHeartbeatAt = Environment.TickCount64;
                        now = lastHeartbeatAt;
                    }

                    long testUntil = Interlocked.Read(ref _testColorsUntilTicks);
                    if (testUntil > now)
                    {
                        if (_calibrationSentFor != testUntil)
                        {
                            // Never exceed the already established live cadence; calibration
                            // is capped at 5/s in Plus, normal pacing in every other mode.
                            if (TurboPlusRequested && !_turboBlocked)
                                _dynamicMinIntervalMs = Math.Max(200, _dynamicMinIntervalMs);
                            else ResetTurboStage();
                            EnsurePower();
                            SendCalibrationPattern(testUntil, Volatile.Read(ref _testPattern));
                            bool shortHold = TurboPlusRequested && !_groupFallback && _sessionReady;
                            long end = CalibrationEnd(testUntil, Environment.TickCount64, shortHold);
                            // A concurrent new test or cancellation must not be overwritten.
                            if (Interlocked.CompareExchange(ref _testColorsUntilTicks, end, testUntil) == testUntil)
                                _calibrationSentFor = end;
                            else _calibrationSentFor = testUntil;
                            lastCycleAt = now;
                        }
                        continue;
                    }

                    if (_calibrationSentFor != 0)
                    {
                        // Calibration uses a different image source. Renegotiate once, invalidate
                        // the sent/smoothed cache, and start rendering live frames at 4/s.
                        _calibrationSentFor = 0;
                        _lastSentRgb = null;
                        _smoothRgb = null;
                        _roundRobinCursor = 0;
                        ResetTurboStage();
                        if (_settings.AutoActivate)
                        {
                            _resumeAfterCalibrationAt = now;
                            _blankAfterCalibrationRemaining = 0;
                            foreach (var group in _groupFallback ? _preciseGroups : _selectedGroups)
                                if (group != null) _blankAfterCalibrationRemaining++;
                            CloseSocket();
                            Interlocked.Exchange(ref _nextConnectTicks, 0);
                            _log("LscCalibrationFinished", "Fresh live session after calibration.");
                            continue;
                        }
                    }

                    if (!_settings.AutoActivate) continue;
                    long elapsed = now - lastCycleAt;
                    if (now - _lastControlAt < _dynamicMinIntervalMs) continue;
                    var frame = Interlocked.Exchange(ref _pendingFrame, null);
                    bool blanking = false;
                    if (frame != null && Environment.TickCount64 - frame.CreatedAtTicks > MaxLiveFrameAgeMs)
                    {
                        Interlocked.Increment(ref _framesDropped);
                        frame = null;
                    }
                    if (frame == null)
                    {
                        // Never leave the diagnostic RGB pattern permanently displayed if
                        // capture has stopped. Blank only after calibration, once per zone.
                        if (_blankAfterCalibrationRemaining <= 0 || now - _resumeAfterCalibrationAt < 2500) continue;
                        frame = new EdgeFrame(5, 2, new byte[42]);
                        blanking = true;
                    }
                    else _blankAfterCalibrationRemaining = 0;

                    EnsurePower();
                    // Power-on can wait for pacing; never render an older queued frame if a newer one arrived.
                    var fresh = Interlocked.Exchange(ref _pendingFrame, null);
                    if (fresh != null && Environment.TickCount64 - fresh.CreatedAtTicks <= MaxLiveFrameAgeMs && (blanking || fresh.CreatedAtTicks >= frame.CreatedAtTicks))
                    { frame = fresh; blanking = false; _blankAfterCalibrationRemaining = 0; }
                    if (blanking) _blankAfterCalibrationRemaining--;
                    if (Environment.TickCount64 - frame.CreatedAtTicks > MaxLiveFrameAgeMs) { Interlocked.Increment(ref _framesDropped); continue; }
                    ProcessAndSendFrame(frame, lastCycleAt == 0 ? 140 : (int)Math.Min(elapsed, 1000), !blanking);
                    lastCycleAt = Environment.TickCount64;
                }
                catch (SocketException sex)
                {
                    if (token.IsCancellationRequested) break;
                    Interlocked.Increment(ref _err905);
                    FailAndBackoff(905, $"905 {_ioPhase}: {sex.SocketErrorCode}");
                }
                catch (TimeoutException tex)
                {
                    if (token.IsCancellationRequested) break;
                    Interlocked.Increment(ref _err905);
                    FailAndBackoff(905, $"905 {_ioPhase}: {tex.Message}");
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
            _ioPhase = "Connexion TCP";
            _localKeyBytes = Tuya35Crypto.ParseLocalKey(_settings.LocalKey);

            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                SendTimeout = SendTimeoutMs,
                ReceiveTimeout = HandshakeTimeoutMs
            };

            // Optional TCP keepalive; no assumption that firmware ACKs every DPS.
            try { sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch (SocketException) { }
            catch (NotSupportedException) { }
            // Publish the in-flight socket too: RequestStop can close it before a
            // replacement worker starts, instead of leaving two competing sessions.
            Interlocked.Exchange(ref _socket, sock);
            if (_cts.IsCancellationRequested) { CloseSocket(); return; }
            try
            {
                var connectTask = sock.ConnectAsync(_settings.Host, _settings.Port);
                if (!connectTask.Wait(ConnectTimeoutMs))
                    throw new TimeoutException(Invariant($"Connexion TCP vers {Endpoint} > {ConnectTimeoutMs} ms"));
            }
            catch (AggregateException ex) when (ex.InnerException is SocketException)
            {
                sock.Dispose();
                throw ex.InnerException;
            }
            catch
            {
                sock.Dispose();
                throw;
            }

            if (_cts.IsCancellationRequested) { CloseSocket(); return; }
            _powered = false;
            _connected = true;
            _sessionReady = false;
            _rxLen = 0;
            _seq = 0;

            // Etape 1 : SESS_KEY_NEG_START (0x03) -> 16 octets clientNonce chiffres avec localKey
            _ioPhase = "Negociation Tuya 0x03/0x04";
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
                if (errCode == Tuya35Protocol.ErrOffline) throw new TimeoutException(errMsg ?? "Handshake Tuya timeout");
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
            _ioPhase = "Negociation Tuya 0x05";
            byte[] finishHmac = Tuya35Crypto.HmacSha256(_localKeyBytes, deviceNonce);
            SendFrame(_localKeyBytes, Tuya35Protocol.CmdSessKeyNegFinish, finishHmac);

            // Derivation de la cle de session AES-128-GCM
            _sessionKey = Tuya35Crypto.DeriveSessionKeyV35(_localKeyBytes, clientNonce, deviceNonce);
            _sessionReady = true;
            _ioPhase = "Session active";
            _sessionReadyAt = Environment.TickCount64;
            _lastThrottleAt = _sessionReadyAt;
            _lastDpsAt = 0;
            _lastDpsSequence = 0;
            _heartbeatSequence = 0; _heartbeatPending = false; _heartbeatConfirmed = false; _missedHeartbeats = 0;
            _lastConfirmedDpsSequence = 0;
            _lastMatchingReplyAt = 0;
            _stageReplies = 0;
            _slowReplies = 0;
            Interlocked.Exchange(ref _actualIntervalMs, -1);
            Interlocked.Exchange(ref _replyMs, -1);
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
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, initPlain);

            _powered = true;
        }

        private void Handle914Lockout(string message)
        {
            // An authentication/session error is not proof of an invalid grouped payload.
            RegisterTransportFailure();
            CloseSocket();
            Interlocked.Increment(ref _sendErrors);
            _lastError = message;
            int c = Interlocked.Increment(ref _consecutive914);
            int delay = c >= 3 ? KeyLockoutMs : 5000;
            Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + delay);
            _log("LscTuyaAuthError", Invariant($"code=914 consecutive={c} retryMs={delay}"));
        }

        private void ProcessAndSendFrame(EdgeFrame frame, int dtMs, bool live)
        {
            int zones = Math.Clamp(_settings.Segments, 1, 20);
            var groups = _groupFallback ? _preciseGroups : _selectedGroups;
            bool grouped = groups != _preciseGroups;
            byte[] targetRgb = MapEdgesToZones(frame, zones, _settings.Clockwise, _settings.StartOffset, grouped);
            if (grouped)
                DominantGroupColors(targetRgb, groups);
            for (int z = 0; z < zones; z++)
                targetRgb[z*3+2] = BalancedBlue(targetRgb[z*3],targetRgb[z*3+1],targetRgb[z*3+2],_settings.BlueForSide(_sideByPhysicalZone[z]));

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

                bool fastScene = TurboRequested && !_groupFallback;
                int tau = sceneCut ? Math.Min(fastScene ? 10 : 40, _settings.SmoothingMs) : fastScene ? Math.Min(40, _settings.SmoothingMs) : _settings.SmoothingMs;
                double alpha = tau <= 0 ? 1.0 : (1.0 - Math.Exp(-dtMs / (double)tau));
                for (int i = 0; i < targetRgb.Length; i += 3)
                {
                    double delta = Math.Max(Math.Abs(targetRgb[i] - _smoothRgb[i]), Math.Max(Math.Abs(targetRgb[i+1] - _smoothRgb[i+1]), Math.Abs(targetRgb[i+2] - _smoothRgb[i+2])));
                    // Detect hue changes at similar luminance as well as dark/light scene cuts.
                    double a = delta >= (fastScene ? 32 : 96) ? 1.0 : alpha;
                    for (int c = 0; c < 3; c++) _smoothRgb[i+c] += (targetRgb[i+c] - _smoothRgb[i+c]) * a;
                }
            }

            if (_lastSentRgb == null || _lastSentRgb.Length != zones * 3)
            {
                _lastSentRgb = new byte[zones * 3];
                _lastSentValid = new bool[zones];
                _lastSentAt = new long[zones];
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

                if (NeedsRefresh(_lastSentValid[idx], maxDelta, TurboPlusRequested && !_turboBlocked && !_groupFallback ? Math.Min(6, _settings.ChangeThreshold) : _settings.ChangeThreshold,
                    Environment.TickCount64 - _lastSentAt[idx], TurboRequested && groups != _preciseGroups))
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

            // Une seule commande par cycle, unitaire ou groupee: 4/s normal, Turbo+ 7/s maximum (feedback required).
            var item = SelectZone(candidates, groups != _preciseGroups);
            var members = groups[item.zoneIndex];
            SendZoneDps61(members, item.r, item.g, item.b, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Interlocked.Exchange(ref _frameAgeMs, Math.Max(0, Environment.TickCount64 - frame.CreatedAtTicks));
            // Cache de transmission (pas un ACK). En cas de rejet, tout est invalide.
            foreach (int z in members)
            {
                _lastSentRgb[z * 3] = item.r;
                _lastSentRgb[z * 3 + 1] = item.g;
                _lastSentRgb[z * 3 + 2] = item.b;
                _lastSentValid[z] = true;
                _lastSentAt[z] = Environment.TickCount64;
                _waitingCycles[z] = 0;
            }
            _roundRobinCursor = (item.zoneIndex + 1) % zones;
            Interlocked.Increment(ref _framesSent);
            int before = _err904;
            DrainIncoming(_socket, _sessionKey);
            if (live && _sessionReady && _err904 == before) RecoverCadence();
        }

        // Only progress after multiple successful writes and a quiet period. The old
        // 50 ms / 16 writes rule could take minutes to recover from 2 seconds.
        internal static int RecoveredInterval(int current, int target, int stable, long quietMs)
            => stable >= 4 && quietMs >= 2000 ? Math.Max(target, current / 2) : current;

        internal static bool FeedbackLost(int stage, bool plus, int stable, long lastReply, long now)
            => stable >= 4 && (RequiresFeedback(stage, plus) || (stage == 1 && lastReply != 0)) && now - lastReply > 3000;

        private void RecoverCadence()
        {
            _stableCommands = Math.Min(16, _stableCommands + 1);
            long now = Environment.TickCount64;
            if (TurboPlusRequested && RequiresFeedback(_turboStage, true) && _slowReplies >= 3)
            {
                _turboStage--; _slowReplies = 0; _stageReplies = 0; _stableCommands = 0; _lastThrottleAt = now;
                _dynamicMinIntervalMs = TargetIntervalMs;
                _log("LscTuyaTurbo", "Slow correlated replies; reduce one stage.");
                return;
            }
            // A 6/s session must continue to produce correlated replies. If replies
            // disappear during active writes, reconnect once and keep Turbo at 5/s max.
            if (FeedbackLost(_turboStage, TurboPlusRequested, _stableCommands, _lastMatchingReplyAt, now))
            {
                _turboTopBlocked = true;
                RegisterTransportFailure(true);
                _lastSentRgb = null;
                CloseSocket();
                Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + 1000);
                _log("LscTuyaTurbo", "Accelerated feedback lost; renegotiate, maximum 5/s.");
                return;
            }
            bool eligible = TurboRequested && !_turboBlocked && !_groupFallback && _slowReplies == 0 &&
                now >= _transportCooldownUntil && _dynamicMinIntervalMs == TargetIntervalMs &&
                !(_turboStage == 1 && _turboTopBlocked);
            long replyAge = _lastMatchingReplyAt == 0 ? long.MaxValue : now - _lastMatchingReplyAt;
            eligible &= TransportAccelerationAllowed(_transportFloorMs, now - _sessionReadyAt, replyAge);
            int stage = TurboPlusRequested
                ? AdvanceTurboPlus(_turboStage, eligible, _stableCommands, now - _lastThrottleAt, _stageReplies, replyAge)
                : AdvanceTurbo(_turboStage, eligible, _stableCommands, now - _lastThrottleAt, _stageReplies, replyAge);
            if (stage != _turboStage)
            {
                _turboStage = stage;
                _stageReplies = 0;
                _dynamicMinIntervalMs = TargetIntervalMs;
                _stableCommands = 0;
                _lastThrottleAt = now;
                _log("LscTuyaTurbo", Invariant($"intervalMs={_dynamicMinIntervalMs}"));
                return;
            }
            int next = RecoveredInterval(_dynamicMinIntervalMs, RecoveryTarget(now), _stableCommands, now - _lastThrottleAt);
            if (next != _dynamicMinIntervalMs)
            {
                _dynamicMinIntervalMs = next;
                _lastThrottleAt = now;
                _stableCommands = 0;
                _log("LscTuyaRecovery", Invariant($"intervalMs={next}"));
            }
        }

        internal static (int zoneIndex, int delta, byte r, byte g, byte b, int age) SelectZone(
            List<(int zoneIndex, int delta, byte r, byte g, byte b, int age)> candidates, bool grouped = false)
        {
            var best = candidates[0];
            foreach (var c in candidates)
            {
                int maxWait = grouped ? 3 : 8;
                bool older = (c.age >= maxWait || best.age >= maxWait) && c.age != best.age;
                if (older ? c.age > best.age : c.delta > best.delta) best = c;
            }
            return best;
        }

        internal static byte BalancedBlue(byte r, byte g, byte b, int gain)
        {
            int max = Math.Max(r, Math.Max(g,b));
            if (max == 0 || gain == 100) return b;
            double neutral = Math.Min(r, Math.Min(g,b)) / (double)max;
            return (byte)Math.Clamp((int)Math.Round(b * (1.0 + (gain-100)/100.0 * neutral)),0,255);
        }

        private void SendCalibrationPattern(long deadline, int pattern)
        {
            int zones = Math.Clamp(_settings.Segments, 1, 20);
            long calibrationStart = Environment.TickCount64;
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();


            // Ruban en U: gauche bleu, haut rouge, droite vert.
            int[] sideHues = { 240, 0, 120 };
            var groups = _groupFallback ? _preciseGroups : _selectedGroups;
            for (int z = 0; z < zones; z++)
            {
                if (Environment.TickCount64 >= deadline || Interlocked.Read(ref _testColorsUntilTicks) != deadline) break;
                int physicalZone = PhysicalZoneIndex(z, zones, _settings.Clockwise, _settings.StartOffset);
                var members = groups[physicalZone];
                if (members == null) continue;
                int side = ThreeSidePosition(z, zones).side;
                int h = sideHues[side], s = 1000, v = 1000;
                if (pattern != 0)
                {
                    if (pattern == 4 || pattern == side + 1)
                    {
                        (h,s,v) = Tuya35Protocol.RgbToHsvTuya(255,255,BalancedBlue(255,255,255,_settings.BlueForSide(side)));
                        s = Math.Clamp((int)Math.Round(s * _settings.Saturation),0,1000);
                    }
                    else { h = 0; s = 0; v = 0; }
                }
                string b64 = SegmentBase64(members, h, s, ScaleBrightness(v, _settings.Brightness, _settings.GainForSide(side)));
                var dps = new Dictionary<string, object> { [Tuya35Protocol.DpsSegmented] = b64 };
                byte[] plain = Tuya35Protocol.BuildControlNewPlaintext(dps, nowUnix);
                SendDpsFrame(plain);
                int before = _err904;
                DrainIncoming(_socket, _sessionKey);
                if (_err904 != before || !_sessionReady) break;
            }
            Interlocked.Exchange(ref _calibrationMs, Math.Max(0, Environment.TickCount64 - calibrationStart));
            _lastSentRgb = null;
            Interlocked.Increment(ref _framesSent);
        }

        private void SendZoneDps61(int[] members, byte r, byte g, byte b, long unixTs)
        {
            var (h, s, v) = Tuya35Protocol.RgbToHsvTuya(r, g, b);
            int sScaled = Math.Clamp((int)Math.Round(s * _settings.Saturation), 0, 1000);
            int vScaled = ScaleBrightness(v, _settings.Brightness, _settings.GainForSide(_sideByPhysicalZone[members[0]]));

            string b64 = SegmentBase64(members, h, sScaled, vScaled);
            var dps = new Dictionary<string, object>
            {
                [Tuya35Protocol.DpsSegmented] = b64
            };
            byte[] plain = Tuya35Protocol.BuildControlNewPlaintext(dps, unixTs);
            SendDpsFrame(plain);
        }

        private void SendDpsFrame(byte[] plain)
        {
            SendFrame(_sessionKey, Tuya35Protocol.CmdControlNew, plain, true);
            Interlocked.Increment(ref _commandsSent);
        }

        internal static int ScaleBrightness(int v, double brightness, int gain)
            => Math.Clamp((int)Math.Round(v * brightness * gain / 100.0), 0, 1000);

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

        private void SendFrame(byte[] key, uint cmd, ReadOnlySpan<byte> plaintext, bool dps = false)
        {
            bool paced = cmd == Tuya35Protocol.CmdControlNew || cmd == Tuya35Protocol.CmdHeartbeat;
            if (paced)
            {
                long delay = _dynamicMinIntervalMs - (Environment.TickCount64 - _lastControlAt);
                if (delay > 0) _cts.Token.WaitHandle.WaitOne((int)delay);
                _cts.Token.ThrowIfCancellationRequested();
            }
            if (_sessionReady) _ioPhase = dps ? "Envoi DPS 61" : cmd == Tuya35Protocol.CmdHeartbeat ? "Heartbeat" : "Envoi commande";
            var sock = _socket ?? throw new SocketException((int)SocketError.NotConnected);
            uint seq = ++_seq;
            byte[] frame = Tuya35Protocol.EncodeFrameV35(key, seq, cmd, plaintext);
            long writeStart = Environment.TickCount64;
            int sent = 0;
            while (sent < frame.Length)
            {
                int n = sock.Send(frame, sent, frame.Length - sent, SocketFlags.None);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                sent += n;
            }
            if (paced) _lastControlAt = Environment.TickCount64;
            if (cmd == Tuya35Protocol.CmdHeartbeat) { _heartbeatSequence = seq; _heartbeatPending = true; }
            if (dps)
            {
                long now = Environment.TickCount64;
                if (_lastDpsAt != 0) Interlocked.Exchange(ref _actualIntervalMs, Math.Max(0, now - _lastDpsAt));
                _lastDpsAt = now;
                Interlocked.Exchange(ref _writeMs, Math.Max(0, now - writeStart));
                _lastDpsStartedAt = writeStart;
                _lastDpsSequence = seq;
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
            if (_sessionReady) _ioPhase = "Reception session";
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
                        _dynamicMinIntervalMs = Math.Max(500, _dynamicMinIntervalMs);
                        _stableCommands = 0;
                        Handle914Lockout(detail ?? "Session Tuya 3.5 desynchronisee (914).");
                        // Stop this iteration; do not send on the disposed socket.
                        return;
                    }
                    else if (pkt?.ReturnCode is uint rc && rc != 0)
                    {
                        Interlocked.Increment(ref _err904);
                        ThrottleOnProtocolError(904, Invariant($"Code retour boitier non nul ({rc})."));
                    }
                    else if (pkt != null && pkt.Command == Tuya35Protocol.CmdHeartbeat && _heartbeatPending && pkt.Sequence == _heartbeatSequence)
                    {
                        _heartbeatConfirmed = true; _heartbeatPending = false; _missedHeartbeats = 0;
                    }
                    else if (pkt != null && pkt.Command == Tuya35Protocol.CmdControlNew &&
                        pkt.Sequence == _lastDpsSequence && _lastDpsSequence != 0)
                    {
                        long receivedAt = Environment.TickCount64;
                        long latency = Math.Max(0, receivedAt - _lastDpsStartedAt);
                        Interlocked.Exchange(ref _replyMs, latency);
                        if (pkt.Sequence != _lastConfirmedDpsSequence)
                        {
                            _lastConfirmedDpsSequence = pkt.Sequence;
                            _lastMatchingReplyAt = receivedAt;
                            _slowReplies = latency > Math.Max(80, _dynamicMinIntervalMs * 3 / 4) ? Math.Min(3, _slowReplies+1) : 0;
                            _stageReplies = Math.Min(16, _stageReplies + 1);
                        }
                    }
                }
            }
        }

        private void ThrottleOnProtocolError(int code, string detail)
        {
            BlockTurbo();
            DisableGroupedAfterError();
            _dynamicMinIntervalMs = Math.Min(2000, Math.Max(500, _dynamicMinIntervalMs * 2));
            _stableCommands = 0;
            _lastThrottleAt = Environment.TickCount64;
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

        internal static void DominantGroupColors(byte[] rgb, int[][] groups)
        {
            foreach (var group in groups)
            {
                if (group == null || group.Length <= 1) continue;
                int n = group.Length;
                var hue = new int[n]; var chroma = new int[n]; var value = new int[n];
                int chromaticCount = 0, neutralCount = 0;
                for (int i = 0; i < n; i++)
                {
                    int z = group[i]*3;
                    int r = rgb[z], g = rgb[z+1], b = rgb[z+2];
                    value[i] = Math.Max(r, Math.Max(g,b));
                    chroma[i] = value[i] - Math.Min(r, Math.Min(g,b));
                    hue[i] = Tuya35Protocol.RgbToHsvTuya((byte)r,(byte)g,(byte)b).h;
                    if (chroma[i] >= 24) chromaticCount++; else neutralCount++;
                }
                int chosen = -1, bestScore = -1;
                // A lone colorful pixel must not tint a largely white/black edge.
                if (chromaticCount * 3 >= n)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (chroma[i] < 24) continue;
                        int score = 0, support = 0;
                        for (int j = 0; j < n; j++)
                        {
                            if (chroma[j] < 24) continue;
                            int diff = Math.Abs(hue[i]-hue[j]);
                            if (Math.Min(diff,360-diff) <= 35) { support++; score += 255+chroma[j]; }
                        }
                        if (support * 3 < n) continue;
                        if (score > bestScore || (score == bestScore && chroma[i] > chroma[chosen]))
                        { chosen = i; bestScore = score; }
                    }
                }
                if (chosen < 0)
                {
                    // Neutral edge: select the observed neutral nearest its mean
                    // brightness, avoiding colored fringes and fabricated hues.
                    if (neutralCount > 0)
                    {
                        int sum = 0;
                        for (int i = 0; i < n; i++) if (chroma[i] < 24) sum += value[i];
                        for (int i = 0; i < n; i++) if (chroma[i] < 24 &&
                            (chosen < 0 || Math.Abs(value[i]*neutralCount-sum) < Math.Abs(value[chosen]*neutralCount-sum))) chosen = i;
                    }
                    else { chosen = 0; for (int i = 1; i < n; i++) if (chroma[i] > chroma[chosen]) chosen = i; }
                }
                int src = group[chosen] * 3;
                byte rr = rgb[src], gg = rgb[src+1], bb = rgb[src+2];
                foreach (int z in group) { rgb[z*3]=rr; rgb[z*3+1]=gg; rgb[z*3+2]=bb; }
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

        internal static byte[] MapEdgesToZones(EdgeFrame frame, int zones, bool clockwise, int startOffset, bool nearest = false)
        {
            var mapped = new byte[zones * 3];
            for (int z = 0; z < zones; z++)
            {
                var (side, fraction) = ThreeSidePosition(z, zones);
                int count = side == 1 ? frame.H : frame.V;
                int offset = side == 0 ? frame.LeftOffset : side == 1 ? frame.TopOffset : frame.RightOffset;
                double sample = Math.Clamp(fraction * count - 0.5, 0.0, count - 1.0);
                int lo = nearest ? (int)Math.Round(sample, MidpointRounding.AwayFromZero) : (int)Math.Floor(sample);
                int hi = nearest ? lo : Math.Min(lo + 1, count - 1);
                double t = nearest ? 0 : sample - lo;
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

        private void FailAndBackoff(int code, string reason)
        {
            // TCP loss does not establish a grouped-format rejection. Keep the requested
            // mode, cool down, and renegotiate on a new socket. Explicit 904 still falls back.
            if (code == 904) DisableGroupedAfterError();
            bool wasLive = _sessionReady && code == 905;
            CloseSocket();
            RegisterTransportFailure(wasLive, code == 905 && !wasLive);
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