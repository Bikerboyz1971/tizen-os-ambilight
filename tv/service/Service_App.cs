using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Tizen.Applications;
using static System.FormattableString;

namespace Service
{
    class App : ServiceApplication, ICommandTarget
    {
        private Discovery _discovery;
        private volatile Esp32Output _esp32;
        private volatile HyperHdrOutput _hyperHdr;
        private volatile LscTuyaOutput _lscTuya;
        private HyperHdrFeed _feed;
        private CaptureBackend _captureMode;
        private OutputConfig _config;
        private volatile CaptureSettings _captureSettings;
        private CaptureSources _capture;
        private System.Threading.Timer _resources;
        private ProcessStats.Sample _lastStats;
        private Dictionary<string, long> _lastThreads = new Dictionary<string, long>();
        private StatusPort _statusPort;
        private string _version;
        private static GCLatencyMode _initialGcLatency;

        private const int MaxPendingLogs = 100;
        private readonly Queue<string> _pendingLogs = new Queue<string>();

        private void SendLog(string eventName, string extra = null)
        {
            var json = $"{{\"event\":\"{eventName}\",\"app\":\"Service\",\"timestamp\":\"{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}\"" +
                       (extra != null ? $",\"data\":{Escape(extra)}" : "") + "}";
            var hosts = _discovery?.Hosts;
            if (hosts == null || hosts.Length == 0)
            {
                lock (_pendingLogs)
                {
                    if (_pendingLogs.Count == MaxPendingLogs) _pendingLogs.Dequeue();
                    _pendingLogs.Enqueue(json);
                }
                return;
            }
            Post(hosts, json);
        }

