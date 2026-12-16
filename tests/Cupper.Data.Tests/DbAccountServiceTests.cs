using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="DbAccountService"/> の読み書き経路の検証（Phase 3「テスト拡充」）。
	///
	/// これまで自動テストが1件も無かった経路であり、とくに<b>パスワード列の暗号化往復</b>を主眼にする。
	/// 列に値が入っただけでは仕様充足とみなさず、①保存後の生の列が平文でないこと ②読み取りで
	/// 平文へ戻ること ③復号に失敗したときに暗号文をパスワードとして返さないこと、を確認する。
	///
	/// <see cref="CryptoUtil"/> はプロセス全体で共有される static 鍵を持つため、テストごとに
	/// 一時ディレクトリの鍵で <see cref="CryptoUtil.Init"/> し直す。アセンブリ単位で並列実行を
	/// 無効化してある（<c>AssemblyInfo.cs</c>）ので、他クラスの鍵設定とは競合しない。
	/// 一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbAccountServiceTests : IDisposable
	{
		private readonly string _root;
		private readonly DbAccountService _svc;

		public DbAccountServiceTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));
			_svc = new DbAccountService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try
			{
				// 鍵ファイルには ReadOnly|Hidden が付くため、属性を外してから削除する
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				Directory.Delete(_root, recursive: true);
			}
			catch
			{
				// 一時領域のため無視
			}
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static string Text(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
		}

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static void Exec(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static AccountDTO Account(
			string mailAddress,
			string password = "p@ssw0rd-日本語",
			string name = "テスト",
			EnumAccountType type = EnumAccountType.POP3,
			long id = 0) => new()
			{
				ID = id,
				BaseAccount = new BaseAccountDTO
				{
					AccountType = type,
					AccountName = name,
					MailAddress = mailAddress,
					Password = password,
				},
				Pop3Account = new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect },
				ImapAccount = new ImapAccountDTO { ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = EnumSslOption.Auto },
				SmtpAccount = new SmtpAccountDTO { SmtpHost = "smtp.example.com", SmtpPort = 587, SmtpSsl = EnumSslOption.StartTls },
			};

		// ───────── 保存と読み取りの往復 ─────────

		[Fact]
		public async Task Insert_ThenGetById_RoundTripsEveryField()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com"));

			var got = await _svc.GetByIdAsync(conn, id);

			got.Should().NotBeNull();
			got!.ID.Should().Be(id);
			got.BaseAccount.AccountType.Should().Be(EnumAccountType.POP3);
			got.BaseAccount.AccountName.Should().Be("テスト");
			got.BaseAccount.MailAddress.Should().Be("a@example.com");
			got.BaseAccount.Password.Should().Be("p@ssw0rd-日本語", "パスワードは復号して返す");
			got.Pop3Account.Should().Be(new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect });
			got.ImapAccount.Should().Be(new ImapAccountDTO { ImapHost = "imap.example.com", ImapPort = 993, ImapSsl = EnumSslOption.Auto });
			got.SmtpAccount.Should().Be(new SmtpAccountDTO { SmtpHost = "smtp.example.com", SmtpPort = 587, SmtpSsl = EnumSslOption.StartTls });
		}

		[Fact]
		public async Task Insert_StoresPasswordEncrypted_NotAsPlainText()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com", password: "plain-secret"));

			var stored = Text(conn, $@"SELECT ""password"" FROM ""accounts"" WHERE ""ID""={id}");

			stored.Should().NotBe("plain-secret", "DB へ平文のパスワードを残してはならない");
			stored.Should().NotBeEmpty();
			CryptoUtil.Decrypt(stored).Should().Be("plain-secret", "保存されているのは同じ鍵で復号できる暗号文である");
		}

		[Fact]
		public async Task Insert_WithEmptyPassword_StoresEmptyAndReadsBackEmpty()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com", password: string.Empty));

			Text(conn, $@"SELECT ""password"" FROM ""accounts"" WHERE ""ID""={id}")
				.Should().BeEmpty("空パスワードは暗号化せずそのまま（Encrypt が素通しする）");
			(await _svc.GetByIdAsync(conn, id))!.BaseAccount.Password.Should().BeEmpty();
		}

		[Fact]
		public async Task GetById_WhenPasswordCannotBeDecrypted_ReturnsEmpty_NotTheCipherText()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com", password: "plain-secret"));

			// 暗号文の「形式」は保ったまま1バイト壊す（鍵不一致・改ざんと同じ状態を作る）
			var blob = Convert.FromBase64String(Text(conn, $@"SELECT ""password"" FROM ""accounts"" WHERE ""ID""={id}"));
			blob[^1] ^= 0xFF;
			Exec(conn, $@"UPDATE ""accounts"" SET ""password""='{Convert.ToBase64String(blob)}' WHERE ""ID""={id}");

			var got = await _svc.GetByIdAsync(conn, id);

			got.Should().NotBeNull("復号に失敗してもアカウントの読み込み自体は続行する");
			got!.BaseAccount.Password.Should().BeEmpty(
				"暗号文をそのままパスワードとして使わせない（認証はクリーンに失敗させる）");
			got.BaseAccount.MailAddress.Should().Be("a@example.com");
		}

		[Fact]
		public async Task GetById_WithLegacyPlainTextPassword_ReturnsItAsIs()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com"));
			// 暗号化導入前に保存された値（Base64 ですらない）を再現する
			Exec(conn, $@"UPDATE ""accounts"" SET ""password""='legacy-plain!' WHERE ""ID""={id}");

			(await _svc.GetByIdAsync(conn, id))!.BaseAccount.Password
				.Should().Be("legacy-plain!", "暗号文の形式でない値は旧平文とみなして素通しする（移行期の互換）");
		}

		[Fact]
		public async Task GetById_WhenNotFound_ReturnsNull()
		{
			using var conn = Open();
			(await _svc.GetByIdAsync(conn, 999)).Should().BeNull();
		}

		[Fact]
		public async Task GetById_WithUnknownEnumText_FallsBackToDefault()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com"));
			Exec(conn, $@"UPDATE ""accounts"" SET ""account_type""='SOMETHING', ""pop3_ssl""='' WHERE ""ID""={id}");

			var got = await _svc.GetByIdAsync(conn, id);

			got!.BaseAccount.AccountType.Should().Be(EnumAccountType.None, "未知の種別は既定値へ寄せる（読み込み自体は失敗させない）");
			got.Pop3Account.Pop3Ssl.Should().Be(EnumSslOption.None);
		}

		[Fact]
		public async Task GetAll_OrdersById()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Account("b@example.com", name: "1番目"));
			await _svc.InsertAsync(conn, Account("a@example.com", name: "2番目"));

			var all = await _svc.GetAllAsync(conn);

			all.Should().HaveCount(2);
			all[0].BaseAccount.AccountName.Should().Be("1番目", "メールアドレス順ではなく ID 順");
			all[1].BaseAccount.AccountName.Should().Be("2番目");
		}

		[Fact]
		public async Task GetByMailAddress_ReturnsThatAccount_AndNullWhenMissing()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Account("a@example.com", name: "A"));
			await _svc.InsertAsync(conn, Account("b@example.com", name: "B"));

			(await _svc.GetByMailAddressAsync(conn, "b@example.com"))!.BaseAccount.AccountName.Should().Be("B");
			(await _svc.GetByMailAddressAsync(conn, "c@example.com")).Should().BeNull();
		}

		[Fact]
		public async Task Insert_WithDuplicateMailAddress_Throws()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Account("a@example.com"));

			Func<Task> act = () => _svc.InsertAsync(conn, Account("a@example.com", name: "別名"));

			await act.Should().ThrowAsync<SqliteException>("mail_address は UNIQUE 制約（重複アカウントを作らせない）");
		}

		// ───────── 更新・削除 ─────────

		[Fact]
		public async Task Update_ChangesEveryField_AndReEncryptsPassword()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com", password: "old"));
			var before = Text(conn, $@"SELECT ""password"" FROM ""accounts"" WHERE ""ID""={id}");

			var updated = Account("new@example.com", password: "new", name: "更新後", type: EnumAccountType.IMAP, id: id);
			updated.ImapAccount = new ImapAccountDTO { ImapHost = "imap2.example.com", ImapPort = 143, ImapSsl = EnumSslOption.StartTlsWhenAvailable };

			(await _svc.UpdateAsync(conn, updated)).Should().BeTrue();

			var got = await _svc.GetByIdAsync(conn, id);
			got!.BaseAccount.AccountType.Should().Be(EnumAccountType.IMAP);
			got.BaseAccount.AccountName.Should().Be("更新後");
			got.BaseAccount.MailAddress.Should().Be("new@example.com");
			got.BaseAccount.Password.Should().Be("new");
			got.ImapAccount.ImapHost.Should().Be("imap2.example.com");
			got.ImapAccount.ImapPort.Should().Be(143);
			got.ImapAccount.ImapSsl.Should().Be(EnumSslOption.StartTlsWhenAvailable);

			Text(conn, $@"SELECT ""password"" FROM ""accounts"" WHERE ""ID""={id}")
				.Should().NotBe(before, "更新でもパスワードは暗号化し直される");
		}

		[Fact]
		public async Task UpdateById_WhenIdDoesNotExist_ReturnsFalse()
		{
			using var conn = Open();
			(await _svc.UpdateByIdAsync(conn, 999, Account("a@example.com"))).Should().BeFalse();
			Scalar(conn, @"SELECT COUNT(*) FROM ""accounts""").Should().Be(0, "空振りの更新で行を作ってはならない");
		}

		[Fact]
		public async Task Delete_RemovesTheRow_AndReturnsFalseWhenNothingMatched()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com"));

			(await _svc.DeleteAsync(conn, id)).Should().BeTrue();
			(await _svc.GetByIdAsync(conn, id)).Should().BeNull();
			(await _svc.DeleteAsync(conn, id)).Should().BeFalse("2回目は対象が無い");
		}

		[Fact]
		public async Task Delete_DoesNotCascadeToAccountOptions()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com"));
			Exec(conn, $@"INSERT INTO ""account_options"" (""account_id"") VALUES ({id});");

			await _svc.DeleteAsync(conn, id);

			// 外部キー制約もカスケード削除も無い。オプション行の後始末は呼び出し側
			// （DbAccountOptionsService.DeleteByAccountIdAsync）の責務であることを現行挙動として固定する。
			Scalar(conn, $@"SELECT COUNT(*) FROM ""account_options"" WHERE ""account_id""={id}")
				.Should().Be(1, "アカウント削除では account_options は消えない");
		}

		// ───────── SaveAccountAsync の分岐 ─────────

		[Fact]
		public async Task SaveAccount_WithExistingId_UpdatesInPlace()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Account("a@example.com", name: "保存前"));

			var savedId = await _svc.SaveAccountAsync(conn, Account("a@example.com", name: "保存後", id: id));

			savedId.Should().Be(id);
			Scalar(conn, @"SELECT COUNT(*) FROM ""accounts""").Should().Be(1, "行を増やさない");
			(await _svc.GetByIdAsync(conn, id))!.BaseAccount.AccountName.Should().Be("保存後");
		}

		[Fact]
		public async Task SaveAccount_WithZeroId_Inserts()
		{
			using var conn = Open();
			var savedId = await _svc.SaveAccountAsync(conn, Account("a@example.com"));

			savedId.Should().BeGreaterThan(0);
			(await _svc.GetByIdAsync(conn, savedId)).Should().NotBeNull();
		}

		[Fact]
		public async Task SaveAccount_WithUnknownId_InsertsUnderANewlyAssignedId()
		{
			using var conn = Open();
			var savedId = await _svc.SaveAccountAsync(conn, Account("a@example.com", id: 999));

			savedId.Should().NotBe(999, "存在しない ID は新規作成へ回り、ID は採番し直される");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""accounts"" WHERE ""ID""={savedId}").Should().Be(1);
			Scalar(conn, @"SELECT COUNT(*) FROM ""accounts"" WHERE ""ID""=999").Should().Be(0);
		}
	}
}
