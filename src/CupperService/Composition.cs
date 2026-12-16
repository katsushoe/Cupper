using Cupper.App;
using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;

namespace CupperService
{
	/// <summary>
	/// CupperService（OSS 実行アプリ）のコンポジションルート。起動時に全サービスを生成し、
	/// コンストラクタ注入で配線して <see cref="CupperFacade"/> を組み立てる。
	/// サービスロケータ（GetService）は使わない。
	/// 具象クラスの生成（new）と DI の組み立ては実行アプリ側で行う（ライブラリには置かない）。
	/// </summary>
	internal static class Composition
	{
		/// <summary>
		/// 依存を生成・配線して CupperFacade を返す。
		/// 設定・暗号化キー初期化（CryptoUtil.Init）後に呼ぶこと（DBパスが必要なため）。
		/// </summary>
		public static CupperFacade Create()
		{
			var provider = MailDbConnection.Provider;

			// DB writer プロセッサ（全書き込みを単一接続・単一コンシューマで直列化）
			var dbWriter = new DbWriterProcessor("DbWriter[cupper_mail]", provider);

			// DB reader プロセッサのプール（読み取りを最大4本で並列化。writer と WAL で並行）
			var dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				4, (key, idx) => new DbReaderProcessor($"DbReader[cupper_mail#{idx}]", provider));

			// DB サービス（Cupper.Mail.Services）
			var dbAccount        = new DbAccountService(provider);
			var dbMail           = new DbMailService(provider);
			var dbAttachment     = new DbAttachmentService(provider);
			var dbAccountOptions = new DbAccountOptionsService(provider);
			var dbMailField      = new DbMailFieldService(provider);
			var dbAllowedDomain  = new DbAllowedDomainService(provider);
			var dbSyncLog        = new DbSyncLogService(provider);
			var dbFolder         = new DbFolderService(provider);
			var dbFolderRule     = new DbFolderRuleService(provider);
			var dbMailAttribute  = new DbMailAttributeService(provider);

			// メール送受信・ドメイン評判
			// 評判スキャンは Pro（CupperStorm）が実スキャナを注入する。OSS 単体は Null 実装（全 Unknown）。
			var pop3             = new Pop3Service();
			var imap             = new ImapService();
			var smtp             = new SmtpService();
			var domainReputation = new NullDomainReputationService();

			// SMTP 送信プロセッサ（送信を逐次キュー処理。進捗はイベントで通知）
			var smtpSender = new SmtpSendProcessor(smtp);
			smtpSender.Start();

			// 上位サービス（受信は AccountManager がアカウント別 MailReader=CupperTask を並列起動）
			var accountManager = new AccountManager(
				dbAccount, dbAccountOptions, dbFolder, dbWriter,
				pop3, imap, dbMail, dbAttachment, dbMailField, dbSyncLog, dbReaderPool);

			return new CupperFacade(
				accountManager,
				dbMail, dbAttachment, dbMailField, dbAccountOptions, dbAllowedDomain, domainReputation, pop3, imap, dbFolder,
				dbFolderRule, dbMailAttribute, dbWriter,
				dbSyncLog, smtp, smtpSender);
		}
	}
}
