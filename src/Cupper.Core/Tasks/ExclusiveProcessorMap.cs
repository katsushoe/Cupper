using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Cupper.Core.Tasks
{
	/// <summary>
	/// リソースキーにつき必ず1インスタンスだけを保持する「排他プロセッサ」マップ。
	/// 例: POP3 = アカウントIDキー、DB writer = DBパスキー。
	/// 同一キーで2本目が生成されることを防ぎ、そのリソースへのアクセスを
	/// 単一プロセッサに直列化する（排他リソースの基本ポリシー）。
	///
	/// 生成は <see cref="System.Lazy{T}"/> によりキーごとに厳密に1回だけ行われる
	/// （競合時に複数生成して一方を捨てる、という事故を防ぐ）。
	/// </summary>
	/// <typeparam name="TKey">リソースを一意に識別するキー。</typeparam>
	/// <typeparam name="TProc">プロセッサ（CupperTask 派生）の型。</typeparam>
	public sealed class ExclusiveProcessorMap<TKey, TProc> : IAsyncDisposable
		where TKey : notnull
		where TProc : CupperTask
	{
		private readonly ConcurrentDictionary<TKey, Lazy<TProc>> _map = new ConcurrentDictionary<TKey, Lazy<TProc>>();

		/// <summary>
		/// キーに対応するプロセッサを取得する。無ければ <paramref name="factory"/> で
		/// 生成して登録する（キーにつき1個・生成は1回だけ）。
		/// </summary>
		public TProc GetOrAdd(TKey key, Func<TKey, TProc> factory)
			=> _map.GetOrAdd(key, k => new Lazy<TProc>(() => factory(k), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

		/// <summary>生成済みなら取得する。</summary>
		public bool TryGet(TKey key, out TProc? proc)
		{
			if (_map.TryGetValue(key, out var lazy) && lazy.IsValueCreated)
			{
				proc = lazy.Value;
				return true;
			}
			proc = null;
			return false;
		}

		/// <summary>現在生成済みのインスタンス一覧。</summary>
		public IReadOnlyCollection<TProc> All
			=> _map.Values.Where(l => l.IsValueCreated).Select(l => l.Value).ToArray();

		/// <summary>生成済みインスタンス数。</summary>
		public int Count => _map.Values.Count(l => l.IsValueCreated);

		/// <summary>全プロセッサを破棄する。</summary>
		public async ValueTask DisposeAsync()
		{
			foreach (var lazy in _map.Values)
			{
				if (lazy.IsValueCreated)
				{
					await lazy.Value.DisposeAsync().ConfigureAwait(false);
				}
			}
			_map.Clear();
		}
	}
}
