using System;

namespace Service
{
    interface ICommandTarget
    {
        void Pause();
        void Resume();
        void Rediscover();
        OutputConfig Outputs { get; }
        void SetOutputs(OutputConfig outputs);
        void SetCaptureDelay(int? delayMs);
        void TestLscConnection();
        void TestLscColors(int pattern = 0);
    }

    static class ServiceCommands
    {
        public const string Pause = "pause";
        public const string Resume = "resume";
        public const string Rediscover = "rediscover";
        public const string SetOutputs = "set-outputs";
        public const string SetCapture = "set-capture";
        public const string LscTestConnection = "lsc-test-connection";
        public const string LscTestColors = "lsc-test-colors";
        public const int MaxIdLength = 64;

        private const string Expected = "pause, resume, rediscover, set-outputs, set-capture, lsc-test-connection or lsc-test-colors";

        public static (string Result, string Id) Handle(string id, string command, string outputs, ICommandTarget target, string capture = null)
        {
            if (id != null && id.Length > MaxIdLength)
                return (ResultJson($"id is longer than {MaxIdLength} characters; the command was not run"), null);
            return (Execute(command, outputs, target, capture), id);
        }

        public static string Execute(string command, string outputs, ICommandTarget target, string capture = null)
        {
            string error;
            try { error = Dispatch(command, outputs, capture, target); }
            catch (Exception ex) { error = $"{command} failed: {ex.Message}"; }
            return ResultJson(error);
        }

        private static string Dispatch(string command, string outputs, string capture, ICommandTarget target)
        {
            switch (command)
            {
                case null:
                case "":
                    return $"missing command (expected a string: {Expected})";
                case Pause: target.Pause(); return null;
                case Resume: target.Resume(); return null;
                case Rediscover: target.Rediscover(); return null;
                case LscTestConnection: target.TestLscConnection(); return null;
                case LscTestColors: target.TestLscColors(); return null;
                case "lsc-test-white-left": target.TestLscColors(1); return null;
                case "lsc-test-white-top": target.TestLscColors(2); return null;
                case "lsc-test-white-right": target.TestLscColors(3); return null;
                case "lsc-test-white-all": target.TestLscColors(4); return null;
                case SetOutputs:
                {
                    if (outputs == null) return "set-outputs needs \"outputs\": the output settings as a JSON string";
                    string existingKey = target.Outputs?.LscTuya?.LocalKey;
                    string invalid = OutputConfig.ParseCommand(outputs, target.Outputs?.HyperHdr, out var config, existingKey, target.Outputs?.LscTuya);
                    if (invalid != null) return $"invalid outputs: {invalid}";
                    target.SetOutputs(config);
                    return null;
                }
                case SetCapture:
                {
                    if (capture == null) return "set-capture needs \"capture\": the capture settings as a JSON string";
                    string invalid = CaptureSettings.Parse(capture, out int? delayMs);
                    if (invalid != null) return $"invalid capture settings: {invalid}";
                    target.SetCaptureDelay(delayMs);
                    return null;
                }
                default: return $"unknown command \"{command}\" (expected {Expected})";
            }
        }

        public static string ResultJson(string error) => StatusJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", error == null);
            w.WriteString("error", error);
            w.WriteEndObject();
        });
    }
}