using System.Collections.Concurrent;

namespace Cupper.Core.Tasks
{
	/// <summary>
	/// コマンドキューを単一コンシューマで逐次消費する「Cupperプロセッサ」の基底。
	/// 所有する共有資源 <typeparamref name="TResource"/>（POP3 接続 / DB 接続など）に対して
	/// コマンドを順番に実行する。複数スレッドからの同時アクセスによる資源競合を防ぐ。
	///
	/// 設計（既存 Pop3Processor の汎用化）:
	/// ・高 / 通常の2レーン優先キュー（<see cref="ConcurrentQueue{T}"/>）＋ <see cref="SemaphoreSlim"/> 信号。
	///   投入1件につき信号を1回 Release、取り出し1件につき1回消費し、件数とトークン数を一致させる。
	/// ・一定時間コマンドが無ければ <see cref="OnIdleAsync"/> で資源を解放（次コマンドで再取得）。
	/// ・長時間コマンドの合間に <see cref="DrainHighPriorityAsync"/> で高優先を割り込み実行できる。
	/// ・<see cref="Enqueue{TResult}"/> は結果待ち（await する）、<see cref="Post{TResult}"/> は投げっぱなし
	///   （結果不要・スループット優先）。いずれの失敗も基底の OnFailure に集約される。
	/// </summary>
	/// <typeparam name="TResource">プロセッサが所有・共有する資源。</typeparam>
	public abstract class CupperProcessor<TResource> : CupperTask
	{
		private readonly ConcurrentQueue<ICommand<TResource>> _highQ = new ConcurrentQueue<ICommand<TResource>>();
		private readonly ConcurrentQueue<ICommand<TResource>> _normalQ = new ConcurrentQueue<ICommand<TResource>>();
		private readonly SemaphoreSlim _signal = new SemaphoreSlim(0);

		private volatile ICommand<TResource>? _current;

		protected CupperProcessor(string name) : base(name)
		{
		}

		/// <summary>未処理のキュー残件数（高+通常レーン＋実行中1件）。</summary>
		public override int PendingCount => _highQ.Count + _normalQ.Count + (_current != null ? 1 : 0);

		/// <inheritdoc/>
		protected override string Kind => "Processor";

		/// <summary>アイドルと判定するまでの無コマンド時間。既定 5 分。</summary>
		protected virtual TimeSpan IdleTimeout => TimeSpan.FromMinutes(5);

		/// <summary>
		/// 所有する共有資源（接続など）。遅延生成・再生成は派生の責務。
		/// 毎コマンドの実行直前にこのプロパティ経由で取得される。
		/// </summary>
		protected abstract TResource Resource { get; }

		/// <summary>アイドルタイムアウト時・ループ終了時の後始末（接続切断など）。</summary>
		protected virtual Task OnIdleAsync() => Task.CompletedTask;

		/// <summary>
		/// コマンドをキューに積み、結果待ち Task を返す（パターンA: 結果や完了が必要なとき）。
		/// 投下自体は同期・即時で、返る Task は「実行完了（結果）」を表す。
		/// </summary>
		public Task<TResult> Enqueue<TResult>(string name, Func<TResource, CancellationToken, Task<TResult>> action, CommandPriority priority = CommandPriority.Normal)
		{
			return EnqueueCore(new Command<TResource, TResult>(name, action, priority, OnFailure));
		}

		/// <summary>
		/// 専用コマンドクラス（<see cref="CommandBase{TResource,TResult}"/> 派生）を積み、結果待ち Task を返す。
		/// </summary>
		public Task<TResult> Enqueue<TResult>(CommandBase<TResource, TResult> command)
		{
			command.OnFault = OnFailure;
			return EnqueueCore(command);
		}

		// 投入の共通処理。停止（DisposeAsync）との競合を「チェック → 投入 → 再チェック」で処理する。
		// 最初のチェック通過後に DisposeAsync がキューを掃き出し切ると、その後に積まれたコマンドは
		// 誰にも処理されず呼び出し元が永久に待つ。投入後に停止を再チェックして自ら失敗させることで、
		// どの順序で競合しても Completion が必ず完了する（既に実行/掃き出し済みなら
		// TrySetException が no-op になるだけで二重完了の害はない）。
		private Task<TResult> EnqueueCore<TResult>(CommandBase<TResource, TResult> command)
		{
			if (StopToken.IsCancellationRequested)
			{
				command.Fail(new InvalidOperationException($"プロセッサ '{Name}' は停止しています。"));
				return command.Completion;
			}

			(command.Priority == CommandPriority.High ? _highQ : _normalQ).Enqueue(command);

			try
			{
				_signal.Release();
			}
			catch (ObjectDisposedException)
			{
				// DisposeAsync 完了後の投入（競合）。下の再チェックで必ず Fail する。
			}

			if (StopToken.IsCancellationRequested)
			{
				command.Fail(new OperationCanceledException($"プロセッサ '{Name}' 停止"));
			}

			return command.Completion;
		}

