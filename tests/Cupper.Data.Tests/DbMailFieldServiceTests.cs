using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="DbMailFieldService"/>（<c>mail_fields</c>: ヘッダ由来の name→value）の検証（Phase 3「テスト拡充」）。
	///
	/// 主眼は、主キーが「<c>mail_id</c> ＋ <c>name</c>」であることに由来する上書き挙動と、
	/// フィールドがメール単位で隔離されていること。一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbMailFieldServiceTests : IDisposable
	{
		private readonly string _root;
		private readonly DbMailFieldService _svc;

		public DbMailFieldServiceTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_svc = new DbMailFieldService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		[Fact]
		public async Task SaveFields_ThenGetFields_RoundTripsEveryEntry()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string>
			{
				["X-Mailer"] = "Cupper",
				["Return-Path"] = "bounce@example.com",
			});

			var got = await _svc.GetFieldsAsync(conn, 1);

			got.Should().HaveCount(2);
			got["X-Mailer"].Should().Be("Cupper");
			got["Return-Path"].Should().Be("bounce@example.com");
		}

		[Fact]
		public async Task SaveFields_WithTheSameName_OverwritesInsteadOfAddingARow()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["X-Mailer"] = "旧" });
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["X-Mailer"] = "新" });

			(await _svc.GetFieldsAsync(conn, 1))["X-Mailer"].Should().Be("新");
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_fields""").Should().Be(1,
				"主キーが mail_id + name なので同名は 1 行に収まる");
		}

		[Fact]
		public async Task SaveFields_KeepsFieldsOfDifferentMailsApart()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["X-Mailer"] = "1番のメール" });
			await _svc.SaveFieldsAsync(conn, 2, new Dictionary<string, string> { ["X-Mailer"] = "2番のメール" });

			(await _svc.GetFieldsAsync(conn, 1))["X-Mailer"].Should().Be("1番のメール");
			(await _svc.GetFieldsAsync(conn, 2))["X-Mailer"].Should().Be("2番のメール");
		}

		[Fact]
		public async Task SaveFields_TreatsNamesAsCaseSensitive()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["X-Mailer"] = "大文字" });
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["x-mailer"] = "小文字" });

			// SQLite の既定照合（BINARY）と Dictionary の既定比較子はどちらも大文字小文字を区別する。
			// RFC 上のヘッダ名は case-insensitive なので、呼び出し側が名前を正規化して渡す前提。
			// 現行挙動として固定しておく。
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_fields""").Should().Be(2);
			var got = await _svc.GetFieldsAsync(conn, 1);
			got["X-Mailer"].Should().Be("大文字");
			got["x-mailer"].Should().Be("小文字");
		}

		[Fact]
		public async Task SaveFields_WithNullValue_StoresEmptyString()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["X-Empty"] = null! });

			(await _svc.GetFieldsAsync(conn, 1))["X-Empty"].Should().BeEmpty("value 列は NOT NULL のため空文字へ寄せる");
		}

		[Fact]
		public async Task SaveFields_SkipsEmptyNames_ButKeepsTheRest()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string>
			{
				[""] = "名前なし",
				["X-Mailer"] = "Cupper",
			});

			var got = await _svc.GetFieldsAsync(conn, 1);
			got.Should().ContainSingle("空の名前は捨てるが、同じ呼び出しの他の項目は保存する");
			got["X-Mailer"].Should().Be("Cupper");
		}

		[Fact]
		public async Task SaveFields_WithNothingToSave_IsANoOp()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string>());
			await _svc.SaveFieldsAsync(conn, 1, null!);

			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_fields""").Should().Be(0, "null・空辞書は例外にせず何もしない");
		}

		[Fact]
		public async Task GetFields_WhenMailHasNone_ReturnsEmptyDictionary()
		{
			using var conn = Open();
			(await _svc.GetFieldsAsync(conn, 1)).Should().BeEmpty();
		}

		[Fact]
		public async Task DeleteByMailId_RemovesOnlyThatMailsFields_AndReturnsTheCount()
		{
			using var conn = Open();
			await _svc.SaveFieldsAsync(conn, 1, new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" });
			await _svc.SaveFieldsAsync(conn, 2, new Dictionary<string, string> { ["A"] = "3" });

			(await _svc.DeleteByMailIdAsync(conn, 1)).Should().Be(2, "削除件数を返す");
			(await _svc.GetFieldsAsync(conn, 1)).Should().BeEmpty();
			(await _svc.GetFieldsAsync(conn, 2)).Should().ContainSingle("他メールのフィールドは残る");
		}

		[Fact]
		public async Task DeleteByMailId_WhenNothingMatched_ReturnsZero()
		{
			using var conn = Open();
			(await _svc.DeleteByMailIdAsync(conn, 1)).Should().Be(0);
		}
	}
}
