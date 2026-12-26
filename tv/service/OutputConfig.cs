using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using static System.FormattableString;

namespace Service
{
    enum OutputSource { Package, Saved }

    sealed class OutputConfig
    {
        public bool Esp32Enabled { get; private set; } = true;
        public HyperHdrSettings HyperHdr { get; private set; } = new HyperHdrSettings();
        public LscTuyaSettings LscTuya { get; private set; } = new LscTuyaSettings();
        public List<string> Warnings { get; } = new List<string>();
        public OutputSource Source { get; private set; } = OutputSource.Package;

        private readonly List<string> _imageSizeWarnings = new List<string>();

        public static OutputConfig Load(string path)
        {
            if (!File.Exists(path))
            {
                var defaults = new OutputConfig();
                defaults.Warnings.Add($"{path} not found — using defaults (ESP32 only)");
                defaults._imageSizeWarnings.Add($"{path} not found — using the default HyperHDR image size");
                return defaults;
            }
            return Parse(File.ReadAllText(path));
        }

        public static OutputConfig LoadEffective(string packagePath, string savedPath)
        {
            var package = Load(packagePath);
            if (!File.Exists(savedPath)) return package;

            string problem;
            try
            {
                string error = ParseStrict(File.ReadAllText(savedPath), true, package.HyperHdr, package.LscTuya?.LocalKey, out var saved);
                if (error == null)
                {
                    saved.Warnings.AddRange(package._imageSizeWarnings);
                    // Old installations could use numeric 7 for precise mode; only
                    // the explicit sidecar opt-in enables the new Turbo mode.
                    if (saved.LscTuya.MaxFps == 7 || saved.LscTuya.MaxFps == 8) saved.LscTuya.MaxFps = 4;
                    saved.LoadLscGains(savedPath + ".lsc-gains.json");
                    return saved;
                }
                problem = $"saved outputs {savedPath} are invalid ({error})";
            }
            catch (Exception ex)
            {
                problem = $"saved outputs {savedPath} could not be read ({ex.Message})";
            }
            package.Warnings.Insert(0, $"{problem} — using {Path.GetFileName(packagePath)} from the package");
            return package;
        }

        public static OutputConfig Parse(string json)
        {
            var cfg = new OutputConfig();
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch (JsonException ex)
            {
                cfg.Warnings.Add($"config is not valid JSON ({ex.Message}) — using defaults (ESP32 only)");
                cfg._imageSizeWarnings.Add($"config is not valid JSON ({ex.Message}) — using the default HyperHDR image size");
                return cfg;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    cfg.Warnings.Add("config root must be an object — using defaults (ESP32 only)");
                    cfg._imageSizeWarnings.Add("config root must be an object — using the default HyperHDR image size");
                    return cfg;
                }

                if (root.TryGetProperty("esp32", out var esp32))
                {
                    if (esp32.ValueKind == JsonValueKind.Object)
                        cfg.Esp32Enabled = GetBool(esp32, "enabled", true, "esp32", cfg.Warnings);
                    else
                        cfg.Warnings.Add(@"esp32 must be an object, e.g. ""esp32"": { ""enabled"": false } — ESP32 output left enabled");
                }

                if (root.TryGetProperty("hyperhdr", out var hyper))
                    cfg.HyperHdr = HyperHdrSettings.Parse(hyper, cfg.Warnings, cfg._imageSizeWarnings);

                if (root.TryGetProperty("lscTuya", out var lsc))
                    {
                    cfg.LscTuya = LscTuyaSettings.Parse(lsc, cfg.Warnings);
                    if (cfg.LscTuya.MaxFps == 7 || cfg.LscTuya.MaxFps == 8) cfg.LscTuya.MaxFps = 4;
                }
            }
            return cfg;
        }

        public static string ParseCommand(string json, HyperHdrSettings imageSizeOf, out OutputConfig cfg, string existingLocalKey = null, LscTuyaSettings existingLsc = null) =>
            ParseStrict(json, false, imageSizeOf, existingLocalKey, out cfg, existingLsc);