        private void FlushPendingLogs(string[] hosts)
        {
            if (hosts.Length == 0) return;
            string[] pending;
            lock (_pendingLogs)
            {
                pending = _pendingLogs.ToArray();
                _pendingLogs.Clear();
            }
            foreach (var json in pending) Post(hosts, json);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async void Post(string[] hosts, string json)
        {
            foreach (var host in hosts)
            {
                try
                {
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    await EventLogHttp.Client.PostAsync(Invariant($"http://{host}:{Config.HttpPort}"), content);
                }
                catch (Exception ex) { Console.Error.WriteLine($"[SendLog] {host}: {ex.Message}"); }
            }
        }

        private static class EventLogHttp
        {
            public static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        }

        private static string Escape(string s)
        {
            return "\"" + s
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t")
                + "\"";
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            _version = ReadVersion();

            var config = OutputConfig.LoadEffective(Path.Combine(DirectoryInfo.Resource, Config.OutputConfigFile), SavedOutputsPath);
            _feed = new HyperHdrFeed(image => _hyperHdr?.Offer(image), () => _hyperHdr?.IsConnected == true,
                () => _capture?.IsPaused == true, (e, d) => SendLog(e, d));
            _captureSettings = CaptureSettings.Load(ReadModel(), SavedCapturePath);

            _discovery = new Discovery(hosts =>
            {
                Console.WriteLine($"[Discovery] hosts={string.Join(",", hosts)}");
                FlushPendingLogs(hosts);
                SendLog("DiscoveryHosts", $"hosts={string.Join(",", hosts)}");
            });
            _discovery.Start();

            SendLog("Runtime", Invariant($"version={_version ?? "unknown"} dotnet={Environment.Version} serverGc={GCSettings.IsServerGC} gcLatency={_initialGcLatency}->{GCSettings.LatencyMode} culture={CultureInfo.CurrentCulture.Name} heap={GC.GetTotalMemory(false)}"));
            ApplyOutputs(config);
            LogCaptureSettings(_captureSettings);

            _statusPort = StatusPort.TryStart(BuildStatusJson, this, (e, d) => SendLog(e, d));

            var modeWarnings = new List<string>();
            var mode = CaptureSources.ReadMode(Path.Combine(DirectoryInfo.Resource, Config.OutputConfigFile), modeWarnings);
            foreach (var w in modeWarnings) SendLog("ConfigWarning", w);
            SendLog("CaptureBackend", $"mode={mode}");
            Action<string, string> log = (e, d) => SendLog(e, d);
            var sources = CaptureSources.ForMode(mode,
                new PpiSource((e, d) => SendLog(e, $"source={CaptureSources.Ppi} {d}"), () => _captureSettings.DelayMs,
                    () => _lscTuya != null && _esp32 == null && _hyperHdr == null),
                new VideoPlaneSource(DirectoryInfo.Resource, new CrashGuard(Path.Combine(DirectoryInfo.Data, Config.VideoPlaneGuardFile), _version),
                    _feed.SinkFor(CaptureSources.VideoPlane, VideoPlaneSource.FrameStaleMs),
                    (e, d) => SendLog(e, $"source={CaptureSources.VideoPlane} {d}")),
                new ScreenSource(new CrashGuard(Path.Combine(DirectoryInfo.Data, Config.ScreenCaptureGuardFile), _version),
                    _feed.SinkFor(CaptureSources.Screen, ScreenSource.FrameStaleMs),
                    (e, d) => SendLog(e, $"source={CaptureSources.Screen} {d}")));
            _capture = new CaptureSources(sources, OnFrame, log, 2000, new[] { 1_000, 2_000, 3_000, 5_000, 10_000, 30_000 });
            _captureMode = mode;
            _capture.Pin(CaptureSources.VideoPlane, () => _feed.Wanted);
            WarnFullFrameWithoutPictures(_config);
            _capture.Start();

            _lastStats = ProcessStats.Read();
            _lastThreads = ProcessStats.ReadThreads();
            _resources = new System.Threading.Timer(_ => LogResources(), null, 30_000, 30_000);
        }

        private void LogResources()
        {
            var now = ProcessStats.Read();
            var threads = ProcessStats.ReadThreads();
            double cpu = ProcessStats.CpuPercent(_lastStats, now);
            string busiest = ProcessStats.BusiestThreads(_lastThreads, threads, now.AtMs - _lastStats.AtMs);
            _lastStats = now;
            _lastThreads = threads;
            var capture = _capture;
            SendLog("Resources", Invariant($"rssKb={now.RssKb} cpu={(cpu < 0 ? "?" : cpu.ToString("0.0", CultureInfo.InvariantCulture))}% heap={GC.GetTotalMemory(false)} chosen={capture?.Chosen ?? "none"} videoPlane={(capture?.IsActive(CaptureSources.VideoPlane) == true ? "active" : "waiting")} threads=[{busiest}]"));
        }

        private string ReadVersion()
        {
            try
            {
                string version = this.Version;
                if (!string.IsNullOrEmpty(version)) return version;
                SendLog("VersionUnknown", "app_get_version returned no version");
            }
            catch (Exception ex) { SendLog("VersionUnknown", ex.Message); }
            return null;
        }

        private string ReadModel()
        {
            try
            {
                if (Tizen.System.Information.TryGetValue("http://tizen.org/system/model_name", out string model) && !string.IsNullOrEmpty(model))
                    return model;
                SendLog("ModelUnknown", "system info has no model_name");
            }
            catch (Exception ex) { SendLog("ModelUnknown", ex.Message); }
            return null;
        }

        private string BuildStatusJson()
        {
            var esp32 = _esp32;
            var hyperHdr = _hyperHdr;
            var lsc = _lscTuya;
            var capture = _capture;
            return StatusJson.Build(w => StatusJson.WriteService(w, _version,
                capture != null ? (Action<Utf8JsonWriter>)capture.WriteJson : null,
                esp32 != null ? (Action<Utf8JsonWriter>)esp32.WriteStatus : null,
                hyperHdr != null ? (Action<Utf8JsonWriter>)(x => hyperHdr.WriteStatus(x, _feed.WriteJson)) : null,
                _config, _captureSettings,
                lsc != null ? (Action<Utf8JsonWriter>)lsc.WriteStatus : StatusJson.WriteDisabledOutput));
        }

        private void OnFrame(EdgeFrame frame)
        {
            // An output can be enabled during a partial PPI frame. Never send
            // that frame to a four-sided consumer; the next capture restores all edges.
            if (frame.HasBottom)
            {
                _esp32?.Send(frame);
                if (_hyperHdr != null) _feed.OnEdges(frame, _capture?.Chosen);
            }
            _lscTuya?.Offer(frame);
        }

        private string SavedOutputsPath => Path.Combine(DirectoryInfo.Data, Config.SavedOutputsFile);

        private void ApplyOutputs(OutputConfig next)
        {
            Action<string, string> log = (e, d) => SendLog(e, d);

            if (next.Esp32Enabled && _esp32 == null) _esp32 = new Esp32Output(_discovery, log);
            else if (!next.Esp32Enabled && _esp32 != null)
            {
                var old = _esp32;
                _esp32 = null;
                old.Dispose();
            }

            var oldHyperHdr = _hyperHdr;
            if (!(next.HyperHdr.Enabled && oldHyperHdr != null && oldHyperHdr.Settings.SameAs(next.HyperHdr)))
            {
                HyperHdrOutput started = null;
                if (next.HyperHdr.Enabled)
                {
                    started = new HyperHdrOutput(next.HyperHdr, log);
                    started.Start();
                }
                _hyperHdr = started;
                if (oldHyperHdr != null)
                {
                    Task.Run(() =>
                    {
                        try { oldHyperHdr.Dispose(); }
                        catch (Exception ex) { SendLog("HyperHdrStopError", ex.Message); }
                    });
                }
            }

            var oldLsc = _lscTuya;
            if (!(next.LscTuya.Enabled && oldLsc != null && oldLsc.Settings.SameAs(next.LscTuya)))
            {
                oldLsc?.RequestStop();
                LscTuyaOutput started = null;
                if (next.LscTuya.Enabled)
                {
                    started = new LscTuyaOutput(next.LscTuya, log);
                    started.Start();
                }
                _lscTuya = started;
                if (oldLsc != null)
                {
                    Task.Run(() =>
                    {
                        try { oldLsc.Dispose(); }
                        catch (Exception ex) { SendLog("LscTuyaStopError", ex.Message); }
                    });
                }
            }

            _config = next;
            _feed.FullFrame = next.HyperHdr.Enabled && next.HyperHdr.FullFrame;
            if (_capture != null) WarnFullFrameWithoutPictures(next);
            var hyperHdr = _hyperHdr;
            var lsc = _lscTuya;
            SendLog("Config", $"source={(next.Source == OutputSource.Saved ? "saved" : "package")} esp32={next.Esp32Enabled} hyperhdr={(hyperHdr != null ? hyperHdr.Endpoint : "off")} lscTuya={(lsc != null ? lsc.Endpoint : "off")}");
            foreach (var warning in next.Warnings) SendLog("ConfigWarning", warning);
        }

        private void WarnFullFrameWithoutPictures(OutputConfig config)
        {
            if (config.HyperHdr.Enabled && config.HyperHdr.FullFrame && _captureMode == CaptureBackend.Ppi)
                SendLog("ConfigWarning", "hyperhdr.fullFrame needs a software capture, and captureBackend ppi runs none: HyperHDR gets the edges");
        }

        OutputConfig ICommandTarget.Outputs => _config;

        void ICommandTarget.SetOutputs(OutputConfig outputs)
        {
            outputs.Save(SavedOutputsPath);
            ApplyOutputs(outputs);
        }

        private string SavedCapturePath => Path.Combine(DirectoryInfo.Data, Config.SavedCaptureFile);

        private void LogCaptureSettings(CaptureSettings s)
        {
            SendLog("CaptureSettings", Invariant($"model={s.Model ?? "unknown"} delay={s.DelayMs}ms source={s.Source.ToString().ToLowerInvariant()} default={s.DefaultDelayMs}ms"));
            foreach (var warning in s.Warnings) SendLog("ConfigWarning", warning);
        }

        void ICommandTarget.SetCaptureDelay(int? delayMs)
        {
            var next = _captureSettings.WithDelay(delayMs);
            next.Save(SavedCapturePath);
            _captureSettings = next;
            LogCaptureSettings(next);
        }

        void ICommandTarget.Pause() => (_capture ?? throw new InvalidOperationException("capture is not set up")).Pause();
        void ICommandTarget.Resume() => (_capture ?? throw new InvalidOperationException("capture is not set up")).Restart();
        void ICommandTarget.Rediscover() => (_discovery ?? throw new InvalidOperationException("discovery is not running")).TriggerNow();
        void ICommandTarget.TestLscConnection() => (_lscTuya ?? throw new InvalidOperationException("LSC / Tuya 3.5 n'est pas active")).TriggerTestConnection();
        void ICommandTarget.TestLscColors() => (_lscTuya ?? throw new InvalidOperationException("LSC / Tuya 3.5 n'est pas active")).TriggerTestColors();

        protected override void OnAppControlReceived(AppControlReceivedEventArgs e)
        {
            base.OnAppControlReceived(e);
            string command = "unknown";
            try { if (e.ReceivedAppControl.ExtraData.TryGet("command", out string c)) command = c; } catch { }

            if (command == "stop") { _resources?.Dispose(); _capture?.Dispose(); Exit(); }
            else if (command == "ensure-running")
            {
                // AppControl can also reach the already-running process. Recover its IPC
                // port if initialization failed, without restarting capture or TCP outputs.
                if (_statusPort == null)
                    _statusPort = StatusPort.TryStart(BuildStatusJson, this, (ev, detail) => SendLog(ev, detail));
            }
            else if (command == "start")
            {
                _discovery?.TriggerNow();
                _hyperHdr?.ReconnectNow();
                _lscTuya?.TriggerTestConnection();
                _capture?.Restart();
            }
        }

        protected override void OnTerminate()
        {
            _resources?.Dispose();
            _capture?.Dispose();
            _statusPort?.Dispose();
            _lscTuya?.Dispose();
            _hyperHdr?.Dispose();
            _esp32?.Dispose();
            _discovery?.Dispose();
            base.OnTerminate();
        }

        static void Main(string[] args)
        {
            _initialGcLatency = GCSettings.LatencyMode;
            GCSettings.LatencyMode = GCLatencyMode.Batch;
            new App().Run(args);
        }
    }
}