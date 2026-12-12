using Serilog;
using Serilog.Events;
using Serilog.Parsing;
using System.Linq;
using System.Runtime.CompilerServices;

namespace InfoPanel.KeyboardLayerViewer.Services
{
    public class DynamicLogLevelFilter : ILogger
    {
        private readonly ILogger _baseLogger;

        public static LogEventLevel GlobalPluginLevel { get; set; } = LogEventLevel.Information;


        public DynamicLogLevelFilter(ILogger baseLogger)
        {
            _baseLogger = baseLogger ?? throw new ArgumentNullException(nameof(baseLogger));
        }

        // ログレベルをチェックして、基準を満たしている場合のみ元のロガーに流す
        // InfoPanel 本体では Debug レベル固定のため、Verbose を疑似的に Debug に変更して本文に[Verobose]を追記してログに出力する。
        public void Write(LogEvent logEvent)
        {
            if (logEvent.Level >= GlobalPluginLevel)
            {
                if (logEvent.Level == LogEventLevel.Verbose)
                {
                    var parsedTemplate = new MessageTemplateParser().Parse($"[Verbose] {logEvent.MessageTemplate.Text}");
                    var properties = logEvent.Properties.Select(kvp => new LogEventProperty(kvp.Key, kvp.Value));
                    var fakeDebugEvent = new LogEvent(logEvent.Timestamp, LogEventLevel.Debug, logEvent.Exception, parsedTemplate, properties);

                    _baseLogger.Write(fakeDebugEvent);
                }
                else
                {
                    _baseLogger.Write(logEvent);
                }
            }
        }
    }

    public static class StaticLoggerExtensions
    {
        /// <summary>
        /// ILogger型から直接呼び出せる、メソッド名自動出力メソッド
        /// </summary>
        public static void VerboseWithMethod(
            this ILogger logger,
            [CallerMemberName] string callerMethod = "",
            [CallerFilePath] string callerFile = "",
            [CallerLineNumber] int callerLine = 0)
        {
            // 自作のフィルター型だった場合だけ処理を行う
            if (logger is DynamicLogLevelFilter)
            {
                // 1. フルパス（C:\...\MpcBe_foobar2000_ViewerPlugin.cs）からファイル名だけを抽出
                string fileName = System.IO.Path.GetFileNameWithoutExtension(callerFile);

                // 2. 「[ファイル名::メソッド名(Line:行番号)]」という文字列を組み立てる
                string logMessage = $"[{fileName}::{callerMethod}(Line:{callerLine})]";

                // 3. ログを出力する
                logger.Verbose(logMessage);
            }
        }
    }
}
