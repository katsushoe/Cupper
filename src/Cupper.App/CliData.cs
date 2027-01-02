using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Core.Ipc;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.App;         // CupperFacade
using Cupper.Data;        // MailDbConnection

namespace Cupper.App
{
	/// <summary>
	/// データコマンド（account/mail/attachment/folder/view/attr/search/sync-log/receive ほか）を
	/// OSS データ層ファサード（Cupper.App）で実行する。CupperStorm 内で動作し、
	/// CLI（cupper）から名前付きパイプ越しに呼ばれる。コマンド名は "群.動作"（例: mail.list）。
	/// </summary>
	public static class CliData
	{
		// CupperStorm が起動時に単一ファサードを設定する（DB 単一所有・単一ライタ）。
		/// <summary>Storm が所有する唯一のファサードを起動時に設定する。</summary>
		public static CupperFacade App { get; set; } = null!;

		/// <summary>Storm のコマンドパイプから受け取ったデータ操作を実行する。</summary>
		public static async Task<PipeResponse> HandleAsync(string cmd, Dictionary<string, object>? args)
		{
			// newmail（作成モード）/ send（送信）は CliCompose が担当
			if (cmd.StartsWith("newmail.") || cmd == "send.newmail" || cmd == "send")
				return await CliCompose.HandleAsync(cmd, args);

			switch (cmd)
			{
				case "tasks":
				case "tasks.list":
					return PipeResponse.Success(App.SnapshotTasks().Select(t => new { name = t.Name, state = t.State, pending = t.Pending }).ToList());
				case "account.list":  return await AccountListAsync();
				case "account.show":  return await AccountShowAsync(args);
				case "account.add":    return await CliAccount.AddAsync(args);
				case "account.edit":   return await CliAccount.EditAsync(args);
				case "account.remove": return await CliAccount.RemoveAsync(args);
				case "account.test":   return await CliAccount.TestAsync(args);
				case "account.options": return await CliAccountOptions.HandleAsync(args);
				case "mail.list":     return await MailListAsync(args);
				case "mail.show":     return await MailShowAsync(args);
				case "attachment.list": return await CliAttachment.ListAsync(args);
				case "attachment.save": return await CliAttachment.SaveAsync(args);
				case "attachment.scan": return await CliAttachment.ScanAsync(args);
				case "folder.list":   return await FolderListAsync(args);
				case "view.list":     return await ViewListAsync(args);
				case "view.show":     return await ViewShowAsync(args);
				case "view.count":    return await ViewCountAsync(args);
				case "view.create":   return await ViewCreateAsync(args);
				case "view.edit":     return await ViewEditAsync(args);
				case "view.remove":   return await ViewRemoveAsync(args);
				case "attr.list":     return await AttrListAsync();
				case "attr.get":      return await AttrGetAsync(args);
				case "search":        return await SearchAsync(args);
				case "sync-log.list": return await SyncLogListAsync(args);
				case "receive":       return await ReceiveAsync(args);

				// DB メンテナンス（DB 単独所有者が実行）
				case "db.vacuum":     return await DbVacuumAsync();
				case "db.backup":     return await DbBackupAsync(args);
				case "db.stats":      return await DbStatsAsync();

				// 評判スキャン（実体は注入されたスキャナ。OSS 単体は Null 実装＝案内応答）
				case "reputation.update": return await ReputationUpdateAsync();
				case "reputation.check":  return await ReputationCheckAsync(args);

				// 書き込み系（mail / attr）
				case "mail.read":     return await MailSetReadAsync(args, true);
				case "mail.unread":   return await MailSetReadAsync(args, false);
				case "mail.star":     return await MailSetStarredAsync(args, true);
				case "mail.unstar":   return await MailSetStarredAsync(args, false);
				case "mail.delete":   return await MailDeleteAsync(args);
				case "mail.restore":  return await MailRestoreAsync(args);
				case "attr.set":      return await AttrSetAsync(args);
				case "attr.add":      return await AttrAddAsync(args);
				case "attr.edit":     return await AttrEditAsync(args);
				case "attr.remove":   return await AttrRemoveAsync(args);

				default:
					return PipeResponse.Failure($"未知のコマンド: '{cmd}'");
			}
		}

