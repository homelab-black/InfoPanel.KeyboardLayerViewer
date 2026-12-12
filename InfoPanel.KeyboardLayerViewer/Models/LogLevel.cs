using Serilog.Events;

namespace InfoPanel.KeyboardLayerViewer.Models
{
    public static class LogLevel
    {
        public static LogEventLevel GetLogLogEventLevel(string level)
        {
            switch (level)
            {
                case "Verbose":
                    return LogEventLevel.Verbose;
                case "Debug":
                    return LogEventLevel.Debug;
                case "Information":
                    return LogEventLevel.Information;
                case "Warning":
                    return LogEventLevel.Warning;
                case "Error":
                    return LogEventLevel.Error;
                case "Fatal":
                    return LogEventLevel.Fatal;
                default:
                    return LogEventLevel.Verbose;
            }
        }
    }
}
