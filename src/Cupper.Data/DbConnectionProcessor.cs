using Cupper.Core.Tasks;

namespace Cupper.Data
{
	/// <summary>
	/// 1つの DB 接続（<see cref="OpenedConnection"/>）を所有し、その接続上でコマンドを
	/// 単一コンシューマで逐次実行する基底プロセッサ。writer / reader はこれを継承し、
	/// 「どの接続を所有するか（書き込み用/読み取り用）と何本持つか」だけが異なる。
	///
	/// ・接続はコマンド実行直前に遅延生成し、アイドルタイムアウトでクローズ（次コマンドで再接続）。
	/// ・接続は単一コンシューマからのみ参照されるため、スレッド間共有による破壊は起きない。
	/// </summary>
	public abstract class DbConnectionProcessor : CupperProcessor<OpenedConnection>
	{
		private readonly ConnectionProvider _provider;
		private OpenedConnection? _conn;

		protected DbConnectionProcessor(string name, ConnectionProvider provider) : base(name)
		{
			_provider = provider;
			Start();
		}

		/// <inheritdoc/>
		// コマンド実行直前に接続が「開いている」ことを保証する（閉じていれば開き直す）。
		// トランザクションは接続を借用するだけになり Commit/Rollback で共有接続を閉じないため、
		// 通常はここで開いたまま再利用される（毎コマンドの再オープン・PRAGMA 再適用は起きない）。
		// この再オープンはアイドルタイムアウトや外的なクローズに備えた保険。単一コンシューマなので競合もない。
		protected override OpenedConnection Resource
		{
			get
			{
				if (_conn == null || !IsOpen(_conn))
				{
					_conn?.Dispose();
					_conn = new OpenedConnection(_provider.GetConnection());
				}
				return _conn;
			}
		}

		private static bool IsOpen(OpenedConnection conn)
		{
			if (!conn.IsOpen) return false;
			try { return conn.Connection.State == System.Data.ConnectionState.Open; }
			catch { return false; }
		}

		/// <inheritdoc/>
		protected override Task OnIdleAsync()
		{
			_conn?.Dispose();
			_conn = null;
			return Task.CompletedTask;
		}

		/// <inheritdoc/>
		public override async ValueTask DisposeAsync()
		{
			await base.DisposeAsync().ConfigureAwait(false);
			_conn?.Dispose();
			_conn = null;
		}
	}
}