		// ───────── account ─────────

		private static async Task<PipeResponse> AccountListAsync()
		{
			await EnsureAccountsAsync();
			var list = App.AccountManager.Accounts.Select(AccountRow).ToList();
			return PipeResponse.Success(list);
		}

		private static async Task<PipeResponse> AccountShowAsync(Dictionary<string, object>? args)
		{
			var id = I(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("アカウントIDが必要です（例: cupper account show 1）。");
			await EnsureAccountsAsync();
			var a = App.AccountManager.GetAccountById(id.Value);
			if (a == null) return PipeResponse.Failure($"アカウントが見つかりません (ID={id})。");
			return PipeResponse.Success(CliAccount.Detail(a));
		}

		// ───────── mail ─────────

		private static async Task<PipeResponse> MailListAsync(Dictionary<string, object>? args)
		{
			var accountId = L(args, "account", "_1");
			if (accountId == null) return PipeResponse.Failure("--account が必要です（例: cupper mail list --account 1）。");
			await EnsureAccountsAsync();
			var acc = App.AccountManager.GetAccountById((int)accountId.Value);
			if (acc == null) return PipeResponse.Failure($"アカウントが見つかりません (ID={accountId})。");

			var folderType = S(args, "folder") ?? FolderTypeNames.Inbox;
			long offset = L(args, "offset") ?? 0;
			int limit = I(args, "limit") ?? 100;

			using var conn = MailDbConnection.OpenConnection();
			var mails = await App.GetMailsAsync(conn, acc.BaseAccount.AccountType, accountId.Value, offset, limit, folderType);
			return PipeResponse.Success(mails.Select(MailRow).ToList());
		}

		private static async Task<PipeResponse> MailShowAsync(Dictionary<string, object>? args)
		{
			var id = I(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("メールIDが必要です（例: cupper mail show 5）。");
			using var conn = MailDbConnection.OpenConnection();
			var m = await App.GetMailByIdAsync(conn, id.Value);
			if (m == null) return PipeResponse.Failure($"メールが見つかりません (ID={id})。");
			return PipeResponse.Success(new
			{
				id = m.ID,
				accountId = m.AccountID,
				subject = m.Subject,
				from = Join(m.From),
				to = Join(m.To),
				cc = Join(m.Cc),
				date = m.SentDate,
				isRead = m.IsRead,
				isStarred = m.IsStarred,
				bodyFetched = m.BodyFetched,
				text = m.TextBody,
				html = m.HtmlBody,
			});
		}

		// ───────── folder / view ─────────

		private static async Task<PipeResponse> FolderListAsync(Dictionary<string, object>? args)
		{
			var accountId = L(args, "account", "_1");
			if (accountId == null) return PipeResponse.Failure("--account が必要です。");
			var folders = await App.GetAccountFoldersAsync(accountId.Value);
			return PipeResponse.Success(folders.Select(FolderRow).ToList());
		}

		private static async Task<PipeResponse> ViewListAsync(Dictionary<string, object>? args)
		{
			var accountId = L(args, "account", "_1");
			if (accountId == null) return PipeResponse.Failure("--account が必要です。");
			var folders = await App.GetAccountFoldersAsync(accountId.Value);
			var views = folders.Where(f => f.FolderType == FolderTypeNames.View).Select(FolderRow).ToList();
			return PipeResponse.Success(views);
		}

		private static async Task<PipeResponse> ViewShowAsync(Dictionary<string, object>? args)
		{
			var accountId = L(args, "account");
			var folderId = L(args, "folder", "_1");
			if (accountId == null || folderId == null)
				return PipeResponse.Failure("--account と --folder（ビューフォルダID）が必要です。");
			var (name, own, inherited) = await App.GetViewFolderEditDataAsync(accountId.Value, folderId.Value);
			return PipeResponse.Success(new { folderId = folderId.Value, name, own, inherited });
		}

		private static async Task<PipeResponse> ViewCountAsync(Dictionary<string, object>? args)
		{
			var accountId = L(args, "account");
			var folderId = L(args, "folder", "_1");
			if (accountId == null || folderId == null)
				return PipeResponse.Failure("--account と --folder（ビューフォルダID）が必要です。");
			await EnsureAccountsAsync();
			var acc = App.AccountManager.GetAccountById((int)accountId.Value);
			if (acc == null) return PipeResponse.Failure($"アカウントが見つかりません (ID={accountId})。");

			var folders = await App.GetAccountFoldersAsync(accountId.Value);
			var parentType = ResolveParentSystemType(folders, folderId.Value);
			var count = await App.CountViewFolderAsync(acc.BaseAccount.AccountType, accountId.Value, folderId.Value, parentType);
			return PipeResponse.Success(new { folderId = folderId.Value, count });
		}

		// ───────── attr ─────────

		private static async Task<PipeResponse> AttrListAsync()
			=> PipeResponse.Success(await App.GetMailAttributesAsync());

		private static async Task<PipeResponse> AttrGetAsync(Dictionary<string, object>? args)
		{
			var mailId = L(args, "_1", "mail");
			if (mailId == null) return PipeResponse.Failure("メールIDが必要です（例: cupper attr get 5）。");
			return PipeResponse.Success(await App.GetMailAttributeValuesAsync(mailId.Value));
		}

		// ───────── search / sync-log ─────────

		private static async Task<PipeResponse> SearchAsync(Dictionary<string, object>? args)
		{
			var q = S(args, "_1", "query");
			if (string.IsNullOrWhiteSpace(q))
				return PipeResponse.Failure("検索語が必要です（例: cupper search \"見積\"）。");
			long? accountId = L(args, "account");
			int limit = I(args, "limit") ?? 200;
			using var conn = MailDbConnection.OpenConnection();
			var res = await App.SearchMailsAsync(conn, q, limit, accountId);
			return PipeResponse.Success(res.Select(MailRow).ToList());
		}

		private static async Task<PipeResponse> SyncLogListAsync(Dictionary<string, object>? args)
		{
			int limit = I(args, "limit") ?? 100;
			using var conn = MailDbConnection.OpenConnection();
			var logs = await App.GetRecentSyncLogsAsync(conn, limit);
			return PipeResponse.Success(logs);
		}

		// ───────── db（メンテナンス: 最適化・統計） ─────────
		//
		// pipe 契約（CupperStorm も同一契約でハンドラを実装すること）:
		//   Cmd="db.vacuum" 引数なし → 応答 Data={ path, beforeBytes, afterBytes, reclaimedBytes, elapsedMs }
		//   Cmd="db.stats"  引数なし → 応答 Data={ path, fileBytes, pageCount, pageSize, freelistCount,
		//                                          freelistBytes, compressedHtml, compressedText }
		//   Cmd="db.backup" out=<絶対パス> → 応答 Data={ path, bytes, elapsedMs }
		//   失敗時は PipeResponse.Failure（DB ロック等）。DB 単独所有者（このバックエンド）が自接続で実行する。

		/// <summary>
		/// DB を最適化して実ディスクを回収する。本文圧縮などで解放されたページを実ファイルへ反映する。
		/// WAL の取りこぼしを避けるため wal_checkpoint(TRUNCATE) → VACUUM → wal_checkpoint(TRUNCATE) の順で実行。
		/// </summary>
		private static async Task<PipeResponse> DbVacuumAsync()
		{
			var path = MailDbConnection.MailDbFilePath;
			long before = File.Exists(path) ? new FileInfo(path).Length : 0;
			var sw = System.Diagnostics.Stopwatch.StartNew();
			try
			{
				using var conn = MailDbConnection.OpenConnection();
				async Task Exec(string sql)
				{
					using var cmd = conn.CreateCommand();
					cmd.CommandText = sql;
					await cmd.ExecuteNonQueryAsync();
				}
				await Exec("PRAGMA wal_checkpoint(TRUNCATE);");
				await Exec("VACUUM;");
				await Exec("PRAGMA wal_checkpoint(TRUNCATE);");
			}
			catch (Exception ex)
			{
				return PipeResponse.Failure($"VACUUM に失敗しました（DB がロック中／他プロセスが書き込み中の可能性）: {ex.Message}");
			}
			sw.Stop();
			long after = File.Exists(path) ? new FileInfo(path).Length : 0;
			return PipeResponse.Success(new
			{
				path,
				beforeBytes = before,
				afterBytes = after,
				reclaimedBytes = before - after,
				elapsedMs = sw.ElapsedMilliseconds,
			});
		}

		/// <summary>稼働したまま、メールDB を1ファイルへ書き出す。既存のファイルは上書きしない。</summary>
		private static async Task<PipeResponse> DbBackupAsync(Dictionary<string, object>? args)
		{
			var error = CliAccount.CheckOptions(args, new[] { "out" }, maxPositional: 0);
			if (error != null) return PipeResponse.Failure(error);
			var path = S(args, "out");
			if (string.IsNullOrWhiteSpace(path))
				return PipeResponse.Failure("書き出し先のファイルを --out で指定してください（例: cupper db backup --out D:\\backup\\mail.db）。");
			if (!Path.IsPathFullyQualified(path))
				return PipeResponse.Failure($"書き出し先は絶対パスで指定してください: {path}");

			var sw = System.Diagnostics.Stopwatch.StartNew();
			try
			{
				var bytes = await Task.Run(() => MailDbBackup.Create(path));
				return PipeResponse.Success(new { path, bytes, elapsedMs = sw.ElapsedMilliseconds });
			}
			catch (Exception ex)
			{
				CpLog.Err($"メールDB のバックアップに失敗しました: {ex.Message}", ex);
				return PipeResponse.Failure($"バックアップに失敗しました。{ex.Message}");
			}
		}

		/// <summary>DB のサイズ・空きページ・本文圧縮済み件数を返す（回収要否の判断用）。</summary>
		private static async Task<PipeResponse> DbStatsAsync()
		{
			var path = MailDbConnection.MailDbFilePath;
			long fileBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
			using var conn = MailDbConnection.OpenConnection();
			async Task<long> Scalar(string sql)
			{
				using var cmd = conn.CreateCommand();
				cmd.CommandText = sql;
				var o = await cmd.ExecuteScalarAsync();
				return o == null || o is DBNull ? 0 : Convert.ToInt64(o);
			}
			long pageCount = await Scalar("PRAGMA page_count;");
			long pageSize = await Scalar("PRAGMA page_size;");
			long freelist = await Scalar("PRAGMA freelist_count;");
			long compHtml = await Scalar(@"SELECT COUNT(*) FROM ""mails"" WHERE typeof(""html_body"") = 'blob';");
			long compText = await Scalar(@"SELECT COUNT(*) FROM ""mails"" WHERE typeof(""text_body"") = 'blob';");
			long compAtt = await Scalar(@"SELECT COUNT(*) FROM ""attachments"" WHERE typeof(""base64_content"") = 'blob';");
			return PipeResponse.Success(new
			{
				path,
				fileBytes,
				pageCount,
				pageSize,
				freelistCount = freelist,
				freelistBytes = freelist * pageSize,
				compressedHtml = compHtml,
				compressedText = compText,
				compressedAttachments = compAtt,
			});
		}

		// ───────── reputation（評判スキャン） ─────────
		//
		// pipe 契約（CupperStorm も同一契約でハンドラを実装すること）:
		//   Cmd="reputation.update" 引数なし → 応答 Data={ status, message, dbVersion }
		//   Cmd="reputation.check"  _1=<domain|url> → 応答 Data={ available, domain, reputation, score, allowed }
		//   OSS 単体（スキャナ未登録）では update は案内メッセージの Failure、check は Unknown を返す。

		/// <summary>評判データの更新をスキャナへ依頼する（更新するものが無い Pro スキャナと OSS 単体は案内応答）。</summary>
		private static async Task<PipeResponse> ReputationUpdateAsync()
		{
			var result = await App.UpdateReputationAsync();
			if (result.Status is EnumReputationUpdateStatus.Unavailable or EnumReputationUpdateStatus.Failed)
				return PipeResponse.Failure(result.Message);
			return PipeResponse.Success(new
			{
				status = result.Status.ToString(),
				message = result.Message,
				dbVersion = result.DbVersion,
			});
		}

		/// <summary>ドメインまたは URL の評判を照会する（スキャナ未登録時は Unknown）。</summary>
		private static async Task<PipeResponse> ReputationCheckAsync(Dictionary<string, object>? args)
		{
			var target = S(args, "_1", "target");
			if (string.IsNullOrWhiteSpace(target))
				return PipeResponse.Failure("ドメインまたは URL が必要です（例: cupper reputation check example.com）。");

			List<string> domains;
			List<string>? urls = null;
			if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
				target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
			{
				if (!Uri.TryCreate(target, UriKind.Absolute, out var uri))
					return PipeResponse.Failure($"URL を解釈できません: {target}");
				domains = new List<string> { uri.Host };
				urls = new List<string> { target };
			}
			else
			{
				domains = new List<string> { target };
			}

			var policies = await App.GetDomainPoliciesAsync(domains, urls);
			var p = policies.FirstOrDefault();
			if (p == null) return PipeResponse.Failure($"評価できませんでした: {target}");
			return PipeResponse.Success(new
			{
				available = App.IsReputationAvailable,
				domain = p.Domain,
				reputation = p.Reputation.ToString(),
				score = p.Score,
				allowed = p.Allowed,
			});
		}

		// ───────── 書き込み: mail ─────────

		private static async Task<PipeResponse> MailSetReadAsync(Dictionary<string, object>? args, bool read)
		{
			var id = I(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("メールIDが必要です（例: cupper mail read 5）。");
			var ok = await App.SetMailReadAsync(id.Value, read);
			return ok ? PipeResponse.Success(new { id = id.Value, isRead = read })
					  : PipeResponse.Failure($"更新に失敗しました (ID={id})。");
		}

		private static async Task<PipeResponse> MailSetStarredAsync(Dictionary<string, object>? args, bool starred)
		{
			var id = I(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("メールIDが必要です（例: cupper mail star 5）。");
			var ok = await App.SetMailStarredAsync(id.Value, starred);
			return ok ? PipeResponse.Success(new { id = id.Value, isStarred = starred })
					  : PipeResponse.Failure($"更新に失敗しました (ID={id})。");
		}

		private static async Task<PipeResponse> MailDeleteAsync(Dictionary<string, object>? args)
		{
			var id = I(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("メールIDが必要です（例: cupper mail delete 5）。");
			if (Flag(args, "hard"))
			{
				if (!Flag(args, "yes"))
					return PipeResponse.Failure("完全削除は復元不可です。確認のため --yes（-y）を付けてください。");
				var purged = await App.PurgeMailAsync(id.Value);
				return purged ? PipeResponse.Success(new { id = id.Value, purged = true })
							  : PipeResponse.Failure($"完全削除に失敗しました (ID={id})。");
			}
			var ok = await App.DeleteMailAsync(id.Value);
			return ok ? PipeResponse.Success(new { id = id.Value, deleted = true, hint = "ごみ箱へ移動（cupper mail restore で復元可）" })
					  : PipeResponse.Failure($"削除に失敗しました (ID={id})。");
		}

		private static async Task<PipeResponse> MailRestoreAsync(Dictionary<string, object>? args)
		{
			var id = I(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("メールIDが必要です（例: cupper mail restore 5）。");
			var ok = await App.RestoreMailAsync(id.Value);
			return ok ? PipeResponse.Success(new { id = id.Value, restored = true })
					  : PipeResponse.Failure($"復元に失敗しました (ID={id})。");
		}

		// ───────── 書き込み: attr（拡張属性） ─────────

		private static async Task<PipeResponse> AttrSetAsync(Dictionary<string, object>? args)
		{
			var mailId = L(args, "_1", "mail");
			var attrId = L(args, "attr");
			if (mailId == null || attrId == null)
				return PipeResponse.Failure("メールID（位置 or --mail）と --attr が必要です（例: cupper attr set 5 --attr 2 --value 1）。");
			var attr = (await App.GetMailAttributesAsync()).FirstOrDefault(a => a.ID == attrId.Value);
			if (attr == null) return PipeResponse.Failure($"属性が見つかりません (ID={attrId})。");
			var error = MailAttributeValidator.NormalizeValue(attr, S(args, "value"), out var value);
			if (error != null) return PipeResponse.Failure(error);
			using (var conn = MailDbConnection.OpenConnection())
			{
				if (mailId.Value is < 1 or > int.MaxValue || await App.GetMailByIdAsync(conn, (int)mailId.Value) == null)
					return PipeResponse.Failure($"メールが見つかりません (ID={mailId})。");
			}
			var ok = await App.SetMailAttributeValueAsync(mailId.Value, attrId.Value, value);
			return ok ? PipeResponse.Success(new { mailId = mailId.Value, attributeId = attrId.Value, value })
					  : PipeResponse.Failure("属性値の設定に失敗しました。");
		}

		private static async Task<PipeResponse> AttrAddAsync(Dictionary<string, object>? args)
		{
			var name = S(args, "name");
			if (string.IsNullOrWhiteSpace(name)) return PipeResponse.Failure("--name が必要です。");
			var error = MailAttributeValidator.NormalizeType(S(args, "type") ?? AttributeTypeNames.Text, out var type)
				?? MailAttributeValidator.NormalizeName(name, await App.GetMailAttributesAsync(), 0, out name);
			if (error != null) return PipeResponse.Failure(error);
			var dto = new MailAttributeDTO
			{
				Name = name,
				Type = type,
				Options = S(args, "options") ?? string.Empty,
				CreatedAtTick = DateTime.UtcNow.Ticks,
			};
			var id = await App.AddMailAttributeAsync(dto);
			return PipeResponse.Success(new { id, name = dto.Name, type = dto.Type, options = dto.Options });
		}

		private static async Task<PipeResponse> AttrEditAsync(Dictionary<string, object>? args)
		{
			var id = L(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("属性IDが必要です（例: cupper attr edit 2 --name 納期）。");
			var all = await App.GetMailAttributesAsync();
			var cur = all.FirstOrDefault(a => a.ID == id.Value);
			if (cur == null) return PipeResponse.Failure($"属性が見つかりません (ID={id})。");
			// 指定した項目だけを検証する（検証がなかった頃に登録された定義も、ほかの項目は直せるように）。
			string name = cur.Name, type = cur.Type;
			string? error = null;
			if (S(args, "type") is { } newType) error = MailAttributeValidator.NormalizeType(newType, out type);
			if (error == null && S(args, "name") is { } newName) error = MailAttributeValidator.NormalizeName(newName, all, cur.ID, out name);
			if (error != null) return PipeResponse.Failure(error);
			var dto = cur with
			{
				Name = name,
				Type = type,
				Options = S(args, "options") ?? cur.Options,
			};
			var ok = await App.UpdateMailAttributeAsync(dto);
			return ok ? PipeResponse.Success(new { id = dto.ID, name = dto.Name, type = dto.Type, options = dto.Options })
					  : PipeResponse.Failure($"更新に失敗しました (ID={id})。");
		}

		private static async Task<PipeResponse> AttrRemoveAsync(Dictionary<string, object>? args)
		{
			var id = L(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("属性IDが必要です（例: cupper attr remove 2 -y）。");
			if (!Flag(args, "yes"))
				return PipeResponse.Failure("属性定義と全メールの値を削除します。確認のため --yes（-y）を付けてください。");
			if ((await App.GetMailAttributesAsync()).All(a => a.ID != id.Value))
				return PipeResponse.Failure($"属性が見つかりません (ID={id})。");
			// ビューの条件から参照されている属性は削除できない（参照整合性）。
			// これは想定内の入力拒否なので、例外を捕まえるのではなく結果型で受けて理由をそのまま返す
			// （旧実装の catch (InvalidOperationException) は「プロセッサは停止しています」等の
			// 　基盤メッセージまで利用者へ出していた）。
			var result = await App.TryDeleteMailAttributeAsync(id.Value);
			return result.Deleted
				? PipeResponse.Success(new { id = id.Value, removed = true })
				: PipeResponse.Failure(result.Message ?? $"削除に失敗しました (ID={id})。");
		}

		// ───────── 書き込み: view（ビューフォルダ） ─────────

		private static async Task<PipeResponse> ViewCreateAsync(Dictionary<string, object>? args)
		{
			var accountId = L(args, "account");
			var name = S(args, "name");
			if (accountId == null || string.IsNullOrWhiteSpace(name))
				return PipeResponse.Failure("--account と --name が必要です（例: cupper view create --account 1 --name 未対応 --rule 'is_read=false'）。");

			List<FolderRuleDTO> rules;
			try { rules = ResolveRules(S(args, "rule")); }
			catch (Exception ex) { return PipeResponse.Failure($"条件の解釈に失敗しました: {ex.Message}"); }

			var folders = await App.GetAccountFoldersAsync(accountId.Value);
			long parentId;
			var pid = L(args, "parent");
			if (pid != null)
			{
				parentId = pid.Value;
			}
			else
			{
				var inbox = folders.FirstOrDefault(f => f.IsSystem && f.FolderType == FolderTypeNames.Inbox);
				if (inbox == null)
					return PipeResponse.Failure("親システムフォルダ（受信トレイ）が見つかりません。--parent <id> を指定してください。");
				parentId = inbox.ID;
			}

			// 保存前に値未入力・継承条件との矛盾を検査する（GUI と同じ検証を CLI にも通す）。
			var error = await App.ValidateNewViewFolderRulesAsync(accountId.Value, parentId, rules);
			if (error != null) return PipeResponse.Failure(error.Message);

			var newId = await App.CreateViewFolderAsync(accountId.Value, parentId, name!, rules);
			return PipeResponse.Success(new { id = newId, name, parentId, rules = rules.Count });
		}

		private static async Task<PipeResponse> ViewEditAsync(Dictionary<string, object>? args)
		{
			var id = L(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("ビューフォルダIDが必要です（例: cupper view edit 5 --rule 'is_read=false'）。");
			List<FolderRuleDTO> rules;
			try { rules = ResolveRules(S(args, "rule")); }
			catch (Exception ex) { return PipeResponse.Failure($"条件の解釈に失敗しました: {ex.Message}"); }

			// 保存前に値未入力・継承条件との矛盾を検査する（GUI と同じ検証を CLI にも通す）。
			var error = await App.ValidateViewFolderRulesAsync(id.Value, rules);
			if (error != null) return PipeResponse.Failure(error.Message);

			var ok = await App.SaveViewFolderRulesAsync(id.Value, rules);
			return ok ? PipeResponse.Success(new { folderId = id.Value, rules = rules.Count })
					  : PipeResponse.Failure($"保存に失敗しました (ID={id})。");
		}

		private static async Task<PipeResponse> ViewRemoveAsync(Dictionary<string, object>? args)
		{
			var id = L(args, "_1", "id");
			if (id == null) return PipeResponse.Failure("ビューフォルダIDが必要です（例: cupper view remove 5 -y）。");
			if (!Flag(args, "yes"))
				return PipeResponse.Failure("ビューフォルダと条件を削除します。確認のため --yes（-y）を付けてください。");
			try
			{
				var ok = await App.DeleteViewFolderAsync(id.Value);
				return ok ? PipeResponse.Success(new { folderId = id.Value, removed = true })
						  : PipeResponse.Failure($"削除できませんでした（ビューフォルダが見つからないか、システムフォルダです）(ID={id})。");
			}
			catch (Exception ex)
			{
				return PipeResponse.Failure($"削除に失敗しました: {ex.Message}");
			}
		}

		/// <summary>
		/// --rule を FolderRuleDTO 列へ。`@file.json` は JSON 配列、それ以外は DSL として解釈。
		/// JSON 経路は DSL と違ってパーサを通らないため、ここで field / operator / conj を
		/// DSL と同じ規則で検証・正規化する（未知フィールドや <c>attr:01</c> のような表記ゆれを保存させない）。
		/// </summary>
		private static List<FolderRuleDTO> ResolveRules(string? ruleSpec)
		{
			if (string.IsNullOrWhiteSpace(ruleSpec))
				throw new FormatException("--rule が必要です（DSL または @file.json）。");
			if (ruleSpec.StartsWith("@"))
			{
				var json = System.IO.File.ReadAllText(ruleSpec.Substring(1));
				var list = JsonSerializer.Deserialize<List<FolderRuleDTO>>(json)
						   ?? throw new FormatException("JSON の解釈に失敗しました。");
				for (int i = 0; i < list.Count; i++)
				{
					var r = list[i];
					list[i] = r with
					{
						Field     = FolderRuleParser.NormalizeField(r.Field),
						Operator  = FolderRuleParser.NormalizeOperator(r.Operator),
						// 先頭は「直前ルールとの結合」を持たない。OR を残すと祖先条件と OR で結合されてしまう。
						Conj      = i == 0 ? RuleConjNames.And : RuleConjNames.Normalize(r.Conj),
						SortOrder = i,
					};
				}
				return list;
			}
			return FolderRuleParser.Parse(ruleSpec);
		}

		// ───────── 受信 ─────────

		private static async Task<PipeResponse> ReceiveAsync(Dictionary<string, object>? args)
		{
			await EnsureAccountsAsync();
			if (Flag(args, "full")) return await CliReceive.FullAsync(args);
			if (Flag(args, "all"))
			{
				var (total, failure) = await CliReceive.ReceiveAllAsync();
				return failure ?? PipeResponse.Success(new { scope = "all", received = total });
			}
			var accountId = I(args, "account", "_1");
			if (accountId == null)
				return PipeResponse.Failure("--account <id> か --all が必要です（例: cupper receive --account 1）。");
			var (saved, error) = await CliReceive.ReceiveOneAsync(accountId.Value);
			return error ?? PipeResponse.Success(new { accountId = accountId.Value, received = saved });
		}

		// ───────── helpers ─────────

		/// <summary>アカウントが未ロードなら DB から読み込む（受信は開始しない）。</summary>
		internal static async Task EnsureAccountsAsync()
		{
			var am = App.AccountManager;
			if (am.IsLoaded) return;
			using var conn = MailDbConnection.OpenConnection();
			await am.ReloadAsync(conn);
		}

		private static object AccountRow(AccountDTO a) => new
		{
			id = a.ID,
			name = a.BaseAccount.AccountName,
			email = a.BaseAccount.MailAddress,
			type = a.BaseAccount.AccountType.ToString(),
		};

		private static object MailRow(EmailDTO m) => new
		{
			id = m.ID,
			subject = m.Subject,
			from = Join(m.From),
			date = m.SentDate,
			isRead = m.IsRead,
			isStarred = m.IsStarred,
			attachments = m.Attachments?.Count ?? 0,
		};

		private static object FolderRow(FolderDTO f) => new
		{
			id = f.ID,
			name = f.Name,
			type = f.FolderType,
			parentId = f.ParentId,
			isSystem = f.IsSystem,
		};

		/// <summary>ビューフォルダの所属する最寄りの非ビュー（システム）親フォルダ種別を返す。</summary>
		private static string ResolveParentSystemType(List<FolderDTO> folders, long folderId)
		{
			var byId = folders.ToDictionary(f => f.ID);
			if (!byId.TryGetValue(folderId, out var cur)) return FolderTypeNames.Inbox;
			var pid = cur.ParentId;
			while (byId.TryGetValue(pid, out var p))
			{
				if (p.FolderType != FolderTypeNames.View) return p.FolderType;
				pid = p.ParentId;
			}
			return FolderTypeNames.Inbox;
		}

		private static string Join(IReadOnlyList<string>? list)
			=> list == null ? string.Empty : string.Join(", ", list);

		internal static string? S(Dictionary<string, object>? a, params string[] keys)
		{
			if (a == null) return null;
			foreach (var k in keys)
			{
				if (a.TryGetValue(k, out var v) && v != null)
				{
					if (v is JsonElement je)
						return je.ValueKind == JsonValueKind.String ? je.GetString() : je.ToString();
					return v.ToString();
				}
			}
			return null;
		}

		private static long? L(Dictionary<string, object>? a, params string[] keys)
			=> long.TryParse(S(a, keys), out var n) ? n : (long?)null;

		internal static int? I(Dictionary<string, object>? a, params string[] keys)
			=> int.TryParse(S(a, keys), out var n) ? n : (int?)null;

		/// <summary>フラグの有無（--key 単独 or --key true/1/yes、`-y` は yes に正規化済み）。</summary>
		internal static bool Flag(Dictionary<string, object>? a, string key)
		{
			var s = S(a, key);
			return s != null && (s == "true" || s == "1" || string.Equals(s, "yes", StringComparison.OrdinalIgnoreCase));
		}
	}
}
