namespace Cupper.Core.Tasks
{
	/// <summary>
	/// プロセッサのキューに積む「コマンド」。コマンドパターン＋ベルトコンベア方式の最小単位。
	/// 単一コンシューマ（<see cref="CupperProcessor{TResource}"/>）が逐次 <see cref="ExecuteAsync"/> を呼ぶ。
	/// </summary>
	/// <typeparam name="TResource">実行時に共有される資源（例: POP3 接続 / DB 接続）。</typeparam>
	public interface ICommand<in TResource>
	{
		/// <summary>優先度レーン。</summary>
		CommandPriority Priority { get; }

		/// <summary>モニタ表示・ログ用の名称。</summary>
		string Name { get; }

		/// <summary>共有資源を使ってコマンドを実行する。例外は内部で結果へ伝播させる。</summary>
		Task ExecuteAsync(TResource resource, CancellationToken ct);

		/// <summary>キューが破棄された等で実行できない場合に失敗させる。</summary>
		void Fail(Exception ex);
	}

	/// <summary>
	/// 戻り値つきコマンドの基底。専用コマンドはこれを継承し <see cref="RunAsync"/> に処理を書く。
	/// 結果は <see cref="Completion"/> を await して受け取る。失敗時は結果へ例外を伝播しつつ、
	/// 所属プロセッサの失敗フック（<see cref="OnFault"/>）にも通知する。
	/// </summary>
	/// <typeparam name="TResource">実行時に共有される資源。</typeparam>
	/// <typeparam name="TResult">コマンドの戻り値型。</typeparam>
	public abstract class CommandBase<TResource, TResult> : ICommand<TResource>
	{
		private readonly TaskCompletionSource<TResult> _tcs =
			new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);

		/// <inheritdoc/>
		public abstract string Name { get; }

		/// <inheritdoc/>
		public virtual CommandPriority Priority => CommandPriority.Normal;

		/// <summary>結果待ち用 Task（呼び出し側が await する）。</summary>
		public Task<TResult> Completion => _tcs.Task;

		/// <summary>失敗時にプロセッサの集約処理へ通知するフック（Enqueue 時にプロセッサが設定する）。</summary>
		internal Action<string, Exception>? OnFault { get; set; }

		/// <summary>処理本体。派生クラスで実装する。</summary>
		protected abstract Task<TResult> RunAsync(TResource resource, CancellationToken ct);

		/// <inheritdoc/>
		public async Task ExecuteAsync(TResource resource, CancellationToken ct)
		{
			try
			{
				var result = await RunAsync(resource, ct).ConfigureAwait(false);
				_tcs.TrySetResult(result);
			}
			catch (OperationCanceledException)
			{
				_tcs.TrySetCanceled();
			}
			catch (Exception ex)
			{
				OnFault?.Invoke(Name, ex);
				_tcs.TrySetException(ex);
			}
		}

		/// <inheritdoc/>
		// キュー破棄時の失敗（実質キャンセル）に使うため OnFault には通知しない（ログ汚染防止）。
		public void Fail(Exception ex) => _tcs.TrySetException(ex);
	}

	/// <summary>
	/// デリゲートで振る舞いを与える汎用コマンド（専用クラスを作るほどでない処理向け）。
	/// </summary>
	public sealed class Command<TResource, TResult> : CommandBase<TResource, TResult>
	{
		private readonly string _name;
		private readonly CommandPriority _priority;
		private readonly Func<TResource, CancellationToken, Task<TResult>> _action;

		/// <inheritdoc/>
		public override string Name => _name;

		/// <inheritdoc/>
		public override CommandPriority Priority => _priority;

		public Command(
			string name,
			Func<TResource, CancellationToken, Task<TResult>> action,
			CommandPriority priority = CommandPriority.Normal,
			Action<string, Exception>? onFault = null)
		{
			_name = name;
			_action = action;
			_priority = priority;
			OnFault = onFault;
		}

		/// <inheritdoc/>
		protected override Task<TResult> RunAsync(TResource resource, CancellationToken ct) => _action(resource, ct);
	}
}
