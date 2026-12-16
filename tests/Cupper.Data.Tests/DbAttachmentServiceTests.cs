using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="DbAttachmentService"/> の読み書き経路の検証（Phase 3「テスト拡充」）。
	///
	/// 主眼は2つ。①<c>SaveAttachmentAsync</c> の upsert 判定が
	/// 「<c>mail_id</c> ＋ <c>file_name</c>」であること（同じ添付を二重に持たない）。
	/// ②保存境界の <see cref="AttachmentCodec"/> がサービス経由でも効き、
	/// <b>DB には base64 文字列ではなく BLOB が入り、読み出しでは元の base64 へ戻る</b>こと。
	///
	/// コーデック単体は <c>AttachmentCodecTests</c> が持つため、ここでは重複させず
	/// 「サービスを通したときに実際にその形で入っているか」だけを見る。
	/// 一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbAttachmentServiceTests : IDisposable
	{
		private readonly string _root;
		private readonly DbAttachmentService _svc;

		public DbAttachmentServiceTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_svc = new DbAttachmentService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static object? Raw(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return cmd.ExecuteScalar();
		}

		private static long Scalar(OpenedConnection conn, string sql) => Convert.ToInt64(Raw(conn, sql));

		private static void Exec(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		/// <summary>圧縮が効くテキスト（同じ語の繰り返し）。</summary>
		private static string TextBase64(int repeat = 200) =>
			Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("添付テキスト行\r\n", repeat))));

		/// <summary>圧縮が効かないバイナリ（擬似乱数で埋める。seed 固定で再現可能）。</summary>
		private static string BinaryBase64(int size = 512)
		{
			var bytes = new byte[size];
			new Random(1234).NextBytes(bytes);
			return Convert.ToBase64String(bytes);
		}

		private static AttachmentDto Attachment(
			long mailId,
			string fileName,
			string base64,
			string contentType = "text/plain",
			long tick = 100,
			long id = 0) => new()
			{
				ID = id,
				MailId = mailId,
				Base64Content = base64,
				ContentType = contentType,
				FileName = fileName,
				FileSize = base64.Length,
				CreatedDateText = "2026-08-09",
				CreatedDateTick = tick,
			};

		// ───────── 保存形式（AttachmentCodec がサービス経由で効くこと） ─────────

		[Fact]
		public async Task Insert_TextAttachment_IsStoredAsCompressedBlob_AndRoundTrips()
		{
			using var conn = Open();
			var base64 = TextBase64();
			var id = await _svc.InsertAsync(conn, Attachment(1, "a.txt", base64, "text/plain"));

			var stored = Raw(conn, $@"SELECT ""base64_content"" FROM ""attachments"" WHERE ""ID""={id}");

			stored.Should().BeOfType<byte[]>("テキスト系は BLOB へ符号化して保存する");
			var blob = (byte[])stored!;
			blob[0].Should().Be(0x01, "テキスト系で縮むなら deflate マーカーが立つ");
			blob.Length.Should().BeLessThan(base64.Length, "base64 文字列をそのまま入れるより小さいこと");

			(await _svc.GetByIdAsync(conn, (int)id))!.Base64Content
				.Should().Be(base64, "読み出しでは元の base64 文字列へ戻る（DTO・API は無改修）");
		}

		[Fact]
		public async Task Insert_BinaryAttachment_IsStoredAsRawBlob_AndRoundTrips()
		{
			using var conn = Open();
			var base64 = BinaryBase64();
			var id = await _svc.InsertAsync(conn, Attachment(1, "a.png", base64, "image/png"));

			var blob = Raw(conn, $@"SELECT ""base64_content"" FROM ""attachments"" WHERE ""ID""={id}") as byte[];

			blob.Should().NotBeNull("既圧縮形式でも de-base64 して BLOB にはする");
			blob![0].Should().Be(0x00, "再圧縮はせず生バイトのマーカー");
			blob.Length.Should().BeLessThan(base64.Length, "de-base64 だけでも約 25% 減る");

			(await _svc.GetByIdAsync(conn, (int)id))!.Base64Content.Should().Be(base64);
		}

		[Fact]
		public async Task Insert_InvalidBase64_IsStoredUnchanged_AndReadBackUnchanged()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Attachment(1, "a.txt", "not-base64!!", "text/plain"));

			Raw(conn, $@"SELECT ""base64_content"" FROM ""attachments"" WHERE ""ID""={id}")
				.Should().Be("not-base64!!", "base64 として解けない値は触らない（壊さない）");
			(await _svc.GetByIdAsync(conn, (int)id))!.Base64Content.Should().Be("not-base64!!");
		}

		[Fact]
		public async Task Get_LegacyBase64TextRow_IsReadBackAsIs()
		{
			using var conn = Open();
			var base64 = TextBase64(3);
			// 圧縮導入前に保存された行（TEXT のまま）を再現する
			Exec(conn, $@"INSERT INTO ""attachments"" (""mail_id"",""base64_content"",""content_type"",""file_name"")
VALUES (1,'{base64}','text/plain','old.txt');");

			var got = await _svc.GetByMailIdAsync(conn, 1);

			got.Should().ContainSingle();
			got[0].Base64Content.Should().Be(base64, "旧 TEXT 行も無変換で読める（後方互換）");
		}

		// ───────── SaveAttachmentAsync の upsert 判定 ─────────

		[Fact]
		public async Task Save_SameMailAndFileName_UpdatesInPlaceInsteadOfAddingARow()
		{
			using var conn = Open();
			var first = await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", TextBase64(3)));

			var updatedBase64 = TextBase64(5);
			var second = await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", updatedBase64, tick: 200));

			second.Should().Be(first, "同じメールの同じファイル名は同一の添付とみなす");
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments""").Should().Be(1, "行を増やさない");

			var got = await _svc.GetByIdAsync(conn, (int)first);
			got!.Base64Content.Should().Be(updatedBase64);
			got.CreatedDateTick.Should().Be(200);
		}

		[Fact]
		public async Task Save_AssignsTheExistingIdBackOntoTheCallersDto()
		{
			using var conn = Open();
			var first = await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", TextBase64(3)));

			var dto = Attachment(1, "a.txt", TextBase64(4));
			dto.ID.Should().Be(0);

			await _svc.SaveAttachmentAsync(conn, dto);

			dto.ID.Should().Be(first, "呼び出し元の DTO に採番済み ID が書き戻される（副作用）");
		}

		[Fact]
		public async Task Save_SameFileNameUnderAnotherMail_IsASeparateAttachment()
		{
			using var conn = Open();
			var a = await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", TextBase64(3)));
			var b = await _svc.SaveAttachmentAsync(conn, Attachment(2, "a.txt", TextBase64(3)));

			b.Should().NotBe(a, "判定キーは mail_id とファイル名の組");
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments""").Should().Be(2);
		}

		[Fact]
		public async Task Save_WithUnknownId_FallsBackToInsert()
		{
			using var conn = Open();
			var savedId = await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", TextBase64(3), id: 999));

			savedId.Should().NotBe(999, "存在しない ID の UPDATE は 0 件なので新規作成へ回る");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""attachments"" WHERE ""ID""={savedId}").Should().Be(1);
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments"" WHERE ""ID""=999").Should().Be(0);
		}

		[Fact]
		public async Task Save_WithExistingIdButANewFileName_RenamesThatRow()
		{
			using var conn = Open();
			var id = await _svc.SaveAttachmentAsync(conn, Attachment(1, "old.txt", TextBase64(3)));

			var savedId = await _svc.SaveAttachmentAsync(conn, Attachment(1, "new.txt", TextBase64(3), id: id));

			savedId.Should().Be(id, "ID 指定は行の付け替えとして働く（改名しても新しい行を作らない）");
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments""").Should().Be(1);
			(await _svc.GetByIdAsync(conn, (int)id))!.FileName.Should().Be("new.txt");
		}

		[Fact]
		public async Task Save_DoesNotResetScanStatus()
		{
			using var conn = Open();
			var id = await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", TextBase64(3)));
			(await _svc.UpdateScanStatusAsync(conn, id, 1)).Should().BeTrue();

			// 再保存の DTO は ScanStatus=0（既定）だが、UPDATE 文は scan_status を含まない
			await _svc.SaveAttachmentAsync(conn, Attachment(1, "a.txt", TextBase64(4)));

			(await _svc.GetByIdAsync(conn, (int)id))!.ScanStatus
				.Should().Be(1, "スキャン済みの結果を再保存で消してはならない（再スキャンしない設計）");
		}

		// ───────── 取得 ─────────

		[Fact]
		public async Task GetByMailId_ReturnsOnlyThatMail_NewestFirst()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Attachment(1, "古い.txt", TextBase64(3), tick: 100));
			await _svc.InsertAsync(conn, Attachment(1, "新しい.txt", TextBase64(3), tick: 300));
			await _svc.InsertAsync(conn, Attachment(2, "別メール.txt", TextBase64(3), tick: 200));

			var got = await _svc.GetByMailIdAsync(conn, 1);

			got.Select(a => a.FileName).Should().Equal(new[] { "新しい.txt", "古い.txt" },
				"created_date_tick の降順");
		}

		[Fact]
		public async Task GetAll_ReturnsEveryMailsAttachments_NewestFirst()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Attachment(1, "a.txt", TextBase64(3), tick: 100));
			await _svc.InsertAsync(conn, Attachment(2, "b.txt", TextBase64(3), tick: 300));

			(await _svc.GetAllAsync(conn)).Select(a => a.FileName).Should().Equal(new[] { "b.txt", "a.txt" });
		}

		[Fact]
		public async Task GetById_WhenNotFound_ReturnsNull()
		{
			using var conn = Open();
			(await _svc.GetByIdAsync(conn, 999)).Should().BeNull();
		}

		[Fact]
		public async Task FindByMailIdAndFileName_WhenNotFound_ReturnsNull()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Attachment(1, "a.txt", TextBase64(3)));

			(await _svc.FindByMailIdAndFileName(conn, 1, "b.txt")).Should().BeNull();
			(await _svc.FindByMailIdAndFileName(conn, 2, "a.txt")).Should().BeNull();
			(await _svc.FindByMailIdAndFileName(conn, 1, "a.txt")).Should().NotBeNull();
		}

		// ───────── 更新・削除 ─────────

		[Fact]
		public async Task UpdateScanStatus_WhenIdDoesNotExist_ReturnsFalse()
		{
			using var conn = Open();
			(await _svc.UpdateScanStatusAsync(conn, 999, 2)).Should().BeFalse();
		}

		[Fact]
		public async Task UpdateScanStatus_IsReadBackByEveryGetter()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Attachment(1, "a.txt", TextBase64(3)));

			await _svc.UpdateScanStatusAsync(conn, id, 2);

			(await _svc.GetByIdAsync(conn, (int)id))!.ScanStatus.Should().Be(2);
			(await _svc.GetByMailIdAsync(conn, 1))[0].ScanStatus.Should().Be(2);
			(await _svc.FindByMailIdAndFileName(conn, 1, "a.txt"))!.ScanStatus.Should().Be(2);
		}

		[Fact]
		public async Task Delete_RemovesTheRow_AndReturnsFalseWhenNothingMatched()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Attachment(1, "a.txt", TextBase64(3)));

			(await _svc.DeleteAsync(conn, (int)id)).Should().BeTrue();
			(await _svc.GetByIdAsync(conn, (int)id)).Should().BeNull();
			(await _svc.DeleteAsync(conn, (int)id)).Should().BeFalse();
		}

		[Fact]
		public async Task DeleteByMailId_RemovesEveryAttachmentOfThatMail_AndReturnsTheCount()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Attachment(1, "a.txt", TextBase64(3)));
			await _svc.InsertAsync(conn, Attachment(1, "b.txt", TextBase64(3)));
			await _svc.InsertAsync(conn, Attachment(2, "c.txt", TextBase64(3)));

			(await _svc.DeleteByMailIdAsync(conn, 1)).Should().Be(2, "削除件数を返す");
			Scalar(conn, @"SELECT COUNT(*) FROM ""attachments""").Should().Be(1, "他メールの添付は残る");
		}

		[Fact]
		public async Task DeleteByMailId_WhenNothingMatched_ReturnsZero()
		{
			using var conn = Open();
			(await _svc.DeleteByMailIdAsync(conn, 1)).Should().Be(0);
		}
	}
}
