using Cupper.Core.Tasks;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Pop3;
using MailKit.Net.Pop3;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Commands.Pop3
{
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
			int received = 0;

			// 受信サイクルは「接続→同期→QUIT」で完結させる（RFC 1939: maildrop はログイン時に固定される
			// ため、接続を保持すると新着が見えない）。スコープ終端の QUIT で新着が次サイクルで確実に見える。
			await using var session = await _owner.BeginSessionAsync(ct).ConfigureAwait(false);

			int total = client.Count;
			var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);

			int skipped = 0;
			for (int i = 0; i < total; i++)
			{
				ct.ThrowIfCancellationRequested();

				// クリック本文取得などの高優先を割り込ませる
				await _owner.DrainHighAsync(ct).ConfigureAwait(false);

				var uid = (i < uids.Count) ? uids[i] : string.Empty;
				_owner.RaiseProgress(_accountName, i + 1, total);

				// uid が既知ならヘッダ取得すら不要でスキップ（最軽量パス）。
				if (!string.IsNullOrEmpty(uid) && _existingUids.Contains(uid))
				{
					skipped++;
					continue;
				}

				try
				{
					var headers = await client.GetMessageHeadersAsync(i, ct).ConfigureAwait(false);
					var email = Pop3Protocol.BuildHeaderEmail(headers, _owner.AccountId, uid);

					// 空UIDL 対策: uid が空でも message_id が既知なら保存済み（空UID行）とみなしスキップする。
					// これをしないと、サーバが UIDL を返さないメッセージが毎サイクル「新規」判定され、
					// message_id で既存行を UPDATE し続ける無限ループになる（受信スキップと保存判定の不一致）。
					// POP3 の性質上、message_id を得るためのヘッダ取得自体は避けられない。
					if (string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(email.MessageId)
						&& _existingMessageIds.Contains(email.MessageId))
					{
						skipped++;
						continue;
					}

					// 原因切り分け用（空UIDL か重複Message-ID か UIDL不安定かを実機ログで断定するため）。
					CpLog.Debug($"[POP3]新規判定(acct={_owner.AccountId}, index={i}, uid=\"{uid}\", messageId=\"{email.MessageId}\")");

					await _onReceived(email).ConfigureAwait(false);
					received++;
				}
				catch (Exception ex)
				{
					// 個々のメール取得失敗は記録して継続（接続レベルの失敗ではない）
					CpLog.Err($"[POP3]メールの受信に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
				}
			}

			CpLog.Debug($"[POP3]受信完了(acct={_owner.AccountId}): 新規 {received} 件 / スキップ {skipped} 件 / サーバー総数 {total} 件");
			return received;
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
			try
			{
				// 先読みも1操作単位＝接続→取得→QUIT で完結（UID→インデックス対応はこのセッション内でのみ有効）。
				await using var session = await _owner.BeginSessionAsync(ct).ConfigureAwait(false);

				var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);
				var uidToIndex = new Dictionary<string, int>(uids.Count);
				for (int i = 0; i < uids.Count; i++) uidToIndex[uids[i]] = i;

				foreach (var t in _targets)
				{
					ct.ThrowIfCancellationRequested();

					// 先読み中もクリック本文取得を優先処理する
					await _owner.DrainHighAsync(stopToken).ConfigureAwait(false);

					if (string.IsNullOrEmpty(t.Uid) || !uidToIndex.TryGetValue(t.Uid, out var index))
						continue;

					try
					{
						// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
						using var raw = await client.GetStreamAsync(index, headersOnly: false, ct).ConfigureAwait(false);
						var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
						var full = await Pop3Protocol.BuildFullEmailAsync(message, _owner.AccountId, t.Uid, originHash).ConfigureAwait(false);
						await _onFetched(t.Id, full).ConfigureAwait(false);
						fetched++;
					}
					catch (OperationCanceledException) { throw; }
					catch (Exception ex)
					{
						CpLog.Err($"[POP3]本文先読みに失敗(acct={_owner.AccountId}, uid={t.Uid}): {ex.Message}", ex);
					}
				}

				CpLog.Debug($"[POP3]本文先読み完了(acct={_owner.AccountId}): {fetched} 件 / 対象 {_targets.Count} 件");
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

				for (bool first = true; ; first = false)
				{
					var end = await RunSessionAsync(client, progress, first, stopToken, ct).ConfigureAwait(false);
					if (end == SessionEnd.Done) break;
					if (end == SessionEnd.Continue) continue;

					if (end == SessionEnd.GiveUp)
					{
						CpLog.Warn($"[POP3]保存期限削除を中断(acct={_owner.AccountId}): 切断が続いたため、残りは次回の受信で処理します。削除済み {progress.Deleted} 件");
						return progress.Deleted;
					}
					CpLog.Warn($"[POP3]保存期限削除の途中で切断されたため、再接続して続けます(acct={_owner.AccountId}): 削除済み {progress.Deleted} 件");
					await Task.Delay(_owner.RetentionReconnectDelay * Math.Max(1, progress.CutsWithoutProgress), ct).ConfigureAwait(false);
				}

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

		private enum SessionEnd { Done, Continue, Reconnect, GiveUp }

		/// <summary>
		/// 1 セッション分（接続→DELE→QUIT）を処理する。DELE は QUIT で初めて確定し、その前に切断されると
		/// すべて取り消されるため（RFC 1939）、一定件数ごとに QUIT する。
		/// </summary>
		private async Task<SessionEnd> RunSessionAsync(Pop3Client client, RetentionProgress progress, bool first, CancellationToken stopToken, CancellationToken ct)
		{
			var marked = new List<string>(); // このセッションで DELE したもの（QUIT で確定）
			string? current = null;
			var end = SessionEnd.Done;
			bool cut = false;

			Pop3Session session;
			try
			{
				session = await _owner.BeginSessionAsync(ct).ConfigureAwait(false);
			}
			// 最初の接続の失敗と認証の拒否は再試行しない（次回の受信に任せる）。
			catch (Exception ex) when (!first && ex is not OperationCanceledException && ex is not MailKit.Security.AuthenticationException)
			{
				CpLog.Warn($"[POP3]保存期限削除の再接続に失敗(acct={_owner.AccountId}): {ex.Message}");
				return progress.RegisterCut(null) ? SessionEnd.Reconnect : SessionEnd.GiveUp;
			}

			await using (session)
			{
				// メッセージ番号はこの接続の間だけ有効。割り込みコマンドが接続し直すと番号がずれ、
				// 別のメールを消すおそれがあるため、接続が替わったら一覧から取り直す。
				int generation = _owner.ConnectionGeneration;
				try
				{
					var uids = await client.GetMessageUidsAsync(ct).ConfigureAwait(false);

					var seen = new HashSet<string>(StringComparer.Ordinal);
					var duplicated = new HashSet<string>(StringComparer.Ordinal);
					foreach (var u in uids)
						if (!seen.Add(u)) duplicated.Add(u);

					// 前の切断で削除が確定しなかった分があれば、先にそれだけを DELE→QUIT で確定する。
					bool pendingOnly = false;
					foreach (var u in seen)
						if (progress.IsSaved(u)) { pendingOnly = true; break; }
					if (pendingOnly) end = SessionEnd.Continue;

					for (int i = 0; i < uids.Count; i++)
					{
						ct.ThrowIfCancellationRequested();
						await _owner.DrainHighAsync(stopToken).ConfigureAwait(false);

						if (_owner.ConnectionGeneration != generation)
						{
							// 接続が替わった＝前の接続の DELE は取り消されている。
							marked.Clear();
							end = SessionEnd.Continue;
							break;
						}

						var uid = uids[i];
						if (!_shouldDelete(uid) || progress.IsFinished(uid)) continue;
						if (pendingOnly && !progress.IsSaved(uid)) continue;

						current = uid;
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
						current = null;

						if (marked.Count >= RetentionProgress.BatchSize)
						{
							end = SessionEnd.Continue;
							break;
						}
					}
				}
				catch (Exception ex) when (!client.IsConnected && ex is not OperationCanceledException)
				{
					CpLog.Warn($"[POP3]保存期限削除中に切断(acct={_owner.AccountId}, uid={current ?? "-"}): {ex.Message}");
					cut = true;
				}

				if (!client.IsConnected) cut = true;
			}
			// DELE の確定（QUIT）は上のセッションスコープの Dispose が行う。

			if (cut)
				return progress.RegisterCut(current) ? SessionEnd.Reconnect : SessionEnd.GiveUp;

			progress.MarkDeleted(marked);
			return end;
		}
	}
}