		/// <summary>
		/// 専用コマンドクラスを積むが結果は待たない（パターンB）。失敗は基底の OnFailure に集約される。
		/// </summary>
		public void Post<TResult>(CommandBase<TResource, TResult> command)
		{
			var completion = Enqueue(command);
			_ = completion.ContinueWith(
				static t => { _ = t.Exception; },
				TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
		}

		/// <summary>
		/// コマンドをキューに積むが結果は待たない（パターンB: 投げっぱなし・スループット優先）。
		/// 失敗は基底の OnFailure に集約（ログ・履歴・<see cref="CupperTask.Failed"/> 通知）される。
		/// </summary>
		public void Post<TResult>(string name, Func<TResource, CancellationToken, Task<TResult>> action, CommandPriority priority = CommandPriority.Normal)
		{
			var completion = Enqueue(name, action, priority);

			// 失敗は OnFailure で処理済み。未観測タスク例外の昇格を防ぐため例外を観測しておく。
			_ = completion.ContinueWith(
				static t => { _ = t.Exception; },
				TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
		}

		/// <inheritdoc/>
		protected override async Task RunLoopAsync()
		{
			try
			{
				while (!StopToken.IsCancellationRequested)
				{
					var cmd = await TakeNextAsync().ConfigureAwait(false);
					if (cmd == null) continue;

					_current = cmd;
					State = CupperTaskState.Running;

					// 資源取得（接続オープン等）の失敗はコマンドの失敗として待機側へ返し、ループは継続する。
					// ここで例外を突き抜けさせるとプロセッサが Faulted で永久停止し、
					// 実行中・投入済みの全コマンドの待機側が完了しないままハングする。
					if (!TryGetResource(cmd, out var resource))
					{
						_current = null;
						continue;
					}

					await cmd.ExecuteAsync(resource, StopToken).ConfigureAwait(false);

					_current = null;
					OnCommandProcessed();
				}
			}
			finally
			{
				await OnIdleAsync().ConfigureAwait(false);
			}
		}

		// 1件取り出す（高優先 → 通常）。両レーン空のままアイドルタイムアウトしたら資源解放。
		private async Task<ICommand<TResource>?> TakeNextAsync()
		{
			bool got;
			try
			{
				got = await _signal.WaitAsync(IdleTimeout, StopToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return null; // 停止
			}

			if (!got)
			{
				// アイドル：資源を解放（次コマンドで再取得）
				State = CupperTaskState.Idle;
				await OnIdleAsync().ConfigureAwait(false);
				return null;
			}

			if (_highQ.TryDequeue(out var h)) return h;
			if (_normalQ.TryDequeue(out var n)) return n;
			return null; // 想定外（トークンとアイテムの不整合時のみ）
		}

		/// <summary>
		/// 長時間コマンドの途中で、溜まっている高優先コマンドを同一資源で先に処理する。
		/// 派生のコマンド実装からループ内で呼び出す。
		/// </summary>
		protected async Task DrainHighPriorityAsync(CancellationToken ct)
		{
			while (_highQ.TryDequeue(out var hc))
			{
				_signal.Wait(0); // 取り出した分のトークンを消費してカウントを整合させる
				if (!TryGetResource(hc, out var resource)) continue;
				await hc.ExecuteAsync(resource, ct).ConfigureAwait(false);
				OnCommandProcessed();
			}
		}

		// Resource ゲッター（派生の遅延接続など）の例外を「そのコマンドの失敗」に変換する。
		private bool TryGetResource(ICommand<TResource> cmd, out TResource resource)
		{
			try
			{
				resource = Resource;
				return true;
			}
			catch (Exception ex)
			{
				OnFailure(cmd.Name, ex);
				cmd.Fail(ex);
				resource = default!;
				return false;
			}
		}

		/// <inheritdoc/>
		public override TaskMonitorSnapshot GetSnapshot()
		{
			return base.GetSnapshot() with
			{
				HighQueueDepth = _highQ.Count,
				NormalQueueDepth = _normalQ.Count,
				CurrentCommand = _current?.Name,
			};
		}

		/// <inheritdoc/>
		public override async ValueTask DisposeAsync()
		{
			RequestStop();
			_signal.Release(); // 待機中のコンシューマを起こす

			await base.DisposeAsync().ConfigureAwait(false);

			// 未処理のコマンドは失敗させて待機側を解放する（キャンセル相当：OnFailure には通さない）
			while (_highQ.TryDequeue(out var c)) c.Fail(new OperationCanceledException($"プロセッサ '{Name}' 停止"));
			while (_normalQ.TryDequeue(out var c)) c.Fail(new OperationCanceledException($"プロセッサ '{Name}' 停止"));

			_signal.Dispose();
		}
	}
}
