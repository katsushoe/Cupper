using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Models;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Commands.Db
{
	/// <summary>メール1件＋ヘッダフィールド＋添付を1トランザクションで保存する。戻り値＝新規ID。</summary>
	public sealed class SaveMailUnitCommand : CommandBase<OpenedConnection, long>
	{
		private readonly EmailDTO _mail;
		private readonly string _accountName;
		private readonly IDbMailService _dbMail;
		private readonly IDbMailFieldService _dbField;
		private readonly IDbAttachmentService _dbAttachment;

		public SaveMailUnitCommand(EmailDTO mail, string accountName, IDbMailService dbMail, IDbMailFieldService dbField, IDbAttachmentService dbAttachment)
		{
			_mail = mail;
			_accountName = accountName;
			_dbMail = dbMail;
			_dbField = dbField;
			_dbAttachment = dbAttachment;
		}

		public override string Name => $"SaveMailUnit[{_accountName}]";

		protected override async Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				long id = await _dbMail.SaveEmailAsync(conn, _mail, ct);
				await _dbField.SaveFieldsAsync(conn, id, _mail.Fields, ct);
				// 添付はメール単位の全置換で保存する。(mail_id, file_name) キーの upsert だと
				// 同名・無名（"unknown"）の複数添付が後勝ちで潰れる。
				// ヘッダのみの保存（添付なし DTO）では既存添付を消さないため、空のときは触らない。
				if (_mail.Attachments.Count > 0)
				{
					await _dbAttachment.DeleteByMailIdAsync(conn, id, ct);
					foreach (var item in _mail.Attachments)
					{
						item.MailId = id;
						await _dbAttachment.InsertAsync(conn, item, ct);
					}
				}
				trans.Commit();
				return id;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// 下書き（is_draft=1）を1トランザクションで upsert する。戻り値＝下書きの mail ID
	/// （新規は採番 ID、更新は同 ID）。Pro が採番 ID を作成タブに紐付け、次回保存で更新に使う。
	/// mails 行は <see cref="IDbMailService.UpsertDraftAsync"/>、mail_fields（bcc・スレッドヘッダ）と
	/// 添付は「全削除→再挿入」で丸ごと入れ替える（作成タブで宛先・添付を増減できるため）。
	/// </summary>
	public sealed class UpsertDraftCommand : CommandBase<OpenedConnection, long>
	{
		private readonly EmailDTO _draft;
		private readonly IDbMailService _dbMail;
		private readonly IDbMailFieldService _dbField;
		private readonly IDbAttachmentService _dbAttachment;

		public UpsertDraftCommand(EmailDTO draft, IDbMailService dbMail, IDbMailFieldService dbField, IDbAttachmentService dbAttachment)
		{
			_draft = draft;
			_dbMail = dbMail;
			_dbField = dbField;
			_dbAttachment = dbAttachment;
		}

		public override string Name => "UpsertDraft";

		protected override async Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				long id = await _dbMail.UpsertDraftAsync(conn, _draft, ct);

				// fields（bcc・in_reply_to・references）は毎回全入れ替え。
				// 下書きは同一 DTO から丸ごと再構築されるため、宛先の削除も正しく反映される。
				await _dbField.DeleteByMailIdAsync(conn, id, ct);
				await _dbField.SaveFieldsAsync(conn, id, _draft.Fields, ct);

				// 添付も全入れ替え（0件なら全削除＝作成タブで添付を外した状態を反映）。
				await _dbAttachment.DeleteByMailIdAsync(conn, id, ct);
				foreach (var item in _draft.Attachments)
				{
					item.MailId = id;
					await _dbAttachment.InsertAsync(conn, item, ct);
				}

				trans.Commit();
				return id;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// 下書き1件を物理削除する（mails 本体＋添付＋mail_fields を1トランザクションで完全削除。復元不可）。
	/// 送信成功後・破棄時に呼ぶ。message_fts は mails の DELETE トリガで同期される。
	/// bcc をヘッダ（mail_fields）に持つため、既存 <see cref="PurgeMailUnitCommand"/> と異なり
	/// mail_fields も併せて削除する（破棄した下書きの宛先が孤児レコードとして残らないようにする）。
	/// </summary>
	public sealed class DeleteDraftCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _draftId;
		private readonly IDbMailService _dbMail;
		private readonly IDbMailFieldService _dbField;
		private readonly IDbAttachmentService _dbAttachment;

		public DeleteDraftCommand(long draftId, IDbMailService dbMail, IDbMailFieldService dbField, IDbAttachmentService dbAttachment)
		{
			_draftId = draftId;
			_dbMail = dbMail;
			_dbField = dbField;
			_dbAttachment = dbAttachment;
		}

		public override string Name => "DeleteDraft";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				await _dbAttachment.DeleteByMailIdAsync(conn, _draftId, ct);
				await _dbField.DeleteByMailIdAsync(conn, _draftId, ct);
				var ok = await _dbMail.DeleteAsync(conn, (int)_draftId, ct);
				trans.Commit();
				return ok;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// 指定メールの本文・添付を1トランザクションで保存（更新）する。
	/// 本文オンデマンド取得・先読み・保存期限削除前の保存で共用する。戻り値＝true。
	/// </summary>
	public sealed class SaveBodyUnitCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly string _name;
		private readonly long _mailId;
		private readonly string _textBody;
		private readonly string _htmlBody;
		private readonly string _originHash;
		private readonly IReadOnlyList<AttachmentDto> _attachments;
		private readonly IDbMailService _dbMail;
		private readonly IDbAttachmentService _dbAttachment;

		public SaveBodyUnitCommand(string name, long mailId, string textBody, string htmlBody, string originHash, IReadOnlyList<AttachmentDto> attachments, IDbMailService dbMail, IDbAttachmentService dbAttachment)
		{
			_name = name;
			_mailId = mailId;
			_textBody = textBody;
			_htmlBody = htmlBody;
			_originHash = originHash;
			_attachments = attachments;
			_dbMail = dbMail;
			_dbAttachment = dbAttachment;
		}

		public override string Name => _name;

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				await _dbMail.UpdateBodyAsync(conn, _mailId, _textBody, _htmlBody, _originHash, ct);
				// 本文フル取得は添付の全量を持つため、メール単位の全置換で保存する
				// （(mail_id, file_name) キーの upsert だと同名・無名の複数添付が後勝ちで潰れる）。
				await _dbAttachment.DeleteByMailIdAsync(conn, _mailId, ct);
				foreach (var att in _attachments)
				{
					att.MailId = _mailId;
					await _dbAttachment.InsertAsync(conn, att, ct);
				}
				trans.Commit();
				return true;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>メールのスターフラグを設定する。</summary>
	public sealed class SetStarredCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly bool _starred;
		private readonly IDbMailService _dbMail;

		public SetStarredCommand(long mailId, bool starred, IDbMailService dbMail)
		{
			_mailId = mailId;
			_starred = starred;
			_dbMail = dbMail;
		}

		public override string Name => "SetStarred";

		protected override Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.SetStarredAsync(conn, _mailId, _starred, ct);
	}

	/// <summary>メールの既読フラグを設定する。</summary>
	public sealed class SetReadCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly bool _read;
		private readonly IDbMailService _dbMail;

		public SetReadCommand(long mailId, bool read, IDbMailService dbMail)
		{
			_mailId = mailId;
			_read = read;
			_dbMail = dbMail;
		}

		public override string Name => "SetRead";

		protected override Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.SetReadAsync(conn, _mailId, _read, ct);
	}

	/// <summary>迷惑メール判定結果を設定する（0=未判定/1=正常（判定済み）/2=スパム）。</summary>
	public sealed class SetSpamStatusCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly int _status;
		private readonly IDbMailService _dbMail;

		public SetSpamStatusCommand(long mailId, int status, IDbMailService dbMail)
		{
			_mailId = mailId;
			_status = status;
			_dbMail = dbMail;
		}

		public override string Name => "SetSpamStatus";

		protected override Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.SetSpamStatusAsync(conn, _mailId, _status, ct);
	}

	/// <summary>物理削除するメールの識別番号を残す SQL。次の受信で、サーバーに残る同じメールを取り込み直さないために使う。</summary>
	internal static class PurgedMailSql
	{
		/// <summary>
		/// <c>mails</c> の行を <c>purged_mails</c> へ写す文。末尾に対象を絞る条件を付け、メールを消す前に同じトランザクションで実行する。
		/// サーバーに同じメールがあり得ない下書き・送信控え（UID なし）は対象にしない。
		/// </summary>
		public const string RecordWhere = @"
INSERT OR IGNORE INTO purged_mails (""account_id"", ""pop3_uid"", ""message_id"", ""sent_date_tick"")
SELECT ""account_id"", ""pop3_uid"", CASE WHEN ""pop3_uid"" = '' THEN ""message_id"" ELSE '' END, ""sent_date_tick""
FROM mails
WHERE (""pop3_uid"" <> ''
       OR (""account_type"" = 'POP3' AND ""message_id"" <> '' AND ""is_sent"" = 0 AND ""is_draft"" = 0))
  AND ";
	}

	/// <summary>
	/// 期限切れの迷惑メール（spam_status=2）を添付ごと一括物理削除する（迷惑メールの自動削除）。
	/// 基準日時は received_date_tick（0 なら sent_date_tick にフォールバック。スパムは Date ヘッダ詐称が
	/// 多いため受信日時を優先）。戻り値＝削除した mails 件数。
	/// message_fts は mails の DELETE トリガで自動同期。mail_fields/mail_attribute_values の連動削除は
	/// 既存 PurgeMailUnitCommand と同等（行わない。孤児レコードは既存課題として別扱い。既存 Purge を直す際は本コマンドも揃えること）。
	/// </summary>
	public sealed class PurgeJunkMailsCommand : CommandBase<OpenedConnection, long>
	{
		private readonly string _accountType;
		private readonly long _accountId;
		private readonly long _cutoffTick;

		public PurgeJunkMailsCommand(string accountType, long accountId, long cutoffTick)
		{
			_accountType = accountType;
			_accountId = accountId;
			_cutoffTick = cutoffTick;
		}

		public override string Name => "PurgeJunkMails";

		protected override async Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			const string deleteAttachmentsSql = @"
DELETE FROM attachments WHERE ""mail_id"" IN (
    SELECT ""ID"" FROM mails
    WHERE ""account_type"" = @account_type AND ""account_id"" = @account_id
      AND ""spam_status"" = 2
      AND COALESCE(NULLIF(""received_date_tick"", 0), ""sent_date_tick"") < @cutoff_tick);";
			const string recordSql = PurgedMailSql.RecordWhere + @"""account_type"" = @account_type AND ""account_id"" = @account_id
  AND ""spam_status"" = 2
  AND COALESCE(NULLIF(""received_date_tick"", 0), ""sent_date_tick"") < @cutoff_tick;";
			const string deleteMailsSql = @"
DELETE FROM mails
WHERE ""account_type"" = @account_type AND ""account_id"" = @account_id
  AND ""spam_status"" = 2
  AND COALESCE(NULLIF(""received_date_tick"", 0), ""sent_date_tick"") < @cutoff_tick;";

			var trans = conn.BeginTransaction();
			try
			{
				await ExecAsync(conn, deleteAttachmentsSql, ct);
				await ExecAsync(conn, recordSql, ct);
				long deleted = await ExecAsync(conn, deleteMailsSql, ct);
				trans.Commit();
				return deleted;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}

		private async Task<long> ExecAsync(OpenedConnection conn, string sql, CancellationToken ct)
		{
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			void P(string name, object value)
			{
				var p = cmd.CreateParameter();
				p.ParameterName = name;
				p.Value = value;
				cmd.Parameters.Add(p);
			}
			P("@account_type", _accountType);
			P("@account_id", _accountId);
			P("@cutoff_tick", _cutoffTick);
			return await cmd.ExecuteNonQueryAsync(ct);
		}
	}

	/// <summary>
	/// メール1件をソフト削除する（is_deleted=1。物理削除はせず添付も残すため、将来「ゴミ箱」から復元可能）。
	/// </summary>
	public sealed class DeleteMailUnitCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly IDbMailService _dbMail;

		public DeleteMailUnitCommand(long mailId, IDbMailService dbMail)
		{
			_mailId = mailId;
			_dbMail = dbMail;
		}

		public override string Name => "DeleteMail";

		protected override Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.SetDeletedAsync(conn, _mailId, true, ct);
	}

	/// <summary>ソフト削除されたメールを復元する（is_deleted=0）。</summary>
	public sealed class RestoreMailUnitCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly IDbMailService _dbMail;

		public RestoreMailUnitCommand(long mailId, IDbMailService dbMail)
		{
			_mailId = mailId;
			_dbMail = dbMail;
		}

		public override string Name => "RestoreMail";

		protected override Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbMail.SetDeletedAsync(conn, _mailId, false, ct);
	}

	/// <summary>
	/// メール1件を物理削除する（本体＋添付を1トランザクションで完全削除。復元不可）。
	/// ゴミ箱からの「完全削除」で使用する。次の受信で戻らないよう、識別番号だけを <c>purged_mails</c> に残す。
	/// </summary>
	public sealed class PurgeMailUnitCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly int _mailId;
		private readonly IDbMailService _dbMail;
		private readonly IDbAttachmentService _dbAttachment;

		public PurgeMailUnitCommand(int mailId, IDbMailService dbMail, IDbAttachmentService dbAttachment)
		{
			_mailId = mailId;
			_dbMail = dbMail;
			_dbAttachment = dbAttachment;
		}

		public override string Name => "PurgeMail";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				await using (var record = conn.CreateCommand())
				{
					record.CommandText = PurgedMailSql.RecordWhere + @"""ID"" = @id;";
					var id = record.CreateParameter();
					id.ParameterName = "@id";
					id.Value = _mailId;
					record.Parameters.Add(id);
					await record.ExecuteNonQueryAsync(ct);
				}
				await _dbAttachment.DeleteByMailIdAsync(conn, _mailId, ct);
				var ok = await _dbMail.DeleteAsync(conn, _mailId, ct);
				trans.Commit();
				return ok;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>アカウント1件を物理削除する（受信済みメールは残す）。戻り値＝成否。</summary>
	public sealed class DeleteAccountUnitCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _accountId;
		private readonly IDbAccountService _dbAccount;

		public DeleteAccountUnitCommand(long accountId, IDbAccountService dbAccount)
		{
			_accountId = accountId;
			_dbAccount = dbAccount;
		}

		public override string Name => "DeleteAccount";

		protected override Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbAccount.DeleteAsync(conn, _accountId, ct);
	}

	/// <summary>
	/// アカウントの表示順をまとめて確定する。渡された順序どおりに 0 始まりの連番（<c>sort_order</c>）を振る。
	/// 1 トランザクションで行い、1 件でも存在しない ID が混じっていれば何も変えずに <c>false</c> を返す
	/// （「全部反映されるか、何も変わらないか」）。ID の重複も同じく不成立とする（連番が一意に決まらないため）。
	/// 空または null の場合は何もせず <c>true</c>。呼び出し側は常に全アカウントの ID を渡す前提で、
	/// 一覧に含まれない既存アカウントの扱いは規定しない。
	/// </summary>
	public sealed class ReorderAccountsCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly IReadOnlyList<long> _orderedAccountIds;

		public ReorderAccountsCommand(IReadOnlyList<long>? orderedAccountIds)
		{
			_orderedAccountIds = orderedAccountIds ?? Array.Empty<long>();
		}

		public override string Name => $"ReorderAccounts[{_orderedAccountIds.Count}]";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			if (_orderedAccountIds.Count == 0) return true;

			// 重複 ID は連番が一意に決まらない。書き込み前に拒否する。
			if (new HashSet<long>(_orderedAccountIds).Count != _orderedAccountIds.Count) return false;

			const string sql = "UPDATE accounts SET sort_order = @i WHERE ID = @id;";

			var trans = conn.BeginTransaction();
			try
			{
				for (var i = 0; i < _orderedAccountIds.Count; i++)
				{
					await using var cmd = conn.CreateCommand();
					cmd.CommandText = sql;

					var pi = cmd.CreateParameter();
					pi.ParameterName = "@i";
					pi.Value = i;
					cmd.Parameters.Add(pi);

					var pid = cmd.CreateParameter();
					pid.ParameterName = "@id";
					pid.Value = _orderedAccountIds[i];
					cmd.Parameters.Add(pid);

					var affected = await cmd.ExecuteNonQueryAsync(ct);
					if (affected == 0)
					{
						// 存在しない ID。ここまでの更新を取り消して不成立を返す（想定内の拒否＝例外にしない）。
						trans.Rollback();
						return false;
					}
				}

				trans.Commit();
				return true;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>ドメインを許可リストに追加する。</summary>
	public sealed class AllowDomainCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly string _domain;
		private readonly IDbAllowedDomainService _dbAllowed;

		public AllowDomainCommand(string domain, IDbAllowedDomainService dbAllowed)
		{
			_domain = domain;
			_dbAllowed = dbAllowed;
		}

		public override string Name => "AllowDomain";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			await _dbAllowed.AddAsync(conn, _domain, ct);
			return true;
		}
	}

	/// <summary>受信サイクルの記録（sync_logs）を1件挿入する。戻り値＝true。</summary>
	public sealed class InsertSyncLogCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly SyncLogDTO _dto;
		private readonly IDbSyncLogService _dbSyncLog;

		public InsertSyncLogCommand(SyncLogDTO dto, IDbSyncLogService dbSyncLog)
		{
			_dto = dto;
			_dbSyncLog = dbSyncLog;
		}

		public override string Name => "InsertSyncLog";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			await _dbSyncLog.InsertAsync(conn, _dto, ct);
			return true;
		}
	}

	/// <summary>アカウントオプションを保存する（INSERT/UPDATE 自動判定）。戻り値＝ID。</summary>
	public sealed class SaveAccountOptionsCommand : CommandBase<OpenedConnection, long>
	{
		private readonly AccountOptionsDTO _dto;
		private readonly IDbAccountOptionsService _dbOptions;

		public SaveAccountOptionsCommand(AccountOptionsDTO dto, IDbAccountOptionsService dbOptions)
		{
			_dto = dto;
			_dbOptions = dbOptions;
		}

		public override string Name => "SaveAccountOptions";

		/// <summary>利用者が完了を待つ保存のため、受信メールの大量保存より先に処理する（<see cref="SaveAccountUnitCommand"/> と同じ）。</summary>
		public override CommandPriority Priority => CommandPriority.High;

		protected override Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
			=> _dbOptions.SaveAsync(conn, _dto, ct);
	}

	/// <summary>
	/// アカウント本体（と任意でオプション）を1トランザクションで原子的に保存する。戻り値＝ID。
	/// 併せて、テンプレート（<see cref="FolderTemplate"/>）のシステムフォルダ（受信トレイ/送信済み/ごみ箱）を
	/// 同一トランザクションで用意する（冪等。新規作成直後からフォルダが存在するようにする）。
	/// </summary>
	public sealed class SaveAccountUnitCommand : CommandBase<OpenedConnection, long>
	{
		private readonly AccountDTO _account;
		private readonly AccountOptionsDTO? _options;
		private readonly IDbAccountService _dbAccount;
		private readonly IDbAccountOptionsService _dbOptions;
		private readonly IDbFolderService _dbFolder;

		public SaveAccountUnitCommand(AccountDTO account, AccountOptionsDTO? options, IDbAccountService dbAccount, IDbAccountOptionsService dbOptions, IDbFolderService dbFolder)
		{
			_account = account;
			_options = options;
			_dbAccount = dbAccount;
			_dbOptions = dbOptions;
			_dbFolder = dbFolder;
		}

		public override string Name => "SaveAccountUnit";

		/// <summary>
		/// ユーザーが設定画面で押した「保存」であり、画面はこの完了を待っている。
		/// 通常優先だと受信メールの大量保存（数百〜千件の本文・添付）の後ろに並び、
		/// 数十分「保存しても反応がない」状態になるため、高優先で先に処理する。
		/// </summary>
		public override CommandPriority Priority => CommandPriority.High;

		protected override async Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				var id = await _dbAccount.SaveAccountAsync(conn, _account, ct);
				if (_options != null)
				{
					_options.AccountId = id;
					await _dbOptions.SaveAsync(conn, _options, ct);
				}
				// テンプレートのシステムフォルダを用意（冪等）。
				await _dbFolder.EnsureSystemFoldersAsync(conn, id, ct);
				trans.Commit();
				return id;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>指定アカウントにテンプレートのシステムフォルダを用意する（冪等・既存アカウントのバックフィル用）。戻り値＝true。</summary>
	public sealed class EnsureSystemFoldersCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _accountId;
		private readonly IDbFolderService _dbFolder;

		public EnsureSystemFoldersCommand(long accountId, IDbFolderService dbFolder)
		{
			_accountId = accountId;
			_dbFolder = dbFolder;
		}

		public override string Name => "EnsureSystemFolders";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				await _dbFolder.EnsureSystemFoldersAsync(conn, _accountId, ct);
				trans.Commit();
				return true;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// ビューフォルダ（<c>folder_type='view'</c>）を1件作成し、条件（<c>folder_rules</c>）を併せて保存する。
	/// フォルダ挿入とルール保存を同一トランザクションで行う。戻り値＝新規フォルダID。
	/// </summary>
	public sealed class CreateViewFolderCommand : CommandBase<OpenedConnection, long>
	{
		private readonly FolderDTO _folder;
		private readonly IReadOnlyList<FolderRuleDTO> _rules;
		private readonly IDbFolderService _dbFolder;
		private readonly IDbFolderRuleService _dbFolderRule;

		public CreateViewFolderCommand(FolderDTO folder, IReadOnlyList<FolderRuleDTO> rules, IDbFolderService dbFolder, IDbFolderRuleService dbFolderRule)
		{
			_folder = folder;
			_rules = rules ?? new List<FolderRuleDTO>();
			_dbFolder = dbFolder;
			_dbFolderRule = dbFolderRule;
		}

		public override string Name => "CreateViewFolder";

		protected override async Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				var folderId = await _dbFolder.InsertAsync(conn, _folder, ct);
				await _dbFolderRule.ReplaceForFolderAsync(conn, folderId, _rules, ct);
				trans.Commit();
				return folderId;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// ビューフォルダ（保存検索）1件を削除する（条件 <c>folder_rules</c> も併せて削除・トランザクション）。
	/// 子フォルダを持つ場合は削除せず <see cref="InvalidOperationException"/>。
	/// システムフォルダ・ビュー以外の ID は削除せず false を返す（folder_rules にも触れない）。
	/// </summary>
	public sealed class DeleteViewFolderCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _folderId;
		private readonly IDbFolderService _dbFolder;
		private readonly IDbFolderRuleService _dbFolderRule;

		public DeleteViewFolderCommand(long folderId, IDbFolderService dbFolder, IDbFolderRuleService dbFolderRule)
		{
			_folderId = folderId;
			_dbFolder = dbFolder;
			_dbFolderRule = dbFolderRule;
		}

		public override string Name => "DeleteViewFolder";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				if (await _dbFolder.HasChildrenAsync(conn, _folderId, ct))
					throw new InvalidOperationException($"子フォルダがあるため削除できません (ID={_folderId})。先に子のビューを削除してください。");

				var deleted = await _dbFolder.DeleteViewFolderAsync(conn, _folderId, ct);
				if (deleted)
					await _dbFolderRule.DeleteByFolderAsync(conn, _folderId, ct);
				trans.Commit();
				return deleted;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// ビューフォルダの条件（<c>folder_rules</c>）を丸ごと置き換える（条件編集の保存）。戻り値＝true。
	/// システムフォルダ（<c>is_system=1</c>。受信トレイ等）は条件を持たないため編集不可
	/// （<see cref="InvalidOperationException"/>）。
	/// </summary>
	public sealed class ReplaceFolderRulesCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _folderId;
		private readonly IReadOnlyList<FolderRuleDTO> _rules;
		private readonly IDbFolderRuleService _dbFolderRule;
		private readonly IDbFolderService? _dbFolder;

		public ReplaceFolderRulesCommand(long folderId, IReadOnlyList<FolderRuleDTO> rules, IDbFolderRuleService dbFolderRule,
			IDbFolderService? dbFolder = null)
		{
			_folderId = folderId;
			_rules = rules ?? new List<FolderRuleDTO>();
			_dbFolderRule = dbFolderRule;
			_dbFolder = dbFolder;
		}

		public override string Name => "ReplaceFolderRules";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				if (_dbFolder != null && await _dbFolder.IsSystemAsync(conn, _folderId, ct))
					throw new InvalidOperationException($"システムフォルダの条件は編集できません (ID={_folderId})。");

				await _dbFolderRule.ReplaceForFolderAsync(conn, _folderId, _rules, ct);
				trans.Commit();
				return true;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>メールに拡張属性の値を設定する（UPSERT。値が空なら未設定に戻す）。戻り値＝true。</summary>
	public sealed class SetMailAttributeValueCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _mailId;
		private readonly long _attributeId;
		private readonly string _value;
		private readonly IDbMailAttributeService _dbMailAttribute;

		public SetMailAttributeValueCommand(long mailId, long attributeId, string value, IDbMailAttributeService dbMailAttribute)
		{
			_mailId = mailId;
			_attributeId = attributeId;
			_value = value ?? string.Empty;
			_dbMailAttribute = dbMailAttribute;
		}

		public override string Name => "SetMailAttributeValue";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				await _dbMailAttribute.SetValueAsync(conn, _mailId, _attributeId, _value, ct);
				trans.Commit();
				return true;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>拡張属性の定義を1件挿入する。戻り値＝新規属性ID。</summary>
	public sealed class InsertMailAttributeCommand : CommandBase<OpenedConnection, long>
	{
		private readonly MailAttributeDTO _dto;
		private readonly IDbMailAttributeService _dbMailAttribute;

		public InsertMailAttributeCommand(MailAttributeDTO dto, IDbMailAttributeService dbMailAttribute)
		{
			_dto = dto;
			_dbMailAttribute = dbMailAttribute;
		}

		public override string Name => "InsertMailAttribute";

		protected override async Task<long> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				var id = await _dbMailAttribute.InsertAsync(conn, _dto, ct);
				trans.Commit();
				return id;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>拡張属性の定義を1件更新する（name/type/options/sort_order）。戻り値＝更新成否。</summary>
	public sealed class UpdateMailAttributeCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly MailAttributeDTO _dto;
		private readonly IDbMailAttributeService _dbMailAttribute;

		public UpdateMailAttributeCommand(MailAttributeDTO dto, IDbMailAttributeService dbMailAttribute)
		{
			_dto = dto;
			_dbMailAttribute = dbMailAttribute;
		}

		public override string Name => "UpdateMailAttribute";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				var ok = await _dbMailAttribute.UpdateAsync(conn, _dto, ct);
				trans.Commit();
				return ok;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>
	/// 拡張属性の定義編集（削除・更新・追加）を1トランザクションでまとめて反映する。
	/// 全件成功して commit するか、何も書かずにロールバックするかのどちらかで、部分適用は起こらない。
	/// </summary>
	/// <remarks>
	/// 既存の <see cref="InsertMailAttributeCommand"/> / <see cref="UpdateMailAttributeCommand"/> /
	/// <see cref="DeleteMailAttributeCommand"/> は<b>それぞれが</b> <c>BeginTransaction</c> するため、
	/// ここからは呼ばない。<see cref="IDbMailAttributeService"/> のメソッドを直接呼び、
	/// このコマンドが張ったトランザクションの中で実行する。
	///
	/// 削除の参照チェックは<b>書き込みを始める前に全件</b>行う。1件目を消してから3件目で拒否に気づくと、
	/// 付与値の道連れ削除の分だけデータが失われる。全件まとめて拒否を返せば、利用者は1件ずつ試し直さずに済む。
	/// </remarks>
	public sealed class ApplyMailAttributeBatchCommand : CommandBase<OpenedConnection, MailAttributeBatchResult>
	{
		private readonly IReadOnlyList<long> _deleteIds;
		private readonly IReadOnlyList<MailAttributeDTO> _updates;
		private readonly IReadOnlyList<MailAttributeDTO> _inserts;
		private readonly IDbMailAttributeService _dbMailAttribute;

		public ApplyMailAttributeBatchCommand(MailAttributeBatch batch, IDbMailAttributeService dbMailAttribute)
		{
			var b = batch ?? MailAttributeBatch.Empty;
			_deleteIds = b.DeleteIds ?? Array.Empty<long>();
			_updates = b.Updates ?? Array.Empty<MailAttributeDTO>();
			_inserts = b.Inserts ?? Array.Empty<MailAttributeDTO>();
			_dbMailAttribute = dbMailAttribute;
		}

		public override string Name => $"ApplyMailAttributeBatch[-{_deleteIds.Count}/~{_updates.Count}/+{_inserts.Count}]";

		protected override async Task<MailAttributeBatchResult> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				// 1) 削除対象を全件チェックする（1件でも参照されていれば何も書かない）。
				var rejectedIds = new List<long>();
				var viewNames = new List<string>();
				var seenViewNames = new HashSet<string>();
				foreach (var id in _deleteIds)
				{
					var referencing = await _dbMailAttribute.GetReferencingViewNamesAsync(conn, id, ct);
					if (referencing.Count == 0) continue;

					rejectedIds.Add(id);
					foreach (var name in referencing)
					{
						if (seenViewNames.Add(name)) viewNames.Add(name);
					}
				}

				if (rejectedIds.Count > 0)
				{
					// 想定内の拒否。ここまで書き込みは無いが、読み取り分のトランザクションを閉じる。
					trans.Rollback();
					return MailAttributeBatchResult.Rejected(rejectedIds, viewNames);
				}

				// 2) 削除 → 更新 → 追加 の順に適用する。
				//    削除を先にするのは、同じバッチで「消してから同名を作り直す」編集を成立させるため。
				foreach (var id in _deleteIds)
				{
					await _dbMailAttribute.DeleteAsync(conn, id, ct);
				}
				foreach (var dto in _updates)
				{
					await _dbMailAttribute.UpdateAsync(conn, dto, ct);
				}
				var insertedIds = new List<long>(_inserts.Count);
				foreach (var dto in _inserts)
				{
					insertedIds.Add(await _dbMailAttribute.InsertAsync(conn, dto, ct));
				}

				trans.Commit();
				return MailAttributeBatchResult.Success(insertedIds);
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}

	/// <summary>拡張属性の定義を削除する（その属性の全メール値も連動削除）。戻り値＝削除成否。</summary>
	public sealed class DeleteMailAttributeCommand : CommandBase<OpenedConnection, bool>
	{
		private readonly long _attributeId;
		private readonly IDbMailAttributeService _dbMailAttribute;

		public DeleteMailAttributeCommand(long attributeId, IDbMailAttributeService dbMailAttribute)
		{
			_attributeId = attributeId;
			_dbMailAttribute = dbMailAttribute;
		}

		public override string Name => "DeleteMailAttribute";

		protected override async Task<bool> RunAsync(OpenedConnection conn, CancellationToken ct)
		{
			var trans = conn.BeginTransaction();
			try
			{
				var ok = await _dbMailAttribute.DeleteAsync(conn, _attributeId, ct);
				trans.Commit();
				return ok;
			}
			catch
			{
				trans.Rollback();
				throw;
			}
		}
	}
}
