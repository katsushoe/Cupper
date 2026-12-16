using System;
using System.IO;

namespace Cupper.Data
{
    /// <summary>
    /// メールDB（cupper_mail.db）の配置先解決と接続提供。
    /// 配置は <c>$ROOT\DB</c>（バックエンドが単独所有）。バックエンド・CLI・各フロントで共通。
    /// ドメイン評判DB（reputation.db）は Pro（CupperStorm）管理（$ROOT\Storm\DB）で、本クラスの対象外。
    /// </summary>
    public class MailDbConnection
    {
        /// <summary>メールDB の配置先（$ROOT\DB）。</summary>
        private static string DbDir => Cupper.Core.CupperHome.For(Cupper.Core.CupperHome.Db);

        // 配置先は起動後に確定するため Lazy で遅延初期化する
        private static readonly Lazy<ConnectionProvider> _provider =
            new Lazy<ConnectionProvider>(() => new ConnectionProvider(ConnectionString));

        public static ConnectionProvider Provider
        {
            get { return _provider.Value; }
        }

        public static string ConnectionString
        {
            get { return $"Data Source={MailDbFilePath};"; }
        }

        /// <summary>メールDB ファイルのパス。環境変数 CUPPER_MAILDB（絶対パス）があればそれを使い、
        /// 無ければ従来どおり $ROOT\DB\cupper_mail.db。DB切り替え（再起動方式）で使う。</summary>
        public static string MailDbFilePath
        {
            get
            {
                var overridePath = Environment.GetEnvironmentVariable("CUPPER_MAILDB");
                if (!string.IsNullOrWhiteSpace(overridePath))
                    return overridePath.Trim();
                return Path.Combine(DbDir, "cupper_mail.db");
            }
        }

        public static Transaction BeginTransaction()
        {
            var connection = _provider.Value.GetConnection();
            return new Transaction(connection);
        }

        public static OpenedConnection OpenConnection()
        {
            var connection = _provider.Value.GetConnection();
            return new OpenedConnection(connection);
        }
    }
}
