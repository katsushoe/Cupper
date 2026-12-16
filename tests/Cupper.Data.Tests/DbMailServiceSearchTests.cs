using System;
using System.IO;
using System.Linq;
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
	/// text_body / html_body を at-rest 圧縮しても検索が本文を拾えることの検証。
	/// FTS（search_text 索引）と LIKE フォールバック（3文字以上は search_text、2文字以下はヘッダ）の
	/// 双方で、本文にしか無い語が見つかることを確認する。完全オフライン。
	/// </summary>
	public sealed class DbMailServiceSearchTests : IDisposable
	{
		private readonly string _root;

		public DbMailServiceSearchTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static EmailDTO NewMail(string subject, string textBody) => new EmailDTO
		{
			AccountType = EnumAccountType.IMAP,
			AccountID = 1,
			Headers = new[] { "" },
			From = new[] { "alice@example.com" },
			To = new[] { "bob@example.com" },
			Cc = Array.Empty<string>(),
			Subject = subject,
			TextBody = textBody,
			HtmlBody = "<html>" + textBody + "</html>",
			MessageId = "mid-" + Guid.NewGuid().ToString("N"),
			BodyFetched = true,
			SentDate = new DateTime(2026, 1, 1),
			ReceivedDate = new DateTime(2026, 1, 1),
		};

		[Fact]
		public async Task Insert_StoresBodiesAsCompressedBlob()
		{
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			// 本文にしか無い語 "zephyrus" を含め、圧縮閾値(64文字)を超える本文にする。
			var body = string.Concat(Enumerable.Repeat("zephyrus keyword body content ", 8));
			long id;
			using (var conn = Open())
				id = await svc.InsertAsync(conn, NewMail("xy-report", body));

			using (var c = new SqliteConnection(MailDbConnection.ConnectionString))
			{
				c.Open();
				using var cmd = c.CreateCommand();
				cmd.CommandText = @"SELECT typeof(""text_body""), typeof(""html_body"") FROM ""mails"" WHERE ""ID""=@id;";
				var p = cmd.CreateParameter(); p.ParameterName = "@id"; p.Value = id; cmd.Parameters.Add(p);
				using var r = cmd.ExecuteReader();
				r.Read();
				r.GetString(0).Should().Be("blob"); // text_body 圧縮済み
				r.GetString(1).Should().Be("blob"); // html_body 圧縮済み
			}
		}

		[Fact]
		public async Task Search_FtsPath_FindsBodyOnlyWord()
		{
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			var body = string.Concat(Enumerable.Repeat("zephyrus keyword body content ", 8));
			using var conn = Open();
			await svc.InsertAsync(conn, NewMail("xy-report", body));

			// 全語が3文字以上 → FTS（search_text 索引）。本文だけにある語で一致し、往復復元も一致。
			var hits = await svc.SearchAsync(conn, "zephyrus");
			hits.Should().HaveCount(1);
			hits[0].TextBody.Should().Be(body);
			hits[0].HtmlBody.Should().Be("<html>" + body + "</html>");
		}

		[Fact]
		public async Task Search_LikeFallback_FindsBodyWord_WhenShortTermForcesLike()
		{
			var svc = new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));
			var body = string.Concat(Enumerable.Repeat("zephyrus keyword body content ", 8));
			using var conn = Open();
			await svc.InsertAsync(conn, NewMail("xy-report", body));

			// "xy"（2文字）を含むため LIKE フォールバックへ。
			//  - "zephyrus"(>=3) は search_text（本文含む）で一致
			//  - "xy"(<3) は subject ヘッダで一致
			var both = await svc.SearchAsync(conn, "zephyrus xy");
			both.Should().HaveCount(1, "本文語は圧縮後も search_text 経由で LIKE 一致するはず");

			// 短い語はヘッダのみ対象＝本文にしか無い語では引っかからない（AND で 0 件）。
			var headerOnly = await svc.SearchAsync(conn, "zephyrus qq");
			headerOnly.Should().BeEmpty("2文字語 'qq' はヘッダに無く、本文は短い語の対象外のため 0 件");
		}
	}
}
