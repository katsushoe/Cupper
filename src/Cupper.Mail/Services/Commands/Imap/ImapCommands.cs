using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Imap;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Commands.Imap
{
	/// <summary>
	/// IMAP UID の保存形式。IMAP の UID は同一メールボックス・同一 UIDVALIDITY の間でしか有効でない
	/// （RFC 3501）ため、DB には "mailbox:uidvalidity:uid" 形式で保存し、照合・取得時にメールボックス名
	/// または UIDVALIDITY が現在値と異なる UID を無効として扱う。メールボックス名を含めるのは、
	/// INBOX と Sent/Trash/Junk（複数フォルダ対応）とで UID 空間が別なため、同じ UIDVALIDITY・UID の
	/// 組み合わせが偶然一致しても別メールを指してしまう衝突を防ぐため。ここでの「メールボックス名」は
	/// サーバ側の実パス（"[Gmail]/Sent Mail" 等）ではなく、呼び出し側が渡す論理名
	/// （"INBOX"／<see cref="EnumImapSystemFolder"/> の名前）で統一する。
	/// 旧形式（"uidvalidity:uid" のみ、または uid のみ）は複数フォルダ対応より前は INBOX しか
	/// 扱っていなかったため、メールボックス名が無い場合は INBOX とみなして従来どおり許容する。
	/// </summary>
	internal static class ImapUid
	{
		internal static string Format(string mailbox, uint validity, UniqueId uid) => $"{mailbox}:{validity}:{uid.Id}";

		internal static bool TryParse(string s, string mailbox, uint currentValidity, out UniqueId uid)
		{
			uid = UniqueId.Invalid;
			if (string.IsNullOrEmpty(s)) return false;

			// "mailbox:uidvalidity:uid"（新形式）／"uidvalidity:uid"・"uid"（旧形式・INBOX 専用）を
			// 判別する。区切りが2個なら新形式、1個以下なら旧形式（先頭がメールボックス名を持たない）。
			var parts = s.Split(':');
			string rest;
			if (parts.Length >= 3)
			{
				var savedMailbox = string.Join(":", parts[..^2]); // メールボックス名自体に ':' を含む可能性への保険
				if (!string.Equals(savedMailbox, mailbox, StringComparison.Ordinal))
					return false; // 別メールボックスの UID は別メールを指し得るため使用しない
				rest = string.Join(":", parts[^2..]);
			}
			else
			{
				// 旧形式は INBOX のみが対象だった。INBOX 以外からの問い合わせでは救済しない。
				if (!string.Equals(mailbox, "INBOX", StringComparison.Ordinal)) return false;
				rest = s;
			}

			int sep = rest.IndexOf(':');
			if (sep >= 0)
			{
				if (!uint.TryParse(rest.AsSpan(0, sep), out var validity) || validity != currentValidity)
					return false; // UIDVALIDITY 不一致 → この UID は別メールを指し得るため使用しない
				rest = rest.Substring(sep + 1);
			}

			if (uint.TryParse(rest, out var id) && id != 0)
			{
				uid = new UniqueId(id);
				return true;
			}
			return false;
		}
	}

	/// <summary>
	/// 指定 UID の本文・添付を取得する高優先コマンド（ユーザーのクリック起因）。見つからなければ null。
	/// </summary>
	internal sealed class ImapFetchBodyCommand : CommandBase<ImapClient, EmailDTO?>
	{
		private readonly ImapProcessor _owner;
		private readonly string _uid;
		private readonly CancellationToken _callerCt;

		public ImapFetchBodyCommand(ImapProcessor owner, string uid, CancellationToken callerCt)
		{
			_owner = owner;
			_uid = uid;
			_callerCt = callerCt;
		}

		public override string Name => "ImapFetchBody";
		public override CommandPriority Priority => CommandPriority.High;

		protected override async Task<EmailDTO?> RunAsync(ImapClient client, CancellationToken stopToken)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;
			try
			{
				CpLog.Debug($"[IMAP4]本文取得開始(acct={_owner.AccountId}, uid={_uid})");
				var inbox = await _owner.EnsureInboxAsync(ct).ConfigureAwait(false);

				if (!ImapUid.TryParse(_uid, "INBOX", inbox.UidValidity, out var uid))
				{
					CpLog.Warn($"[IMAP4]本文取得: UID {_uid} が無効です（UIDVALIDITY 変更または不正値）。次回受信での再同期後に取得してください。");
					return null;
				}

				// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
				using var raw = await inbox.GetStreamAsync(uid, ct).ConfigureAwait(false);
				var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
				return await ImapProtocol.BuildFullEmailAsync(message, _owner.AccountId, _uid, originHash).ConfigureAwait(false);
			}
			catch (MessageNotFoundException)
			{
				CpLog.Warn($"[IMAP4]本文取得: UID {_uid} がサーバーに見つかりません。");
				return null;
			}
			catch (Exception ex)
			{
				CpLog.Err($"[IMAP4]本文取得に失敗(acct={_owner.AccountId}, uid={_uid}): {ex.Message}", ex);
				return null;
			}
		}

	}

	/// <summary>
	/// INBOX の全メッセージのヘッダーを受信し、1件ごとに onReceived へ渡す通常優先コマンド。
	/// 接続・認証エラーは握りつぶさず伝播する（個々のメール取得失敗は継続）。戻り値は新規受信件数。
	/// </summary>
	internal sealed class ImapReceiveHeadersCommand : CommandBase<ImapClient, int>
	{
		private readonly ImapProcessor _owner;
		private readonly ISet<string> _existingUids;
		private readonly Func<EmailDTO, Task> _onReceived;
		private readonly string _accountName;

		public ImapReceiveHeadersCommand(ImapProcessor owner, ISet<string> existingUids, Func<EmailDTO, Task> onReceived, string accountName)
		{
			_owner = owner;
			_existingUids = existingUids;
			_onReceived = onReceived;
			_accountName = accountName;
		}

		public override string Name => "ImapReceiveHeaders";

		protected override async Task<int> RunAsync(ImapClient client, CancellationToken ct)
		{
			int received = 0, skipped = 0, total = 0;
			var progress = new TransferProgress();

			bool completed = await ResumableTransfer.RunAsync($"[IMAP4]受信", _owner.AccountId, _owner.ReconnectDelay, progress,
				() => !client.IsConnected, PassAsync, ct).ConfigureAwait(false);

			CpLog.Debug($"[IMAP4]受信{(completed ? "完了" : "中断")}(acct={_owner.AccountId}): 新規 {received} 件 / スキップ {skipped} 件 / サーバー総数 {total} 件");
			return received;

			async Task<bool> PassAsync()
			{
				var inbox = await _owner.EnsureInboxAsync(ct).ConfigureAwait(false);
				progress.HasConnected = true;
				var uids = await inbox.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
				total = uids.Count;
				skipped = 0;

				// UID は UIDVALIDITY 込みで保存・照合する。UIDVALIDITY が変わると既存 UID は一致しなくなり
				// 全件が再受信対象になるが、保存側の message_id 照合で既存行に統合される（重複しない）。
				uint uidValidity = inbox.UidValidity;

				for (int i = 0; i < total; i++)
				{
					ct.ThrowIfCancellationRequested();

					// クリック本文取得などの高優先を割り込ませる
					await _owner.DrainHighAsync(ct).ConfigureAwait(false);

					// 割り込みが接続し直した・別フォルダを開いた場合は、開き直して一覧から取り直す。
					if (!client.IsConnected || !inbox.IsOpen) return true;

					var uid = uids[i];
					var uidStr = ImapUid.Format("INBOX", uidValidity, uid);
					_owner.RaiseProgress(_accountName, i + 1, total);

					if (_existingUids.Contains(uidStr))
					{
						skipped++;
						continue;
					}
					if (progress.IsFinished(uidStr)) continue; // 今回受信済み

					progress.Current = uidStr;
					try
					{
						var headers = await inbox.GetHeadersAsync(uid, ct).ConfigureAwait(false);
						var email = ImapProtocol.BuildHeaderEmail(headers, _owner.AccountId, uidStr);
						await _onReceived(email).ConfigureAwait(false);
						received++;
						progress.MarkFinished(uidStr);
					}
					catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
					{
						// 個々のメール取得失敗は記録して継続（接続レベルの失敗ではない）
						CpLog.Err($"[IMAP4]メールの受信に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
						progress.Skip(uidStr);
					}
					progress.Current = null;
				}
				return false;
			}
		}
	}

	/// <summary>
	/// Sent/Trash/Junk（システムフォルダ限定の複数フォルダ対応）の全メッセージのヘッダーを受信し、
	/// 1件ごとに onReceived へ渡す通常優先コマンド。フラグ（is_sent/is_deleted/spam_status）の
	/// 反映は行わず、呼び出し元（MailReader）の責務とする。対象フォルダをサーバが持たない場合は
	/// エラーにせず 0 件で終える。戻り値は新規受信件数。
	/// </summary>
	internal sealed class ImapReceiveSystemFolderCommand : CommandBase<ImapClient, int>
	{
		private readonly ImapProcessor _owner;
		private readonly EnumImapSystemFolder _folder;
		private readonly ISet<string> _existingUids;
		private readonly Func<EmailDTO, Task> _onReceived;
		private readonly string _accountName;

		public ImapReceiveSystemFolderCommand(ImapProcessor owner, EnumImapSystemFolder folder, ISet<string> existingUids, Func<EmailDTO, Task> onReceived, string accountName)
		{
			_owner = owner;
			_folder = folder;
			_existingUids = existingUids;
			_onReceived = onReceived;
			_accountName = accountName;
		}

		public override string Name => "ImapReceiveSystemFolder";

		private static SpecialFolder ToSpecialFolder(EnumImapSystemFolder folder) => folder switch
		{
			EnumImapSystemFolder.Sent => SpecialFolder.Sent,
			EnumImapSystemFolder.Trash => SpecialFolder.Trash,
			EnumImapSystemFolder.Junk => SpecialFolder.Junk,
			_ => throw new ArgumentOutOfRangeException(nameof(folder), folder, null),
		};

		protected override async Task<int> RunAsync(ImapClient client, CancellationToken ct)
		{
			var mailbox = _folder.ToString();
			bool supported = true;
			int received = 0, skipped = 0, total = 0;
			var progress = new TransferProgress();

			bool completed = await ResumableTransfer.RunAsync($"[IMAP4]{mailbox} 受信", _owner.AccountId, _owner.ReconnectDelay, progress,
				() => !client.IsConnected, PassAsync, ct).ConfigureAwait(false);
			if (!supported)
			{
				CpLog.Debug($"[IMAP4]{mailbox} 受信をスキップ(acct={_owner.AccountId}): サーバーが対応フォルダを公開していません。");
				return 0;
			}

			CpLog.Debug($"[IMAP4]{mailbox} 受信{(completed ? "完了" : "中断")}(acct={_owner.AccountId}): 新規 {received} 件 / スキップ {skipped} 件 / サーバー総数 {total} 件");
			return received;

			async Task<bool> PassAsync()
			{
				await _owner.EnsureConnectedAsync(ct).ConfigureAwait(false);
				progress.HasConnected = true;

				IMailFolder? folder;
				try
				{
					folder = client.GetFolder(ToSpecialFolder(_folder));
				}
				catch (NotSupportedException)
				{
					// サーバーが SPECIAL-USE/XLIST 拡張自体に非対応（1フォルダの欠落ではなく機能自体が無い）。
					folder = null;
				}
				if (folder == null)
				{
					supported = false;
					return false;
				}

				await folder.OpenAsync(FolderAccess.ReadOnly, ct).ConfigureAwait(false);
				var uids = await folder.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
				total = uids.Count;
				skipped = 0;

				// UID は UIDVALIDITY 込みで保存・照合する。UIDVALIDITY が変わると既存 UID は一致しなくなり
				// 全件が再受信対象になるが、保存側の message_id 照合で既存行に統合される（重複しない）。
				uint uidValidity = folder.UidValidity;

				for (int i = 0; i < total; i++)
				{
					ct.ThrowIfCancellationRequested();

					// クリック本文取得などの高優先を割り込ませる
					await _owner.DrainHighAsync(ct).ConfigureAwait(false);

					// 割り込みが接続し直した・別フォルダを開いた場合は、開き直して一覧から取り直す。
					if (!client.IsConnected || !folder.IsOpen) return true;

					var uid = uids[i];
					var uidStr = ImapUid.Format(mailbox, uidValidity, uid);
					_owner.RaiseProgress(_accountName, i + 1, total);

					if (_existingUids.Contains(uidStr))
					{
						skipped++;
						continue;
					}
					if (progress.IsFinished(uidStr)) continue; // 今回受信済み

					progress.Current = uidStr;
					try
					{
						var headers = await folder.GetHeadersAsync(uid, ct).ConfigureAwait(false);
						var email = ImapProtocol.BuildHeaderEmail(headers, _owner.AccountId, uidStr);
						await _onReceived(email).ConfigureAwait(false);
						received++;
						progress.MarkFinished(uidStr);
					}
					catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
					{
						// 個々のメール取得失敗は記録して継続（接続レベルの失敗ではない）
						CpLog.Err($"[IMAP4]{mailbox} メールの受信に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
						progress.Skip(uidStr);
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
	internal sealed class ImapPrefetchBodiesCommand : CommandBase<ImapClient, int>
	{
		private readonly ImapProcessor _owner;
		private readonly IReadOnlyList<(long Id, string Uid)> _targets;
		private readonly Func<long, EmailDTO, Task> _onFetched;
		private readonly CancellationToken _callerCt;

		public ImapPrefetchBodiesCommand(ImapProcessor owner, IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched, CancellationToken callerCt)
		{
			_owner = owner;
			_targets = targets;
			_onFetched = onFetched;
			_callerCt = callerCt;
		}

		public override string Name => "ImapPrefetch";

		protected override async Task<int> RunAsync(ImapClient client, CancellationToken stopToken)
		{
			if (_targets == null || _targets.Count == 0) return 0;

			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;

			int fetched = 0;
			var progress = new TransferProgress();
			try
			{
				bool completed = await ResumableTransfer.RunAsync("[IMAP4]本文先読み", _owner.AccountId, _owner.ReconnectDelay, progress,
					() => !client.IsConnected, PassAsync, ct).ConfigureAwait(false);

				CpLog.Debug($"[IMAP4]本文先読み{(completed ? "完了" : "中断")}(acct={_owner.AccountId}): {fetched} 件 / 対象 {_targets.Count} 件");
			}
			catch (OperationCanceledException)
			{
				CpLog.Debug($"[IMAP4]本文先読みを中断(acct={_owner.AccountId}): 取得済み {fetched} 件");
			}
			catch (Exception ex)
			{
				CpLog.Err($"[IMAP4]本文先読みの処理に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
			}
			return fetched;

			async Task<bool> PassAsync()
			{
				var inbox = await _owner.EnsureInboxAsync(ct).ConfigureAwait(false);
				progress.HasConnected = true;

				foreach (var t in _targets)
				{
					ct.ThrowIfCancellationRequested();

					// 先読み中もクリック本文取得を優先処理する
					await _owner.DrainHighAsync(stopToken).ConfigureAwait(false);

					// 割り込みが接続し直した場合は、INBOX を開き直して続ける。
					if (!client.IsConnected || !inbox.IsOpen) return true;

					// UIDVALIDITY 不一致の UID は別メールを指し得るためスキップ（次回受信で UID が更新される）
					var key = t.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
					if (progress.IsFinished(key) || !ImapUid.TryParse(t.Uid, "INBOX", inbox.UidValidity, out var uid))
						continue;

					progress.Current = key;
					try
					{
						// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
						using var raw = await inbox.GetStreamAsync(uid, ct).ConfigureAwait(false);
						var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
						var full = await ImapProtocol.BuildFullEmailAsync(message, _owner.AccountId, t.Uid, originHash).ConfigureAwait(false);
						await _onFetched(t.Id, full).ConfigureAwait(false);
						fetched++;
						progress.MarkFinished(key);
					}
					catch (MessageNotFoundException)
					{
						CpLog.Warn($"[IMAP4]本文先読み: UID {t.Uid} がサーバーに見つかりません。");
						progress.Skip(key);
					}
					catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
					{
						CpLog.Err($"[IMAP4]本文先読みに失敗(acct={_owner.AccountId}, uid={t.Uid}): {ex.Message}", ex);
						progress.Skip(key);
					}
					progress.Current = null;
				}
				return false;
			}
		}
	}

	/// <summary>
	/// 保存期限切れメールを INBOX から削除する通常優先コマンド（POP3 版 ApplyRetentionCommand の IMAP 対）。
	/// 削除前に saveBeforeDelete で本文・添付をローカル保存させてから \Deleted を立て、まとめて EXPUNGE する。
	/// 戻り値は削除件数。
	/// <para>安全性: 照合キーは受信パスと同じ <see cref="ImapUid.Format"/>（"mailbox:uidvalidity:uid"）で組み立てるため、
	/// UIDVALIDITY が変わった後の DB 側 UID は一致せず削除対象にならない（別メールの誤削除を防ぐ）。</para>
	/// <para>注意: IMAP のサーバ削除は全クライアント共通（他端末からも見えなくなる）。対象は INBOX のみ。
	/// Gmail は既定でアーカイブ扱いになる既知の制約あり（README 参照・ベンダー分岐はしない方針）。</para>
	/// </summary>
	internal sealed class ImapApplyRetentionCommand : CommandBase<ImapClient, int>
	{
		private readonly ImapProcessor _owner;
		private readonly Func<string, bool> _shouldDelete;
		private readonly Func<EmailDTO, Task> _saveBeforeDelete;
		private readonly CancellationToken _callerCt;

		public ImapApplyRetentionCommand(ImapProcessor owner, Func<string, bool> shouldDelete, Func<EmailDTO, Task> saveBeforeDelete, CancellationToken callerCt)
		{
			_owner = owner;
			_shouldDelete = shouldDelete;
			_saveBeforeDelete = saveBeforeDelete;
			_callerCt = callerCt;
		}

		public override string Name => "ImapApplyRetention";

		protected override async Task<int> RunAsync(ImapClient client, CancellationToken stopToken)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;

			var progress = new RetentionProgress();
			try
			{
				CpLog.Debug($"[IMAP4]保存期限処理開始(acct={_owner.AccountId})");

				await ResumableTransfer.RunAsync("[IMAP4]保存期限削除", _owner.AccountId, _owner.ReconnectDelay, progress,
					() => !client.IsConnected, () => RunPassAsync(client, progress, stopToken, ct), ct).ConfigureAwait(false);

				CpLog.Debug($"[IMAP4]保存期限削除(acct={_owner.AccountId}): {progress.Deleted} 件をサーバから削除しました。");
			}
			catch (OperationCanceledException)
			{
				CpLog.Debug($"[IMAP4]保存期限処理を中断(acct={_owner.AccountId}): 削除済み {progress.Deleted} 件");
			}
			catch (Exception ex)
			{
				CpLog.Err($"[IMAP4]保存期限削除の処理に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
			}
			finally
			{
				// 通常運転（受信・本文取得）は読み取り専用が原則のため、ReadOnly へ戻す（ベストエフォート）。
				var inbox = client.IsConnected && client.IsAuthenticated ? client.Inbox : null;
				if (inbox != null && inbox.IsOpen && inbox.Access == FolderAccess.ReadWrite)
				{
					try { await inbox.OpenAsync(FolderAccess.ReadOnly, stopToken).ConfigureAwait(false); }
					catch (Exception ex) { CpLog.Warn($"[IMAP4]INBOX の ReadOnly 再オープンに失敗(acct={_owner.AccountId}): {ex.Message}"); }
				}
			}
			return progress.Deleted;
		}

		private bool _warnedNoUidPlus;

		/// <summary>INBOX を開いて対象を一覧し、「本文保存→\Deleted→EXPUNGE」を一定件数ごとに行う。</summary>
		/// <returns>一覧を取り直して続けるなら true。</returns>
		private async Task<bool> RunPassAsync(ImapClient client, RetentionProgress progress, CancellationToken stopToken, CancellationToken ct)
		{
			// \Deleted / EXPUNGE には ReadWrite が必要（通常コマンドは ReadOnly で開いている）。
			var inbox = await _owner.EnsureInboxAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);
			progress.HasConnected = true;

			var uids = await inbox.SearchAsync(SearchQuery.All, ct).ConfigureAwait(false);
			uint uidValidity = inbox.UidValidity;

			// 前の切断で削除が確定しなかった分（保存済み）を先に確定し、その後で残りを処理する。
			var pending = new List<(UniqueId Uid, string Key)>();
			var rest = new List<(UniqueId Uid, string Key)>();
			foreach (var uid in uids)
			{
				var key = ImapUid.Format("INBOX", uidValidity, uid);
				if (!_shouldDelete(key) || progress.IsFinished(key)) continue;
				(progress.IsSaved(key) ? pending : rest).Add((uid, key));
			}
			if (pending.Count > 0)
				await DeleteAsync(inbox, pending, progress, ct).ConfigureAwait(false);

			// 削除前保存が成功したものだけを削除対象に積む（保存失敗メールをサーバから消さない）。
			var batch = new List<(UniqueId Uid, string Key)>();
			foreach (var item in rest)
			{
				ct.ThrowIfCancellationRequested();

				// クリック本文取得などの高優先を割り込ませる
				await _owner.DrainHighAsync(stopToken).ConfigureAwait(false);

				// 割り込みが接続し直した・別フォルダを開いた場合は、INBOX を開き直して一覧から取り直す。
				if (!client.IsConnected || !inbox.IsOpen || inbox.Access != FolderAccess.ReadWrite || !ReferenceEquals(client.Inbox, inbox))
					return true;

				progress.Current = item.Key;
				try
				{
					// 削除前に本文・添付をフル取得してローカル保存（消失防止）。
					// 生ストリームで取得し、パースと同一バイト列から origin_hash（同期用）を計算する。
					using var raw = await inbox.GetStreamAsync(item.Uid, ct).ConfigureAwait(false);
					var (message, originHash) = await RawMessageLoader.LoadWithHashAsync(raw, ct).ConfigureAwait(false);
					var full = await ImapProtocol.BuildFullEmailAsync(message, _owner.AccountId, item.Key, originHash).ConfigureAwait(false);
					await _saveBeforeDelete(full).ConfigureAwait(false);

					progress.MarkSaved(item.Key);
					batch.Add(item);
				}
				catch (Exception ex) when (client.IsConnected && ex is not OperationCanceledException)
				{
					// このメールだけの失敗。サーバには残し、次のメールへ進む。
					CpLog.Err($"[IMAP4]保存期限削除の事前保存に失敗(acct={_owner.AccountId}, uid={item.Key}): {ex.Message}", ex);
					progress.Skip(item.Key);
				}
				progress.Current = null;

				if (batch.Count >= RetentionProgress.BatchSize)
				{
					await DeleteAsync(inbox, batch, progress, ct).ConfigureAwait(false);
					batch.Clear();
				}
			}
			if (batch.Count > 0)
				await DeleteAsync(inbox, batch, progress, ct).ConfigureAwait(false);
			return false;
		}

		private async Task DeleteAsync(IMailFolder inbox, List<(UniqueId Uid, string Key)> items, RetentionProgress progress, CancellationToken ct)
		{
			var uids = items.ConvertAll(x => x.Uid);
			await inbox.AddFlagsAsync(uids, MessageFlags.Deleted, silent: true, ct).ConfigureAwait(false);
			try
			{
				// UIDPLUS（UID EXPUNGE）: 自分が \Deleted を立てた対象だけを確定する。
				await inbox.ExpungeAsync(uids, ct).ConfigureAwait(false);
			}
			catch (NotSupportedException)
			{
				// UIDPLUS 非対応サーバはフォルダ全体の EXPUNGE へフォールバック。
				// 他クライアントが立てた \Deleted も確定されることをログに残す。
				if (!_warnedNoUidPlus)
				{
					_warnedNoUidPlus = true;
					CpLog.Warn($"[IMAP4]UIDPLUS 非対応のためフォルダ全体を EXPUNGE します（他クライアントの \\Deleted も確定されます）(acct={_owner.AccountId})");
				}
				await inbox.ExpungeAsync(ct).ConfigureAwait(false);
			}
			progress.MarkDeleted(items.ConvertAll(x => x.Key));
		}
	}

	/// <summary>
	/// 指定 UID 群の現在のサーバ側フラグ（\Seen/\Flagged）を取得する通常優先コマンド（pull 用）。
	/// UIDVALIDITY が一致しない UID・見つからない UID は結果に含めない（呼び出し側は該当行を素通しする）。
	/// </summary>
	internal sealed class ImapFetchFlagsCommand : CommandBase<ImapClient, Dictionary<string, (bool IsRead, bool IsStarred)>>
	{
		private readonly ImapProcessor _owner;
		private readonly IReadOnlyCollection<string> _uids;
		private readonly CancellationToken _callerCt;

		public ImapFetchFlagsCommand(ImapProcessor owner, IReadOnlyCollection<string> uids, CancellationToken callerCt)
		{
			_owner = owner;
			_uids = uids;
			_callerCt = callerCt;
		}

		public override string Name => "ImapFetchFlags";

		protected override async Task<Dictionary<string, (bool IsRead, bool IsStarred)>> RunAsync(ImapClient client, CancellationToken stopToken)
		{
			var result = new Dictionary<string, (bool IsRead, bool IsStarred)>();
			if (_uids == null || _uids.Count == 0) return result;

			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;
			try
			{
				var inbox = await _owner.EnsureInboxAsync(ct).ConfigureAwait(false);
				uint uidValidity = inbox.UidValidity;

				var uniqueIds = new List<UniqueId>();
				foreach (var s in _uids)
				{
					// UIDVALIDITY 不一致の UID は別メールを指し得るためスキップ（次回受信で UID が更新される）。
					if (ImapUid.TryParse(s, "INBOX", uidValidity, out var uid))
						uniqueIds.Add(uid);
				}
				if (uniqueIds.Count == 0) return result;

				var summaries = await inbox.FetchAsync(uniqueIds, MessageSummaryItems.Flags | MessageSummaryItems.UniqueId, ct).ConfigureAwait(false);
				foreach (var s in summaries)
				{
					var flags = s.Flags ?? MessageFlags.None;
					result[ImapUid.Format("INBOX", uidValidity, s.UniqueId)] =
						(flags.HasFlag(MessageFlags.Seen), flags.HasFlag(MessageFlags.Flagged));
				}

				CpLog.Debug($"[IMAP4]フラグ取得完了(acct={_owner.AccountId}): 対象 {uniqueIds.Count} 件 / 応答 {result.Count} 件");
			}
			catch (Exception ex)
			{
				CpLog.Err($"[IMAP4]フラグ取得に失敗(acct={_owner.AccountId}): {ex.Message}", ex);
			}
			return result;
		}
	}

	/// <summary>
	/// 指定 UID の \Seen/\Flagged フラグをサーバへ反映する高優先コマンド（push 用。ユーザー操作起因）。
	/// <paramref name="seen"/>/<paramref name="starred"/> は null なら現状維持、true/false で付与・解除する。
	/// </summary>
	internal sealed class ImapPushFlagsCommand : CommandBase<ImapClient, bool>
	{
		private readonly ImapProcessor _owner;
		private readonly string _uid;
		private readonly bool? _seen;
		private readonly bool? _starred;
		private readonly CancellationToken _callerCt;

		public ImapPushFlagsCommand(ImapProcessor owner, string uid, bool? seen, bool? starred, CancellationToken callerCt)
		{
			_owner = owner;
			_uid = uid;
			_seen = seen;
			_starred = starred;
			_callerCt = callerCt;
		}

		public override string Name => "ImapPushFlags";
		public override CommandPriority Priority => CommandPriority.High;

		protected override async Task<bool> RunAsync(ImapClient client, CancellationToken stopToken)
		{
			using var linked = CancellationTokenSource.CreateLinkedTokenSource(_callerCt, stopToken);
			var ct = linked.Token;

			IMailFolder? inbox = null;
			try
			{
				// \Seen/\Flagged の STORE には ReadWrite が要る（通常コマンドは ReadOnly で開いている）。
				inbox = await _owner.EnsureInboxAsync(FolderAccess.ReadWrite, ct).ConfigureAwait(false);

				if (!ImapUid.TryParse(_uid, "INBOX", inbox.UidValidity, out var uid))
				{
					CpLog.Warn($"[IMAP4]フラグ反映: UID {_uid} が無効です（UIDVALIDITY 変更または不正値）。次回受信での再同期後に反映してください。");
					return false;
				}

				MessageFlags add = MessageFlags.None, remove = MessageFlags.None;
				if (_seen == true) add |= MessageFlags.Seen; else if (_seen == false) remove |= MessageFlags.Seen;
				if (_starred == true) add |= MessageFlags.Flagged; else if (_starred == false) remove |= MessageFlags.Flagged;

				if (add != MessageFlags.None)
					await inbox.AddFlagsAsync(uid, add, silent: true, ct).ConfigureAwait(false);
				if (remove != MessageFlags.None)
					await inbox.RemoveFlagsAsync(uid, remove, silent: true, ct).ConfigureAwait(false);

				CpLog.Debug($"[IMAP4]フラグ反映完了(acct={_owner.AccountId}, uid={_uid}): +{add} -{remove}");
				return true;
			}
			catch (Exception ex)
			{
				CpLog.Err($"[IMAP4]フラグ反映に失敗(acct={_owner.AccountId}, uid={_uid}): {ex.Message}", ex);
				return false;
			}
			finally
			{
				// 通常運転（受信・本文取得）は読み取り専用が原則のため、ReadOnly へ戻す（ベストエフォート）。
				if (inbox != null && inbox.IsOpen && inbox.Access == FolderAccess.ReadWrite)
				{
					try { await inbox.OpenAsync(FolderAccess.ReadOnly, stopToken).ConfigureAwait(false); }
					catch (Exception ex) { CpLog.Warn($"[IMAP4]INBOX の ReadOnly 再オープンに失敗(acct={_owner.AccountId}): {ex.Message}"); }
				}
			}
		}
	}
}