        private static string ParseStrict(string json, bool savedFile, HyperHdrSettings imageSizeOf, string existingLocalKey, out OutputConfig cfg, LscTuyaSettings existingLsc = null)
        {
            cfg = null;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json ?? ""); }
            catch (JsonException ex) { return $"not valid JSON: {ex.Message}"; }

            var errors = new List<string>();
            var result = new OutputConfig { Source = OutputSource.Saved };
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return "must be a JSON object with \"esp32\" and \"hyperhdr\"";
                OnlyKeys(root, "", errors, "esp32", "hyperhdr", "lscTuya");

                if (Section(root, "esp32", errors, out var esp32))
                {
                    OnlyKeys(esp32, "esp32.", errors, "enabled");
                    result.Esp32Enabled = StrictBool(esp32, "enabled", "esp32", errors);
                }

                if (Section(root, "hyperhdr", errors, out var hyper))
                {
                    if (savedFile) OnlyKeys(hyper, "hyperhdr.", errors, "enabled", "host", "port", "priority", "fullFrame", "imageWidth", "imageHeight");
                    else OnlyKeys(hyper, "hyperhdr.", errors, "enabled", "host", "port", "priority", "fullFrame");

                    var s = new HyperHdrSettings();
                    bool enabled = StrictBool(hyper, "enabled", "hyperhdr", errors);
                    bool hostOk = false;
                    if (!hyper.TryGetProperty("host", out var host)) errors.Add("hyperhdr.host is missing");
                    else if (host.ValueKind != JsonValueKind.String) errors.Add("hyperhdr.host must be a string");
                    else
                    {
                        s.Host = HyperHdrSettings.CleanHost(host.GetString(), out string problem);
                        if (problem != null) errors.Add(problem);
                        else hostOk = true;
                    }
                    s.Port = StrictInt(hyper, "port", null, 1, 65535, errors);
                    s.Priority = StrictInt(hyper, "priority", s.Priority, HyperHdrProtocol.MinPriority, HyperHdrProtocol.MaxPriority, errors);
                    s.FullFrame = OptionalBool(hyper, "fullFrame", errors);
                    if (imageSizeOf != null)
                    {
                        s.ImageWidth = imageSizeOf.ImageWidth;
                        s.ImageHeight = imageSizeOf.ImageHeight;
                    }
                    if (enabled && hostOk && s.Host.Length == 0)
                        errors.Add("hyperhdr.host is required when hyperhdr.enabled is true");
                    s.Enabled = enabled;
                    result.HyperHdr = s;
                }

                if (root.TryGetProperty("lscTuya", out var lsc))
                {
                    result.LscTuya = LscTuyaSettings.ParseStrict(lsc, existingLocalKey, errors, existingLsc);
                }
                else if (existingLsc != null) result.LscTuya = existingLsc;
            }
            if (errors.Count > 0) return string.Join("; ", errors);
            cfg = result;
            return null;
        }

        // Preserve the exact 1.6.4 saved-output schema (including the local key).
        // Side gains are non-secret, separate, and ignored safely by older versions.
        public void Save(string path)
        {
            SettingsFile.WriteAtomic(path, StatusJson.Build(WriteSaved));
            string gainsPath = path + ".lsc-gains.json";
            if (LscTuya.GainLeft != 100 || LscTuya.GainTop != 100 || LscTuya.GainRight != 100 || LscTuya.MaxFps == 7 || LscTuya.MaxFps == 8 || LscTuya.BlueLeft != 100 || LscTuya.BlueTop != 100 || LscTuya.BlueRight != 100 || File.Exists(gainsPath))
                SettingsFile.WriteAtomic(gainsPath, StatusJson.Build(w => {
                    w.WriteStartObject();
                    w.WriteNumber("gainLeft", LscTuya.GainLeft);
                    w.WriteNumber("gainTop", LscTuya.GainTop);
                    w.WriteNumber("gainRight", LscTuya.GainRight);
                    w.WriteNumber("blueLeft", LscTuya.BlueLeft);
                    w.WriteNumber("blueTop", LscTuya.BlueTop);
                    w.WriteNumber("blueRight", LscTuya.BlueRight);
                    w.WriteBoolean("turbo", LscTuya.MaxFps == 7 || LscTuya.MaxFps == 8);
                    w.WriteBoolean("turboPlus", LscTuya.MaxFps == 8);
                    w.WriteEndObject();
                }));
        }

        private void LoadLscGains(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var errors = new List<string>();
                int left = LscTuyaSettings.ReadGain(doc.RootElement, "gainLeft", 100, errors);
                int top = LscTuyaSettings.ReadGain(doc.RootElement, "gainTop", 100, errors);
                int right = LscTuyaSettings.ReadGain(doc.RootElement, "gainRight", 100, errors);
                if (errors.Count != 0) throw new FormatException("invalid side gain");
                LscTuya.GainLeft = left; LscTuya.GainTop = top; LscTuya.GainRight = right;
                // Invalid optional white balance must not erase the existing gains or mode.
                LscTuya.BlueLeft = LscTuyaSettings.ReadBlue(doc.RootElement, "blueLeft", 100, errors);
                LscTuya.BlueTop = LscTuyaSettings.ReadBlue(doc.RootElement, "blueTop", 100, errors);
                LscTuya.BlueRight = LscTuyaSettings.ReadBlue(doc.RootElement, "blueRight", 100, errors);
                if (errors.Count != 0) Warnings.Add("Invalid LSC white balance; affected values reset to neutral");
                if (LscTuya.MaxFps == 5 && doc.RootElement.TryGetProperty("turbo", out var turbo)
                    && turbo.ValueKind == JsonValueKind.True)
                    LscTuya.MaxFps = doc.RootElement.TryGetProperty("turboPlus", out var plus)
                        && plus.ValueKind == JsonValueKind.True ? 8 : 7;
            }
            catch (Exception) { Warnings.Add("LSC side gains invalid — using defaults; connection settings preserved"); }
        }

        private void WriteSaved(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteStartObject("esp32");
            w.WriteBoolean("enabled", Esp32Enabled);
            w.WriteEndObject();
            w.WriteStartObject("hyperhdr");
            w.WriteBoolean("enabled", HyperHdr.Enabled);
            w.WriteString("host", HyperHdr.Host);
            w.WriteNumber("port", HyperHdr.Port);
            w.WriteNumber("priority", HyperHdr.Priority);
            if (HyperHdr.FullFrame) w.WriteBoolean("fullFrame", true);
            w.WriteEndObject();
            if (LscTuya.IsConfigured)
            {
                w.WritePropertyName("lscTuya");
                LscTuya.WriteJson(w, includeSecretKey: true);
            }
            w.WriteEndObject();
        }

        public void WriteJson(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteString("source", Source == OutputSource.Saved ? "saved" : "package");
            w.WriteStartObject("esp32");
            w.WriteBoolean("enabled", Esp32Enabled);
            w.WriteEndObject();
            w.WriteStartObject("hyperhdr");
            w.WriteBoolean("enabled", HyperHdr.Enabled);
            w.WriteString("host", HyperHdr.Host);
            w.WriteNumber("port", HyperHdr.Port);
            w.WriteNumber("priority", HyperHdr.Priority);
            w.WriteBoolean("fullFrame", HyperHdr.FullFrame);
            w.WriteEndObject();
            if (LscTuya.IsConfigured)
            {
                w.WritePropertyName("lscTuya");
                LscTuya.WriteJson(w, includeSecretKey: false);
            }
            w.WriteEndObject();
        }

        internal static bool GetBool(JsonElement obj, string name, bool fallback, string section, List<string> warnings)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            warnings.Add($"{section}.{name} must be true or false");
            return fallback;
        }

        internal static int GetInt(JsonElement obj, string name, int fallback, int min, int max, string section, List<string> warnings, ref bool valid)
        {
            if (!obj.TryGetProperty(name, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= min && n <= max) return n;
            warnings.Add(Invariant($"{section}.{name} must be an integer {min}..{max}"));
            valid = false;
            return fallback;
        }

        internal static void OnlyKeys(JsonElement obj, string prefix, List<string> errors, params string[] allowed)
        {
            foreach (var p in obj.EnumerateObject())
                if (Array.IndexOf(allowed, p.Name) < 0) errors.Add($"unknown key {prefix}{p.Name}");
        }

        private static bool Section(JsonElement root, string name, List<string> errors, out JsonElement section)
        {
            if (!root.TryGetProperty(name, out section)) { errors.Add($"{name} is missing"); return false; }
            if (section.ValueKind != JsonValueKind.Object) { errors.Add($"{name} must be an object"); return false; }
            return true;
        }

        private static bool OptionalBool(JsonElement obj, string name, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var v)) return false;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            errors.Add($"hyperhdr.{name} must be true or false");
            return false;
        }

        internal static bool StrictBool(JsonElement obj, string name, string section, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var v)) { errors.Add($"{section}.{name} is missing"); return false; }
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            errors.Add($"{section}.{name} must be true or false");
            return false;
        }

        private static int StrictInt(JsonElement obj, string name, int? fallback, int min, int max, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var v))
            {
                if (fallback == null) errors.Add($"hyperhdr.{name} is missing");
                return fallback ?? 0;
            }
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= min && n <= max) return n;
            errors.Add(Invariant($"hyperhdr.{name} must be an integer {min}..{max}"));
            return fallback ?? 0;
        }
    }

    sealed class HyperHdrSettings
    {
        public bool Enabled { get; internal set; }
        public string Host { get; internal set; } = "";
        public int Port { get; internal set; } = 19400;
        public int Priority { get; internal set; } = 150;
        public int ImageWidth { get; internal set; } = 64;
        public int ImageHeight { get; internal set; } = 36;
        public bool FullFrame { get; internal set; }
        public string Origin => "Tizen Ambilight";

        public bool SameAs(HyperHdrSettings other) =>
            other != null && Enabled == other.Enabled && Host == other.Host && Port == other.Port
            && Priority == other.Priority && ImageWidth == other.ImageWidth && ImageHeight == other.ImageHeight;

        private const string DotLookalikes = ",\u060C\u066B\u3002\uFF0E\uFF61";

        internal static string CleanHost(string typed, out string problem, string fieldName = "hyperhdr.host")
        {
            problem = null;
            var host = new StringBuilder(typed.Length);
            foreach (char typedChar in typed.Trim())
            {
                char c = DotLookalikes.IndexOf(typedChar) >= 0 ? '.' : typedChar;
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                    || c == '.' || c == '-' || c == '_' || c == ':';
                if (!ok && problem == null)
                    problem = $"{fieldName} has \"{c}\" (U+{(int)c:X4}), which can't be in an IP address or host name";
                host.Append(c);
            }
            return host.ToString();
        }

        internal static HyperHdrSettings Parse(JsonElement obj, List<string> warnings, List<string> imageSizeWarnings)
        {
            var s = new HyperHdrSettings();
            if (obj.ValueKind != JsonValueKind.Object)
            {
                warnings.Add("hyperhdr must be an object — HyperHDR output disabled");
                imageSizeWarnings.Add("hyperhdr must be an object — using the default HyperHDR image size");
                return s;
            }

            bool valid = true;
            bool enabled = OutputConfig.GetBool(obj, "enabled", false, "hyperhdr", warnings);

            if (obj.TryGetProperty("host", out var host))
            {
                if (host.ValueKind == JsonValueKind.String)
                {
                    s.Host = CleanHost(host.GetString(), out string problem);
                    if (problem != null) { warnings.Add(problem); valid = false; }
                }
                else { warnings.Add("hyperhdr.host must be a string"); valid = false; }
            }
            s.Port        = OutputConfig.GetInt(obj, "port",        s.Port,        1, 65535, "hyperhdr", warnings, ref valid);
            s.Priority    = OutputConfig.GetInt(obj, "priority",    s.Priority,    HyperHdrProtocol.MinPriority, HyperHdrProtocol.MaxPriority, "hyperhdr", warnings, ref valid);
            s.FullFrame   = OutputConfig.GetBool(obj, "fullFrame", false, "hyperhdr", warnings);
            var sizeWarnings = new List<string>();
            s.ImageWidth  = OutputConfig.GetInt(obj, "imageWidth",  s.ImageWidth,  EdgeImage.MinSize, EdgeImage.MaxSize, "hyperhdr", sizeWarnings, ref valid);
            s.ImageHeight = OutputConfig.GetInt(obj, "imageHeight", s.ImageHeight, EdgeImage.MinSize, EdgeImage.MaxSize, "hyperhdr", sizeWarnings, ref valid);
            warnings.AddRange(sizeWarnings);
            foreach (var w in sizeWarnings) imageSizeWarnings.Add($"{w} — using the default");

            if (enabled && string.IsNullOrEmpty(s.Host))
            {
                warnings.Add("hyperhdr.enabled is true but hyperhdr.host is empty");
                valid = false;
            }
            s.Enabled = enabled && valid;
            if (enabled && !valid) warnings.Add("HyperHDR output disabled because of the errors above");
            return s;
        }
    }

    sealed class LscTuyaSettings
    {
        public bool Enabled { get; internal set; }
        public string Host { get; internal set; } = "";
        public int Port { get; internal set; } = 6668;
        public string DeviceId { get; internal set; } = "";
        public string LocalKey { get; internal set; } = "";
        public int Segments { get; internal set; } = 20;
        public bool Clockwise { get; internal set; } = true;
        public int StartOffset { get; internal set; } = 0;
        public double Brightness { get; internal set; } = 0.8;
        public double Saturation { get; internal set; } = 1.0;
        public int GainLeft { get; internal set; } = 100;
        public int GainTop { get; internal set; } = 100;
        public int GainRight { get; internal set; } = 100;
        public int BlueLeft { get; internal set; } = 100;
        public int BlueTop { get; internal set; } = 100;
        public int BlueRight { get; internal set; } = 100;
        public int BlueForSide(int side) => side == 0 ? BlueLeft : side == 1 ? BlueTop : BlueRight;
        public int GainForSide(int side) => side == 0 ? GainLeft : side == 1 ? GainTop : GainRight;
        public int SmoothingMs { get; internal set; } = 180;
        public int MaxFps { get; internal set; } = 2;
        public int ChangeThreshold { get; internal set; } = 10;
        public bool AutoActivate { get; internal set; } = true;

        public bool IsConfigured =>
            Enabled || !string.IsNullOrEmpty(Host) || !string.IsNullOrEmpty(DeviceId) || !string.IsNullOrEmpty(LocalKey);

        public bool SameAs(LscTuyaSettings other) =>
            other != null && Enabled == other.Enabled && Host == other.Host && Port == other.Port
            && DeviceId == other.DeviceId && LocalKey == other.LocalKey
            && Segments == other.Segments && Clockwise == other.Clockwise && StartOffset == other.StartOffset
            && Math.Abs(Brightness - other.Brightness) < 1e-6 && Math.Abs(Saturation - other.Saturation) < 1e-6
            && GainLeft == other.GainLeft && GainTop == other.GainTop && GainRight == other.GainRight
            && BlueLeft == other.BlueLeft && BlueTop == other.BlueTop && BlueRight == other.BlueRight
            && SmoothingMs == other.SmoothingMs && MaxFps == other.MaxFps
            && ChangeThreshold == other.ChangeThreshold && AutoActivate == other.AutoActivate;

        internal static LscTuyaSettings Parse(JsonElement obj, List<string> warnings)
        {
            var s = new LscTuyaSettings();
            if (obj.ValueKind != JsonValueKind.Object)
            {
                warnings.Add("lscTuya must be an object — LSC / Tuya 3.5 output disabled");
                return s;
            }

            bool valid = true;
            bool enabled = OutputConfig.GetBool(obj, "enabled", false, "lscTuya", warnings);
            if (obj.TryGetProperty("host", out var host) && host.ValueKind == JsonValueKind.String)
            {
                s.Host = HyperHdrSettings.CleanHost(host.GetString(), out string problem, "lscTuya.host");
                if (problem != null) { warnings.Add(problem); valid = false; }
            }
            s.Port = OutputConfig.GetInt(obj, "port", s.Port, 1, 65535, "lscTuya", warnings, ref valid);
            if (obj.TryGetProperty("deviceId", out var dev) && dev.ValueKind == JsonValueKind.String)
                s.DeviceId = dev.GetString().Trim();
            if (obj.TryGetProperty("localKey", out var key) && key.ValueKind == JsonValueKind.String)
                s.LocalKey = key.GetString();
            s.Segments = OutputConfig.GetInt(obj, "segments", s.Segments, 1, 20, "lscTuya", warnings, ref valid);
            s.Clockwise = OutputConfig.GetBool(obj, "clockwise", true, "lscTuya", warnings);
            s.StartOffset = OutputConfig.GetInt(obj, "startOffset", 0, 0, 19, "lscTuya", warnings, ref valid);
            s.SmoothingMs = OutputConfig.GetInt(obj, "smoothingMs", 180, 0, 1000, "lscTuya", warnings, ref valid);
            s.MaxFps = OutputConfig.GetInt(obj, "maxFps", 2, 1, 25, "lscTuya", warnings, ref valid);
            s.ChangeThreshold = OutputConfig.GetInt(obj, "changeThreshold", 10, 0, 128, "lscTuya", warnings, ref valid);
            s.AutoActivate = OutputConfig.GetBool(obj, "autoActivate", true, "lscTuya", warnings);
            if (obj.TryGetProperty("brightness", out var br) && br.ValueKind == JsonValueKind.Number)
                s.Brightness = Math.Clamp(br.GetDouble(), 0.0, 1.0);
            if (obj.TryGetProperty("saturation", out var sa) && sa.ValueKind == JsonValueKind.Number)
                s.Saturation = Math.Clamp(sa.GetDouble(), 0.0, 2.0);

            if (enabled && (string.IsNullOrEmpty(s.Host) || string.IsNullOrEmpty(s.DeviceId) || Encoding.UTF8.GetByteCount(s.LocalKey) != 16))
            {
                warnings.Add("lscTuya.enabled is true but host, deviceId or 16-byte localKey is missing");
                valid = false;
            }
            s.Enabled = enabled && valid;
            return s;
        }

        internal static LscTuyaSettings ParseStrict(JsonElement obj, string existingLocalKey, List<string> errors, LscTuyaSettings existing = null)
        {
            var s = new LscTuyaSettings();
            if (obj.ValueKind != JsonValueKind.Object)
            {
                errors.Add("lscTuya must be an object");
                return s;
            }

            OutputConfig.OnlyKeys(obj, "lscTuya.", errors,
                "enabled", "host", "port", "deviceId", "localKey", "hasLocalKey",
                "segments", "clockwise", "startOffset", "brightness", "saturation",
                "smoothingMs", "maxFps", "changeThreshold", "autoActivate", "gainLeft", "gainTop", "gainRight", "blueLeft", "blueTop", "blueRight");

            s.Enabled = OutputConfig.StrictBool(obj, "enabled", "lscTuya", errors);

            if (!obj.TryGetProperty("host", out var host) || host.ValueKind != JsonValueKind.String)
                errors.Add("lscTuya.host must be a string");
            else
            {
                s.Host = HyperHdrSettings.CleanHost(host.GetString(), out string problem, "lscTuya.host");
                if (problem != null) errors.Add(problem);
            }

            if (obj.TryGetProperty("port", out var p))
            {
                if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int pv) && pv >= 1 && pv <= 65535) s.Port = pv;
                else errors.Add("lscTuya.port must be an integer 1..65535");
            }

            if (obj.TryGetProperty("deviceId", out var d) && d.ValueKind == JsonValueKind.String)
                s.DeviceId = d.GetString().Trim();

            if (obj.TryGetProperty("localKey", out var k) && k.ValueKind == JsonValueKind.String && k.GetString().Length > 0)
                s.LocalKey = k.GetString();
            else if (!string.IsNullOrEmpty(existingLocalKey))
                s.LocalKey = existingLocalKey;

            if (obj.TryGetProperty("segments", out var seg) && seg.ValueKind == JsonValueKind.Number && seg.TryGetInt32(out int segv) && segv >= 1 && segv <= 20)
                s.Segments = segv;
            if (obj.TryGetProperty("segments", out _) && (seg.ValueKind != JsonValueKind.Number || !seg.TryGetInt32(out int checkedSegments) || checkedSegments < 1 || checkedSegments > 20)) errors.Add("lscTuya.segments must be 1..20");
            if (obj.TryGetProperty("clockwise", out var cw) && (cw.ValueKind == JsonValueKind.True || cw.ValueKind == JsonValueKind.False))
                s.Clockwise = cw.GetBoolean();
            if (obj.TryGetProperty("startOffset", out var so) && so.ValueKind == JsonValueKind.Number && so.TryGetInt32(out int sov) && sov >= 0 && sov <= 19)
                s.StartOffset = sov;
            if (obj.TryGetProperty("brightness", out var br) && br.ValueKind == JsonValueKind.Number)
                s.Brightness = Math.Clamp(br.GetDouble(), 0.0, 1.0);
            if (obj.TryGetProperty("saturation", out var sa) && sa.ValueKind == JsonValueKind.Number)
                s.Saturation = Math.Clamp(sa.GetDouble(), 0.0, 2.0);
            if (obj.TryGetProperty("smoothingMs", out var sm) && sm.ValueKind == JsonValueKind.Number && sm.TryGetInt32(out int smv) && smv >= 0 && smv <= 1000)
                s.SmoothingMs = smv;
            if (obj.TryGetProperty("maxFps", out var mf) && mf.ValueKind == JsonValueKind.Number && mf.TryGetInt32(out int mfv) && mfv >= 1 && mfv <= 25)
                s.MaxFps = mfv;
            if (obj.TryGetProperty("changeThreshold", out var ct) && ct.ValueKind == JsonValueKind.Number && ct.TryGetInt32(out int ctv) && ctv >= 0 && ctv <= 128)
                s.ChangeThreshold = ctv;
            if (obj.TryGetProperty("autoActivate", out var aa) && (aa.ValueKind == JsonValueKind.True || aa.ValueKind == JsonValueKind.False))
                s.AutoActivate = aa.GetBoolean();

            s.GainLeft = ReadGain(obj, "gainLeft", existing?.GainLeft ?? 100, errors);
            s.GainTop = ReadGain(obj, "gainTop", existing?.GainTop ?? 100, errors);
            s.GainRight = ReadGain(obj, "gainRight", existing?.GainRight ?? 100, errors);
            s.BlueLeft = ReadBlue(obj, "blueLeft", existing?.BlueLeft ?? 100, errors);
            s.BlueTop = ReadBlue(obj, "blueTop", existing?.BlueTop ?? 100, errors);
            s.BlueRight = ReadBlue(obj, "blueRight", existing?.BlueRight ?? 100, errors);
            if (s.StartOffset >= s.Segments) errors.Add("lscTuya.startOffset must be less than segments");
            if (s.Enabled)
            {
                if (string.IsNullOrEmpty(s.Host)) errors.Add("lscTuya.host est requis lorsque LSC / Tuya 3.5 est active");
                if (string.IsNullOrEmpty(s.DeviceId)) errors.Add("lscTuya.deviceId est requis lorsque LSC / Tuya 3.5 est active");
                if (string.IsNullOrEmpty(s.LocalKey) || Encoding.UTF8.GetByteCount(s.LocalKey) != 16)
                    errors.Add("lscTuya.localKey doit comporter exactement 16 caracteres");
            }
            return s;
        }

        internal static int ReadGain(JsonElement obj, string name, int fallback, List<string> errors)
        {
            if (obj.ValueKind != JsonValueKind.Object) { errors.Add("invalid side gain object"); return fallback; }
            if (!obj.TryGetProperty(name, out var value)) return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int gain) && gain >= 0 && gain <= 200) return gain;
            errors.Add("lscTuya." + name + " must be 0..200"); return fallback;
        }

        internal static int ReadBlue(JsonElement obj, string name, int fallback, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var value)) return fallback;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int gain) && gain >= 70 && gain <= 110) return gain;
            errors.Add("lscTuya." + name + " must be 70..110"); return fallback;
        }

        public void WriteJson(Utf8JsonWriter w, bool includeSecretKey)
        {
            w.WriteStartObject();
            w.WriteBoolean("enabled", Enabled);
            w.WriteString("host", Host);
            w.WriteNumber("port", Port);
            w.WriteString("deviceId", DeviceId);
            if (includeSecretKey) w.WriteString("localKey", LocalKey);
            else w.WriteBoolean("hasLocalKey", Encoding.UTF8.GetByteCount(LocalKey ?? "") == 16);
            w.WriteNumber("segments", Segments);
            w.WriteBoolean("clockwise", Clockwise);
            w.WriteNumber("startOffset", StartOffset);
            w.WriteNumber("brightness", Brightness);
            w.WriteNumber("saturation", Saturation);
            if (!includeSecretKey)
            {
                w.WriteNumber("gainLeft", GainLeft);
                w.WriteNumber("gainTop", GainTop);
                w.WriteNumber("gainRight", GainRight);
                w.WriteNumber("blueLeft", BlueLeft);
                w.WriteNumber("blueTop", BlueTop);
                w.WriteNumber("blueRight", BlueRight);
            }
            w.WriteNumber("smoothingMs", SmoothingMs);
            w.WriteNumber("maxFps", includeSecretKey && (MaxFps == 7 || MaxFps == 8) ? 5 : MaxFps);
            w.WriteNumber("changeThreshold", ChangeThreshold);
            w.WriteBoolean("autoActivate", AutoActivate);
            w.WriteEndObject();
        }
    }
}