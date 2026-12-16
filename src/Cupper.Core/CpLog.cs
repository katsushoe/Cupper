using System;
using System.IO;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Cupper.Core
{
    public class CpLog
    {
        // === ロック & 状態 ===
        private static readonly object _LoggerLock = new object();      // ロガー配列の構造保護用
        private static readonly object _BufferedLock = new object();    // Buffered の可視性保証用
        private static readonly object _FlushLock = new object();       // Flush のディスパッチ直列化用（順序確定・コンソール色レース防止）

        // バッファ出力フラグ。
        //  true  : ログアイテムをメモリ（_logBuffer）に蓄積し、Flush() 呼び出し時または
        //          プロセス終了時にまとめてロガーへ出力する。
        //          （Init 直後などロガー未登録の段階でもログが失われない）
        //  false : ログアイテムを即時にロガーへ渡す。
        // 既定は true（初期状態）。ロガー登録前の起動ログを取りこぼさないよう、
        // ロガー登録後に Flush() してから Buffered=false に切り替える運用とする。
        private static bool _buffered = true;
        public static bool Buffered
        {
            get { lock (_BufferedLock) return _buffered; }
            set { lock (_BufferedLock) _buffered = value; }
        }

        // プロセス終了時にバッファを自動フラッシュする（取りこぼし防止）
        static CpLog()
        {
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { Flush(); } catch { } };
        }

        // === ロガー配列（種類別） ===
        private static List<Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int>> _loggersI = new(); // 情報
        private static List<Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int>> _loggersW = new(); // 警告
        private static List<Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int>> _loggersD = new(); // デバッグ
        private static List<Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int>> _loggersE = new(); // エラー

        // === 色定数 ===
        private const ConsoleColor ConsoleColor_I = ConsoleColor.White;
        private const ConsoleColor ConsoleColor_W = ConsoleColor.Yellow;
        private const ConsoleColor ConsoleColor_D = ConsoleColor.Gray;
        private const ConsoleColor ConsoleColor_E = ConsoleColor.Red;
        private const ConsoleColor ConsoleColor_BgDefault = ConsoleColor.Black;

        public interface ILogger
        {
            void WriteLine(Level lv, ConsoleColor fore, ConsoleColor back, string message, object? data, string filename, int line);
        }

        // === ログアイテム ===
        public class LogItem
        {
            public Level Level;
            public ConsoleColor ForeColor;
            public ConsoleColor BackColor;
            public string Message { get; set; } = "";
            public object? Data;
            public string Filename { get; set; } = "";
            public int LineNumber;
        }

        private static readonly ConcurrentQueue<LogItem> _logBuffer = new ConcurrentQueue<LogItem>();

        /**
         * エラーレベル定数
         */
        public enum Level
        {
            Info,
            Warn,
            Debug,
            Error
        }

        public static string LevelMarker(Level lv) => lv switch
        {
            Level.Info => "[I]",
            Level.Warn => "[W]",
            Level.Debug => "[D]",
            Level.Error => "[E]",
            _ => "[?]",
        };

        /**
         * コンソールロガー（Flush ロック外から呼ばれる想定）
         */
        private static void _ConsoleLogHandler(Level lv, ConsoleColor fore, ConsoleColor back, string message, object? data, string filename, int line)
        {
            Console.ForegroundColor = fore;
            Console.BackgroundColor = back;

            if (data == null)
                Console.WriteLine($"{message}");
            else
                Console.WriteLine($"{message} data={data.ToJson()}");

            Console.ResetColor();
        }

        // === 初期化 ===
        public static void Init()
        {
            lock (_LoggerLock)
            {
                _loggersI = new();
                _loggersW = new();
                _loggersD = new();
                _loggersE = new();

                // コンソールロガーは常に登録
                _loggersI.Add(_ConsoleLogHandler);
                _loggersW.Add(_ConsoleLogHandler);
                _loggersD.Add(_ConsoleLogHandler);
                _loggersE.Add(_ConsoleLogHandler);
            }

            // ログ開始メッセージ（セパレータ）
            Info("==========================================");
        }

        // === ロガー操作 ===
        public static void AddLogger(Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int> logger, string types)
        {
            types = (types ?? "").ToUpperInvariant();
            lock (_LoggerLock)
            {
                if (types.IndexOf('I') >= 0) _loggersI.Add(logger);
                if (types.IndexOf('W') >= 0) _loggersW.Add(logger);
                if (types.IndexOf('D') >= 0) _loggersD.Add(logger);
                if (types.IndexOf('E') >= 0) _loggersE.Add(logger);
            }
        }
        public static void AddLogger(ILogger logger, string types) => AddLogger(logger.WriteLine, types);

        public static void ClearLoggers()
        {
            lock (_LoggerLock)
            {
                _loggersI.Clear();
                _loggersW.Clear();
                _loggersD.Clear();
                _loggersE.Clear();
            }
        }

        public static void RemoveLogger(Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int> logger)
        {
            lock (_LoggerLock)
            {
                _loggersI.RemoveAll(l => l == logger);
                _loggersW.RemoveAll(l => l == logger);
                _loggersD.RemoveAll(l => l == logger);
                _loggersE.RemoveAll(l => l == logger);
            }
        }
        public static void RemoveLogger(ILogger logger) => RemoveLogger(logger.WriteLine);

        // === 共通: キュー投入（ロック不要） ===
        private static void EnqueueLogItem(Level lv, ConsoleColor fore, ConsoleColor back, string message, object? data, string filename, int line)
        {
            _logBuffer.Enqueue(new LogItem
            {
                Level = lv,
                ForeColor = fore,
                BackColor = back,
                Message = message,
                Data = data,
                Filename = filename,
                LineNumber = line
            });
        }

        // === Flush: ロガー配列のスナップショットを短時間ロックで取得し、ロック外でキューをすべて吐く（超シンプル版） ===
        public static void Flush()
        {
            // ディスパッチ全体を直列化する。
            // ・複数スレッドが同時に Flush しても出力順序が確定する
            // ・コンソールロガーの色設定/解除のレースを防ぐ
            // FileLogger は名前付き Mutex で別途直列化されるため、ここでの直列化による
            // 実質的な並列性の損失はほぼない。
            // ロック順序は常に _FlushLock → _LoggerLock（AddLogger 等は _LoggerLock のみ）なのでデッドロックしない。
            lock (_FlushLock)
            {
                // 1) ロガーのスナップショットを取得（ここだけ短時間ロック）
                List<Action<Level, ConsoleColor, ConsoleColor, string, object?, string, int>> I, W, D, E;
                lock (_LoggerLock)
                {
                    I = _loggersI.ToList();
                    W = _loggersW.ToList();
                    D = _loggersD.ToList();
                    E = _loggersE.ToList();
                }

                // 2) キューが空になるまで吐く
                while (_logBuffer.TryDequeue(out var it))
                {
                    var targets = it.Level switch
                    {
                        Level.Info => I,
                        Level.Warn => W,
                        Level.Debug => D,
                        Level.Error => E,
                        _ => I,
                    };

                    foreach (var logger in targets)
                    {
                        try
                        {
                            logger(it.Level, it.ForeColor, it.BackColor, it.Message, it.Data, it.Filename, it.LineNumber);
                        }
                        catch
                        {
                            // ロガー側の例外は握りつぶす（ログ基盤は落とさない）
                        }
                    }
                }
            }
        }

        // === ログAPI（キュー投入→Buffered を専用ロックで読み→即時出力なら Flush。Flush はロック外） ===
        public static void Info(string message, ConsoleColor color = ConsoleColor_I,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Info, color, ConsoleColor_BgDefault, message, null, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Info(string message, object? data, ConsoleColor color = ConsoleColor_I,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Info, color, ConsoleColor_BgDefault, message, data, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Warn(string message, ConsoleColor color = ConsoleColor_W,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Warn, color, ConsoleColor_BgDefault, message, null, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Warn(string message, object? data, ConsoleColor color = ConsoleColor_W,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Warn, color, ConsoleColor_BgDefault, message, data, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Debug(string message, ConsoleColor color = ConsoleColor_D,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Debug, color, ConsoleColor_BgDefault, message, null, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Debug(string message, object? data, ConsoleColor color = ConsoleColor_D,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Debug, color, ConsoleColor_BgDefault, message, data, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Err(string message, ConsoleColor color = ConsoleColor_E,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Error, color, ConsoleColor_BgDefault, message, null, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Err(string message, object? data, ConsoleColor color = ConsoleColor_E,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            EnqueueLogItem(Level.Error, color, ConsoleColor_BgDefault, message, data, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Err(string message, Exception ex, ConsoleColor color = ConsoleColor_E,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            var sb = new System.Text.StringBuilder();

            var exClassName = ex.GetType().FullName ?? "UnknownException";
            var exMessage = ex.Message;
            var exInnerEx = ex.InnerException != null ? ex.InnerException.ToString() : "(NoInnerException)";
            var exStacktrace = ex.StackTrace ?? "(NoStacktrace)";

            sb.AppendLine($"{message}");
            sb.AppendLine($"Exception: {exClassName}");
            sb.AppendLine($"exMessage: {exMessage}");
            sb.AppendLine($"exInnerEx: {exInnerEx}");
            sb.AppendLine($"exStacktrace: {exStacktrace}");

            EnqueueLogItem(Level.Error, color, ConsoleColor_BgDefault, sb.ToString(), null, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Err(string message, Exception ex, object? data, ConsoleColor color = ConsoleColor_E,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            var sb = new System.Text.StringBuilder();

            var exClassName = ex.GetType().FullName ?? "UnknownException";
            var exMessage = ex.Message;
            var exInnerEx = ex.InnerException != null ? ex.InnerException.ToString() : "(NoInnerException)";
            var exStacktrace = ex.StackTrace ?? "(NoStacktrace)";

            sb.AppendLine($"{message}");
            sb.AppendLine($"Exception: {exClassName}");
            sb.AppendLine($"exMessage: {exMessage}");
            sb.AppendLine($"exInnerEx: {exInnerEx}");
            sb.AppendLine($"exStacktrace: {exStacktrace}");

            EnqueueLogItem(Level.Error, color, ConsoleColor_BgDefault, sb.ToString(), data, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Err(Exception ex, ConsoleColor color = ConsoleColor_E,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            var sb = new System.Text.StringBuilder();

            var exClassName = ex.GetType().FullName ?? "UnknownException";
            var exMessage = ex.Message;
            var exInnerEx = ex.InnerException != null ? ex.InnerException.ToString() : "(NoInnerException)";
            var exStacktrace = ex.StackTrace ?? "(NoStacktrace)";

            sb.AppendLine($"Exception: {exClassName}");
            sb.AppendLine($"exMessage: {exMessage}");
            sb.AppendLine($"exInnerEx: {exInnerEx}");
            sb.AppendLine($"exStacktrace: {exStacktrace}");

            EnqueueLogItem(Level.Error, color, ConsoleColor_BgDefault, sb.ToString(), null, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }

        public static void Err(Exception ex, object? data, ConsoleColor color = ConsoleColor_E,
            [CallerLineNumber] int lineNumber = 0, [CallerFilePath] string filePath = "", [CallerMemberName] string memberName = "")
        {
            var fileName = Path.GetFileName(filePath);
            var sb = new System.Text.StringBuilder();

            var exClassName = ex.GetType().FullName ?? "UnknownException";
            var exMessage = ex.Message;
            var exInnerEx = ex.InnerException != null ? ex.InnerException.ToString() : "(NoInnerException)";
            var exStacktrace = ex.StackTrace ?? "(NoStacktrace)";

            sb.AppendLine($"Exception: {exClassName}");
            sb.AppendLine($"exMessage: {exMessage}");
            sb.AppendLine($"exInnerEx: {exInnerEx}");
            sb.AppendLine($"exStacktrace: {exStacktrace}");

            EnqueueLogItem(Level.Error, color, ConsoleColor_BgDefault, sb.ToString(), data, fileName, lineNumber);

            bool shouldFlush; lock (_BufferedLock) shouldFlush = !_buffered;
            if (shouldFlush) Flush();
        }
    }
}
