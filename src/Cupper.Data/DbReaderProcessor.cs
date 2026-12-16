namespace Cupper.Data
{
	/// <summary>
	/// 読み取り専用の接続を1つ所有する reader プロセッサ。WAL により writer と並行に動作でき、
	/// <see cref="Cupper.Core.Tasks.PooledProcessorMap{TKey,TProc}"/> で複数本プールして読み取りを並列化できる。
	/// 読み取りコマンドの実行者がこの接続を所有するため、呼び出し側（受信タスク等）は接続を持たなくてよい。
	/// </summary>
	public sealed class DbReaderProcessor : DbConnectionProcessor
	{
		public DbReaderProcessor(string name, ConnectionProvider provider) : base(name, provider)
		{
		}

		/// <inheritdoc/>
		protected override string Kind => "DbReader";
	}
}
