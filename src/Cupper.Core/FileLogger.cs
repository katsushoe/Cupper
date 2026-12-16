using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.IO;

namespace Cupper.Core
{

    /// <summary>
    /// ファイルに出力するロガー（プロセス間排他・バックオフなし）
    /// </summary>
    public class FileLogger : CpLog.ILogger
    {
        private const string MUTEX_PREFIX = "Global\\FileLogger_";

        /// <summary>ログ排他 Mutex の取得を諦めるまでの既定待ち時間（ミリ秒）。</summary>
        private const int DEFAULT_MUTEX_WAIT_TIMEOUT_MS = 5000;

        /// <summary>逃がし先ログの上限サイズ（バイト）。誰も見ていないファイルで領域を食わないための歯止め。</summary>
        private const long FALLBACK_MAX_BYTES = 1L * 1024 * 1024;

        private const string FALLBACK_DIR_NAME = "Cupper";
        private const string FALLBACK_FILE_NAME = "filelogger_error.log";

        private readonly string _logDir;
        private readonly string _fileName;

        /// <summary>Mutex 取得のタイムアウトを逃がし先へ記録済みか（0=未記録／1=記録済み）。</summary>
        private int _mutexTimeoutReported;

        /// <summary>ログフルパス</summary>
        public string LogFilePath => Path.Combine(_logDir, _fileName);

        /// <summary>
        /// ログ排他 Mutex の取得を諦めるまでの待ち時間（ミリ秒）。既定 <see cref="DEFAULT_MUTEX_WAIT_TIMEOUT_MS"/>。
        /// ログ1行のために業務処理をハングさせないための上限で、テストで短縮するために変更できる。
        /// </summary>
        public int MutexWaitTimeoutMs { get; set; } = DEFAULT_MUTEX_WAIT_TIMEOUT_MS;

        /// <summary>
        /// ログファイルへ書けなかったときの逃がし先（<c>%TEMP%\Cupper\filelogger_error.log</c>）。
        /// コンソールを持たない GUI アプリでは Console 出力がどこにも現れないため、必ずどこかに痕跡を残す。
        /// 利用者へログ提出を依頼するときの案内先にもなるので公開する。
        /// </summary>
        public static string FallbackLogFilePath => Path.Combine(Path.GetTempPath(), FALLBACK_DIR_NAME, FALLBACK_FILE_NAME);

        public FileLogger(string logDir, string fileName)
        {
            _logDir = logDir;
            _fileName = fileName;
        }

        /// <summary>
        /// 指定ログファイルのプロセス間排他に使う名前付き Mutex 名を返す（診断・テスト用）。
        /// </summary>
        public static string GetMutexName(string logFilePath) => FileMutexRegistry.GetName(logFilePath);

