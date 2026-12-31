using Cupper.Core.Tasks;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Pop3;
using MailKit.Net.Pop3;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Commands.Pop3
{
	/// <summary>
	/// 接続と認証だけを行うコマンド。通常優先にして、受信中のセッションには割り込まない
	/// （高優先だと認証済みの接続を共有し、新しい設定での認証を確かめられないため）。
	/// </summary>
	internal sealed class TestConnectionCommand : CommandBase<Pop3Client, bool>
	{
		private readonly Pop3Processor _owner;
		private readonly CancellationToken _callerCt;

		public TestConnectionCommand(Pop3Processor owner, CancellationToken callerCt)
		{
			_owner = owner;
			_callerCt = callerCt;
		}

		public override string Name => "TestConnection";

		protected override async Task<bool> RunAsync(Pop3Client client, CancellationToken stopToken)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			linked.Token.ThrowIfCancellationRequested();
			await using var session = await _owner.BeginSessionAsync(linked.Token).ConfigureAwait(false);
			return true;
		}
	}

	/// <summary>
	/// 指定 UID の本文・添付を取得する高優先コマンド（ユーザーのクリック起因）。見つからなければ null。
	/// </summary>
	internal sealed class FetchBodyCommand : CommandBase<Pop3Client, EmailDTO?>
	{
		private readonly Pop3Processor _owner;
		private readonly string _uid;
		private readonly CancellationToken _callerCt;

		public FetchBodyCommand(Pop3Processor owner, string uid, CancellationToken callerCt)
		{
			_owner = owner;
			_uid = uid;
			_callerCt = callerCt;
		}

		public override string Name => "FetchBody";
		public override CommandPriority Priority => CommandPriority.High;

		protected override async Task<EmailDTO?> RunAsync(Pop3Client client, CancellationToken stopToken)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;
			try
			{
				CpLog.Debug($"[POP3]本文取得開始(acct={_owner.AccountId}, uid={_uid})");
				// 単発実行なら接続→取得→QUIT で完結。受信サイクル中の割り込みなら同一セッションを共有。
				await using var session = await _owner.BeginSessionAsync(ct).ConfigureAwait(false);

				var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);
				int index = uids.IndexOf(_uid);
				if (index < 0)
				{
					CpLog.Warn($"[POP3]本文取得: UID {_uid} がサーバーに見つかりません。");
					return null;
				}

				// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
				// headersOnly:false＝RETR（全文）。TOP（ヘッダのみ）ではハッシュを計算しない規則。
				using var raw = await client.GetStreamAsync(index, headersOnly: false, ct).ConfigureAwait(false);
				var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
				return await Pop3Protocol.BuildFullEmailAsync(message, _owner.AccountId, _uid, originHash).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				CpLog.Err($"[POP3]本文取得に失敗(acct={_owner.AccountId}, uid={_uid}): {ex.Message}", ex);
				return null;
			}
		}
	}

	/// <summary>
	/// サーバの全メッセージのヘッダーを受信し、1件ごとに onReceived へ渡す通常優先コマンド。
	/// 接続・認証エラーは握りつぶさず伝播する（個々のメール取得失敗は継続）。戻り値は新規受信件数。
	/// </summary>
	internal sealed class ReceiveHeadersCommand : CommandBase<Pop3Client, int>
	{
		private readonly Pop3Processor _owner;
		private readonly ISet<string> _existingUids;
		private readonly ISet<string> _existingMessageIds;
		private readonly Func<EmailDTO, Task> _onReceived;
		private readonly string _accountName;

		public ReceiveHeadersCommand(Pop3Processor owner, ISet<string> existingUids, ISet<string> existingMessageIds, Func<EmailDTO, Task> onReceived, string accountName)
		{
			_owner = owner;
			_existingUids = existingUids;
			_existingMessageIds = existingMessageIds;
			_onReceived = onReceived;
			_accountName = accountName;
		}

		public override string Name => "ReceiveHeaders";

		protected override async Task<int> RunAsync(Pop3Client client, CancellationToken ct)
		{
			int received = 0, skipped = 0, total = 0;
			var progress = new TransferProgress();
			var receivedMessageIds = new HashSet<string>(StringComparer.Ordinal); // UID が空のメール用
			bool firstPass = true;

			bool completed = await ResumableTransfer.RunAsync("[POP3]受信", _owner.AccountId, _owner.ReconnectDelay, progress,
				() => _owner.LastSessionCut, PassAsync, ct).ConfigureAwait(false);

			CpLog.Debug($"[POP3]受信{(completed ? "完了" : "中断")}(acct={_owner.AccountId}): 新規 {received} 件 / スキップ {skipped} 件 / サーバー総数 {total} 件");
			return received;

			async Task<bool> PassAsync()
			{
				bool resumed = !firstPass;

				// 受信サイクルは「接続→同期→QUIT」で完結させる（RFC 1939: maildrop はログイン時に固定される
				// ため、接続を保持すると新着が見えない）。スコープ終端の QUIT で新着が次サイクルで確実に見える。
				await using var session = await _owner.BeginSessionAsync(ct).ConfigureAwait(false);
				progress.HasConnected = true;
				firstPass = false;

				// メッセージ番号はこの接続の間だけ有効。
				int generation = _owner.ConnectionGeneration;
				skipped = 0;
				total = client.Count;
				var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);

				for (int i = 0; i < total; i++)
				{
					ct.ThrowIfCancellationRequested();

					// クリック本文取得などの高優先を割り込ませる
					await _owner.DrainHighAsync(ct).ConfigureAwait(false);

					// 割り込みが接続し直すと番号がずれ、別のメールの UID で保存してしまうため、一覧から取り直す。
					if (_owner.ConnectionGeneration != generation) return true;

					var uid = (i < uids.Count) ? uids[i] : string.Empty;
					_owner.RaiseProgress(_accountName, i + 1, total);

					// uid が既知ならヘッダ取得すら不要でスキップ（最軽量パス）。
					if (!string.IsNullOrEmpty(uid) && _existingUids.Contains(uid))
					{
						skipped++;
						continue;
					}
					if (!string.IsNullOrEmpty(uid) && progress.IsFinished(uid)) continue; // 今回受信済み

					progress.Current = string.IsNullOrEmpty(uid) ? null : uid;
					try
					{
						var headers = await client.GetMessageHeadersAsync(i, ct).ConfigureAwait(false);
						var email = Pop3Protocol.BuildHeaderEmail(headers, _owner.AccountId, uid);

						if (string.IsNullOrEmpty(uid))
						{
							// 空UIDL 対策: uid が空でも message_id が既知なら保存済み（空UID行）とみなしスキップする。
							// これをしないと、サーバが UIDL を返さないメッセージが毎サイクル「新規」判定され、
							// message_id で既存行を UPDATE し続ける無限ループになる（受信スキップと保存判定の不一致）。
							// POP3 の性質上、message_id を得るためのヘッダ取得自体は避けられない。
							if (!string.IsNullOrEmpty(email.MessageId) && _existingMessageIds.Contains(email.MessageId))
							{
								skipped++;
								continue;
							}

							// 再接続後のやり直しでは、今回受信済みのもの・受信済みか判別できないもの
							// （message_id も空）は扱わない（二重保存の防止。後者は次回の受信で扱う）。
							if (resumed && (string.IsNullOrEmpty(email.MessageId) || receivedMessageIds.Contains(email.MessageId)))
								continue;
						}

						// 原因切り分け用（空UIDL か重複Message-ID か UIDL不安定かを実機ログで断定するため）。
						CpLog.Debug($"[POP3]新規判定(acct={_owner.AccountId}, index={i}, uid=\"{uid}\", messageId=\"{email.MessageId}\")");

						await _onReceived(email).ConfigureAwait(false);
						received++;
						if (!string.IsNullOrEmpty(uid)) progress.MarkFinished(uid);
						else
						{
							receivedMessageIds.Add(email.MessageId ?? string.Empty);
							progress.MarkAdvanced();
						}
					}
					catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
					{
						// 個々のメール取得失敗は記録して継続（接続レベルの失敗ではない）
						CpLog.Err($"[POP3]メールの受信に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
						if (!string.IsNullOrEmpty(uid)) progress.Skip(uid);
					}
					progress.Current = null;
				}
				return false;
			}
		}
	}

	/// <summary>
	/// 指定 UID 群の本文・添付をまとめて先読みし、1件ごとに onFetched へ渡す通常優先コマンド。戻り値は取得件数。
	/// </summary>
	internal sealed class PrefetchBodiesCommand : CommandBase<Pop3Client, int>
	{
		private readonly Pop3Processor _owner;
		private readonly IReadOnlyList<(long Id, string Uid)> _targets;
		private readonly Func<long, EmailDTO, Task> _onFetched;
		private readonly CancellationToken _callerCt;

		public PrefetchBodiesCommand(Pop3Processor owner, IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken callerCt)
		{
			_owner = owner;
			_targets = targets;
			_onFetched = onFetched;
			_callerCt = callerCt;
		}

		public override string Name => "Prefetch";

		protected override async Task<int> RunAsync(Pop3Client client, CancellationToken stopToken)
		{
			if (_targets == null || _targets.Count == 0) return 0;

			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;

			int fetched = 0;
			var progress = new TransferProgress();
			try
			{
				bool completed = await ResumableTransfer.RunAsync("[POP3]本文先読み", _owner.AccountId, _owner.ReconnectDelay, progress,
					() => _owner.LastSessionCut, PassAsync, ct).ConfigureAwait(false);

				CpLog.Debug($"[POP3]本文先読み{(completed ? "完了" : "中断")}(acct={_owner.AccountId}): {fetched} 件 / 対象 {_targets.Count} 件");
			}
			catch (OperationCanceledException)
			{
				CpLog.Debug($"[POP3]本文先読みを中断(acct={_owner.AccountId}): 取得済み {fetched} 件");
			}
			catch (Exception ex)
			{
				CpLog.Err($"[POP3]本文先読みの処理に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
			}
			return fetched;

			async Task<bool> PassAsync()
			{
				// 先読みも1操作単位＝接続→取得→QUIT で完結（UID→インデックス対応はこのセッション内でのみ有効）。
				await using var session = await _owner.BeginSessionAsync(ct).ConfigureAwait(false);
				progress.HasConnected = true;
				int generation = _owner.ConnectionGeneration;

				var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);
				var uidToIndex = new Dictionary<string, int>(uids.Count);
				for (int i = 0; i < uids.Count; i++) uidToIndex[uids[i]] = i;

				foreach (var t in _targets)
				{
					ct.ThrowIfCancellationRequested();

					// 先読み中もクリック本文取得を優先処理する
					await _owner.DrainHighAsync(stopToken).ConfigureAwait(false);

					// 割り込みが接続し直すと番号がずれ、別のメールの本文を保存してしまうため、一覧から取り直す。
					if (_owner.ConnectionGeneration != generation) return true;

					var key = t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
					if (string.IsNullOrEmpty(t.Uid) || progress.IsFinished(key))
						continue;

					if (!uidToIndex.TryGetValue(t.Uid, out var index))
					{
						CpLog.Warn($"[POP3]本文先読み: メールがサーバーに見つかりません(acct={_owner.AccountId}, uid={t.Uid})。");
						progress.Skip(key);
						continue;
					}

					progress.Current = key;
					try
					{
						// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
						using var raw = await client.GetStreamAsync(index, headersOnly: false, ct).ConfigureAwait(false);
						var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
						var full = await Pop3Protocol.BuildFullEmailAsync(message, _owner.AccountId, t.Uid, originHash).ConfigureAwait(false);
						await _onFetched(t.Id, full).ConfigureAwait(false);
						fetched++;
						progress.MarkFinished(key);
					}
					catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
					{
						CpLog.Err($"[POP3]本文先読みに失敗(acct={_owner.AccountId}, uid={t.Uid}): {ex.Message}", ex);
						progress.Skip(key);
					}
					progress.Current = null;
				}
				return false;
			}
		}
	}

	/// <summary>
	/// 保存期限切れメールをサーバから削除する通常優先コマンド。削除前に saveBeforeDelete で
	/// 本文・添付を保存させてから DELE する。戻り値は削除件数。
	/// </summary>
	internal sealed class ApplyRetentionCommand : CommandBase<Pop3Client, int>
	{
		private readonly Pop3Processor _owner;
		private readonly Func<string, bool> _shouldDelete;
		private readonly Func<EmailDTO, Task> _saveBeforeDelete;
		private readonly CancellationToken _callerCt;

		public ApplyRetentionCommand(Pop3Processor owner, Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveBeforeDelete, CancellationToken callerCt)
		{
			_owner = owner;
			_shouldDelete = shouldDelete;
			_saveBeforeDelete = saveBeforeDelete;
			_callerCt = callerCt;
		}

		public override string Name => "ApplyRetention";

		protected override async Task<int> RunAsync(Pop3Client client, CancellationToken stopToken)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;

			var progress = new RetentionProgress();
			try
			{
				CpLog.Debug($"[POP3]保存期限処理開始(acct={_owner.AccountId})");

				await ResumableTransfer.RunAsync("[POP3]保存期限削除", _owner.AccountId, _owner.ReconnectDelay, progress,
					() => _owner.LastSessionCut, () => RunSessionAsync(client, progress, stopToken, ct), ct).ConfigureAwait(false);

				CpLog.Debug($"[POP3]保存期限削除(acct={_owner.AccountId}): {progress.Deleted} 件をサーバから削除しました。");
			}
			catch (OperationCanceledException)
			{
				CpLog.Debug($"[POP3]保存期限処理を中断(acct={_owner.AccountId}): 削除済み {progress.Deleted} 件");
			}
			catch (Exception ex)
			{
				CpLog.Err($"[POP3]保存期限削除の処理に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
			}
			return progress.Deleted;
		}

		/// <summary>
		/// 1 セッション分（接続→DELE→QUIT）を処理する。DELE は QUIT で初めて確定し、その前に切断されると
		/// すべて取り消されるため（RFC 1939）、一定件数ごとに QUIT する。
		/// </summary>
		/// <returns>続きがあれば true（次のセッションで処理する）。</returns>
		private async Task<bool> RunSessionAsync(Pop3Client client, RetentionProgress progress, CancellationToken stopToken, CancellationToken ct)
		{
			var marked = new List<string>(); // このセッションで DELE したもの（QUIT で確定）
			bool more = false;

			await using (await _owner.BeginSessionAsync(ct).ConfigureAwait(false))
			{
				progress.HasConnected = true;

				// メッセージ番号はこの接続の間だけ有効。割り込みコマンドが接続し直すと番号がずれ、
				// 別のメールを消すおそれがあるため、接続が替わったら一覧から取り直す。
				int generation = _owner.ConnectionGeneration;
				var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);

				var seen = new HashSet<string>(StringComparer.Ordinal);
				var duplicated = new HashSet<string>(StringComparer.Ordinal);
				foreach (var u in uids)
					if (!seen.Add(u)) duplicated.Add(u);

				// 前の切断で削除が確定しなかった分があれば、先にそれだけを DELE→QUIT で確定する。
				bool pendingOnly = false;
				foreach (var u in seen)
					if (progress.IsSaved(u)) { pendingOnly = true; break; }
				more = pendingOnly;

				for (int i = 0; i < uids.Count; i++)
				{
					ct.ThrowIfCancellationRequested();
					await _owner.DrainHighAsync(stopToken).ConfigureAwait(false);

					// 接続が替わった＝前の接続の DELE は取り消されている。
					if (_owner.ConnectionGeneration != generation) return true;

					var uid = uids[i];
					if (!_shouldDelete(uid) || progress.IsFinished(uid)) continue;
					if (pendingOnly && !progress.IsSaved(uid)) continue;

					progress.Current = uid;
					try
					{
						// 保存済みなら取り直さない。UID が重複するメールは中身が別の可能性があるため必ず保存する。
						if (!progress.IsSaved(uid) || duplicated.Contains(uid))
						{
							// 削除前に本文・添付をフル取得してローカル保存（消失防止）。
							// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
							using var raw = await client.GetStreamAsync(i, headersOnly: false, ct).ConfigureAwait(false);
							var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
							var full = await Pop3Protocol.BuildFullEmailAsync(message, _owner.AccountId, uid, originHash).ConfigureAwait(false);
							await _saveBeforeDelete(full).ConfigureAwait(false);
							progress.MarkSaved(uid);
						}

						await client.DeleteMessageAsync(i, ct).ConfigureAwait(false);
						marked.Add(uid);
					}
					catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
					{
						// このメールだけの失敗。サーバには残し、次のメールへ進む。
						CpLog.Err($"[POP3]保存期限削除に失敗(acct={_owner.AccountId}, uid={uid}): {ex.Message}", ex);
						progress.Skip(uid);
					}
					progress.Current = null;

					if (marked.Count >= RetentionProgress.BatchSize)
					{
						more = true;
						break;
					}
				}
			}
			// DELE の確定（QUIT）は上のセッションスコープの Dispose が行う。

			if (_owner.LastSessionCut)
				throw new IOException("削除を確定する前に切断されました。");
			progress.MarkDeleted(marked);
			return more;
		}
	}
}
