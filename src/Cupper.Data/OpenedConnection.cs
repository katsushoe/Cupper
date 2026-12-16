using System;
using System.Data.Common;

namespace Cupper.Data
{
	public class OpenedConnection : IDisposable
	{
		private DbConnection? _connection;

		// この接続を自分で所有するか。false（借用）のときは、開かない・PRAGMA を張らない・閉じない。
		// トランザクションが所有者（ベルト等）の共有接続を借りる場合に使い、所有者のライフサイクルを壊さない。
		private readonly bool _ownsConnection;

		public bool IsOpen => _connection != null;

		public DbConnection Connection => _connection ?? throw new InvalidOperationException("Transaction has already been disposed.");

		/// <summary>接続を所有して開く（新規接続用）。Close/Dispose で接続を閉じる。</summary>
		public OpenedConnection(DbConnection connection) : this(connection, ownsConnection: true)
		{
		}

		/// <param name="ownsConnection">
		/// true: 渡された接続を開き PRAGMA を適用、Close/Dispose で閉じる（所有）。
		/// false: 既に開いている共有接続を借用する。開かず・PRAGMA も張らず・閉じない（所有者は別にいる）。
		/// </param>
		protected OpenedConnection(DbConnection connection, bool ownsConnection)
		{
			_connection = connection;
			_ownsConnection = ownsConnection;
			if (ownsConnection)
			{
				_connection.Open();
				ApplyPragmas(_connection);
			}
		}

		/// <summary>
		/// WAL ファイル（<c>-wal</c>）をチェックポイント後に切り詰める上限（バイト）。64MB。
		/// SQLite の既定は -1（無制限）で、一度大きなトランザクションで伸びた WAL は縮まない
		/// （空きは再利用されるだけで OS へ返らない）。実機で 157MB まで肥大した実測がある（2026-07-29）。
		/// 通常運用の WAL は数 MB で推移するため、一括受信・マイグレーションの一時的な伸びは吸収しつつ
		/// 常態化させない水準として 64MB を採る（0 は毎回最小まで切り詰めるが再拡張のコストが増える）。
		/// </summary>
		private const long WalSizeLimitBytes = 64L * 1024 * 1024;

		/// <summary>
		/// 大量書き込み（メール一括受信）を高速化するための PRAGMA を設定する。
		/// - journal_mode=WAL: 書き込みと読み取りの並行性を高める
		/// - synchronous=NORMAL: コミットごとの fsync を減らす（WAL では電源断時もDB整合性は保たれる）
		/// - journal_size_limit: チェックポイント後に WAL ファイルを切り詰める（バックアップ容量・起動時の読み取りコスト対策）
		///
		/// 接続を所有しない外部（別アセンブリのスキーマ初期化など）からも呼べるよう公開している。
		/// 同じ DB へ別経路で接続したときに PRAGMA の値が食い違わないよう、値の正本をここ 1 箇所に保つのが目的。
		/// private へ戻すと、呼び出し側が値を書き写して二重管理に戻るため戻さないこと。
		/// </summary>
		/// <param name="connection">開いている接続。閉じた接続を渡すと PRAGMA は適用されない（警告ログのみ）。</param>
		public static void ApplyPragmas(DbConnection connection)
		{
			try
			{
				// journal_mode=WAL は「設定後の実モード」を1行返す。ExecuteNonQuery だと握り潰され、
				// WAL 化に失敗して別モード（delete 等）へ黙って落ちても気づけない。戻り値を検証して可視化する。
				string mode;
				using (var cmd = connection.CreateCommand())
				{
					cmd.CommandText = "PRAGMA journal_mode=WAL;";
					mode = Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
				}
				if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
					CpLog.Warn($"WAL モードを有効化できませんでした（現在: '{mode}'）。書き込みと読み取りの並行性が低下します（ネットワークドライブ等が原因の可能性）。");

				// journal_size_limit は接続ごとの設定（DB ファイルへは永続化されない）。値は内部定数のみを埋め込む。
				using (var cmd = connection.CreateCommand())
				{
					cmd.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;"
						+ FormattableString.Invariant($" PRAGMA journal_size_limit={WalSizeLimitBytes};");
					cmd.ExecuteNonQuery();
				}
			}
			catch (Exception ex)
			{
				CpLog.Warn($"PRAGMA の設定に失敗しました: {ex.Message}");
			}
		}

		public Transaction BeginTransaction()
		{
			if (_connection == null)
			{
				throw new InvalidOperationException("Transaction has already been disposed.");
			}
			// この接続はこの OpenedConnection が所有する。トランザクションは接続を「借用」し、
			// Commit/Rollback/Dispose で共有接続を閉じない。借用しないと Commit ごとに接続が閉じ、
			// 呼び出し側（ベルト）が毎回開き直す churn（PRAGMA 再適用・WAL チェックポイント）になる。
			return new Transaction(_connection, beginImmediately: true, ownsConnection: false);
		}

		public DbCommand CreateCommand()
		{
			if (_connection == null)
			{
				throw new InvalidOperationException("Transaction has already been disposed.");
			}
			return _connection.CreateCommand();
		}

		protected void Close()
		{
			if (_connection != null)
			{
				// 借用接続は閉じない（所有者が管理する）。参照だけ手放す。
				if (_ownsConnection) _connection.Close();
				_connection = null;
			}
		}

		public virtual void Dispose()
		{
			if (_connection != null)
			{
				// 借用接続は破棄しない（所有者が管理する）。参照だけ手放す。
				if (_ownsConnection) _connection.Dispose();
				_connection = null;
			}
		}
	}
}