        /// <summary>ログを１行出力（プロセス間排他）</summary>
        public void WriteLine(CpLog.Level lv, ConsoleColor fore, ConsoleColor back, string message, object? data, string filename, int line)
        {
            try
            {
                // 行生成
                message = data == null
                    ? $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {CpLog.LevelMarker(lv)} {message}\t\t\t\t{filename}({line})"
                    : $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {CpLog.LevelMarker(lv)} {message} data={data.ToJson()}\t\t\t\t{filename}({line})";

                Directory.CreateDirectory(_logDir);

                // パスごとのグローバル Mutex を取得→Wait→書き込み→Release
                using var mtx = FileMutexRegistry.Get(LogFilePath);
                bool acquired;
                try
                {
                    // 有限待ち。Global Mutex を握ったまま解放しないプロセスがいても、
                    // ログ1行のために業務処理を永久にハングさせない（取れなければ排他なしで書きに行く）。
                    acquired = mtx.WaitOne(MutexWaitTimeoutMs);
                }
                catch (AbandonedMutexException)
                {
                    // 前所有者が異常終了しただけ。所有権は取得できているので継続して書き込む
                    acquired = true;
                }
                if (!acquired) ReportMutexTimeoutOnce();

                try
                {
                    var opts = new FileStreamOptions
                    {
                        Mode = FileMode.Append,
                        Access = FileAccess.Write,
                        // プロセス間の書き込み排他は上の Mutex で担保する。ここを None にすると
                        // ログを開いているだけのビューア/エディタがいるとき書き込みが失敗し、
                        // その失敗が障害調査を潰す。閲覧中でも書けるよう共有を許す。
                        Share = FileShare.ReadWrite,
                        Options = FileOptions.WriteThrough   // 可能なら書き込みをOSキャッシュ経由せず反映
                    };

                    var enc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

                    using var fs = new FileStream(LogFilePath, opts);
                    using var sw = new StreamWriter(fs, enc);
                    sw.WriteLine(message);
                    sw.Flush();
                    fs.Flush(true); // ディスクまでフラッシュ
                }
                finally
                {
                    if (acquired)
                    {
                        try { mtx.ReleaseMutex(); } catch { /* 2重解放などは無視 */ }
                    }
                }
            }
            catch (Exception ex)
            {
                // ここで CpLog を使うと再帰するので使えない。Console だけだとコンソールを持たない
                // GUI アプリ（WinExe）では出力がどこにも現れず、失敗が完全に消えるため逃がし先へも残す。
                var detail = $"[FileLogger] write failed: {ex.GetType().Name}: {ex.Message}, path={LogFilePath}";
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine(detail);
                Console.ResetColor();
                WriteFallback(detail);
            }
        }

        /// <summary>
        /// Mutex 取得のタイムアウトを逃がし先へ1回だけ記録する。
        /// 握られたままの状態は継続するため、毎回記録すると同じ事象で逃がし先が埋まる。
        /// </summary>
        private void ReportMutexTimeoutOnce()
        {
            if (Interlocked.Exchange(ref _mutexTimeoutReported, 1) != 0) return;
            WriteFallback($"[FileLogger] mutex wait timed out ({MutexWaitTimeoutMs}ms), 排他なしで書き込みを継続します, path={LogFilePath}");
        }

        /// <summary>
        /// ログファイルへ書けなかったときの逃がし先（<see cref="FallbackLogFilePath"/>）へ1行追記する。
        /// ここで失敗しても諦める（CpLog を呼べないうえ、二次障害で本来の処理を壊さないため）。
        /// </summary>
        private static void WriteFallback(string detail)
        {
            try
            {
                var path = FallbackLogFilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                // 失敗が続くと際限なく太るため上限で打ち切る。
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= FALLBACK_MAX_BYTES) return;

                var opts = new FileStreamOptions
                {
                    Mode = FileMode.Append,
                    Access = FileAccess.Write,
                    Share = FileShare.ReadWrite,   // 逃がし先では待たない・衝突で失敗しない
                };

                using var fs = new FileStream(path, opts);
                using var sw = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                sw.WriteLine($"{DateTime.Now:yyyy/MM/dd HH:mm:ss} [E] {detail}");
            }
            catch
            {
                // 逃がし先も書けない場合は諦める（ここから先に通知手段が無い）
            }
        }

        /// <summary>
        /// パスごとに OS 名前付き Mutex を作るための小さなレジストリ
        /// </summary>
        static class FileMutexRegistry
        {
            private static readonly ConcurrentDictionary<string, string> _nameCache = new();

            public static Mutex Get(string path)
            {
                // 最初の引数: initiallyOwned=false（WaitOneで取得）
                return new Mutex(false, GetName(path));
            }

            /// <summary>パスに対応する Mutex 名を返す（Windows のオブジェクト名制限を避けるためハッシュにする）。</summary>
            public static string GetName(string path)
                => _nameCache.GetOrAdd(path, p => MUTEX_PREFIX + Sha1Hex(p));

            private static string Sha1Hex(string s)
            {
                using var sha1 = SHA1.Create();
                var bytes = Encoding.UTF8.GetBytes(s);
                var hash = sha1.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
