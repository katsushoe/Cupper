using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary><c>cupper attr add / edit / set / remove</c> の入力検証。一時 DB を使う。</summary>
	public sealed class CliAttributeTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private HeldMailDb _heldDb = null!;
		private ConnectionProvider _provider = null!;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private DbMailService _dbMail = null!;
		private string _mail = string.Empty;

		public async Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			MailDbSchema.Initialize();

			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", _provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", _provider));
			_dbMail = new DbMailService(_provider);

			var pop3 = Substitute.For<IPop3Service>();
			pop3.GetProcessors().Returns(Array.Empty<CupperTask>());
			var imap = Substitute.For<IImapService>();
			imap.GetProcessors().Returns(Array.Empty<CupperTask>());
			var smtp = Substitute.For<ISmtpService>();
			var dbOptions = new DbAccountOptionsService(_provider);
			var dbAttachment = new DbAttachmentService(_provider);
			var dbField = new DbMailFieldService(_provider);
			var dbSyncLog = new DbSyncLogService(_provider);
			var dbFolder = new DbFolderService(_provider);
			var accounts = new AccountManager(
				new DbAccountService(_provider), dbOptions, dbFolder, _dbWriter, pop3, imap,
				_dbMail, dbAttachment, dbField, dbSyncLog, _dbReaderPool);
			CliData.App = new CupperFacade(
				accounts, _dbMail, dbAttachment, dbField, dbOptions, new DbAllowedDomainService(_provider),
				new NullDomainReputationService(), pop3, imap, dbFolder, new DbFolderRuleService(_provider),
				new DbMailAttributeService(_provider), _dbWriter, dbSyncLog, smtp, new SmtpSendProcessor(smtp), null);

			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			_mail = (await _dbMail.InsertAsync(conn, new EmailDTO
			{
				AccountType = EnumAccountType.POP3, AccountID = 1, Subject = "件名", Pop3Uid = "U1",
			})).ToString();
		}

		public async Task DisposeAsync()
		{
			await _dbWriter.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			_heldDb.Dispose();
			try { Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため残っても支障はない */ }
		}

		private static Dictionary<string, object> Args(params (string Key, string Value)[] items)
			=> items.ToDictionary(x => x.Key, x => (object)x.Value);

		private static async Task<JsonElement> OkAsync(string cmd, params (string Key, string Value)[] items)
		{
			var r = await CliData.HandleAsync(cmd, Args(items));
			r.Ok.Should().BeTrue(r.Error);
			return JsonDocument.Parse(JsonSerializer.Serialize(r.Data)).RootElement;
		}

		private static async Task<string> NgAsync(string cmd, params (string Key, string Value)[] items)
		{
			var r = await CliData.HandleAsync(cmd, Args(items));
			r.Ok.Should().BeFalse("{0} {1} は拒否する", cmd, string.Join(" ", items));
			return r.Error!;
		}

		private static async Task<string> AddAsync(string name, string type, string options = "")
			=> (await OkAsync("attr.add", ("name", name), ("type", type), ("options", options))).GetProperty("id").GetInt64().ToString();

		private static async Task<List<string>> NamesAsync()
			=> (await OkAsync("attr.list")).EnumerateArray().Select(a => a.GetProperty("name").GetString()!).ToList();

		private async Task<List<string>> ValuesAsync()
			=> (await OkAsync("attr.get", ("_1", _mail))).EnumerateArray().Select(a => a.GetProperty("value").GetString()!).ToList();

		[Theory]
		[InlineData("foo")]
		[InlineData("")]
		[InlineData("integer")]
		public async Task Add_WhenTypeIsUnknown_IsRejected(string type)
		{
			(await NgAsync("attr.add", ("name", "区分"), ("type", type))).Should().Contain("int / decimal / bool / date / text / enum");
			(await NamesAsync()).Should().BeEmpty();
		}

		[Theory]
		[InlineData("納期")]
		[InlineData(" 納期 ")]
		public async Task Add_WhenNameExists_IsRejected(string name)
		{
			await AddAsync("納期", "date");

			(await NgAsync("attr.add", ("name", name))).Should().Contain("納期");
			(await NamesAsync()).Should().Equal("納期");
		}

		[Fact]
		public async Task Add_WithoutTypeOrWithUpperCase_StoresKnownTypeName()
		{
			(await OkAsync("attr.add", ("name", "メモ"))).GetProperty("type").GetString().Should().Be("text");
			(await OkAsync("attr.add", ("name", "件数"), ("type", "INT"))).GetProperty("type").GetString().Should().Be("int");
		}

		[Fact]
		public async Task Edit_WhenTypeOrNameIsInvalid_IsRejected_AndKeepsDefinition()
		{
			await AddAsync("納期", "date");
			var id = await AddAsync("区分", "text");

			await NgAsync("attr.edit", ("_1", id), ("type", "foo"));
			await NgAsync("attr.edit", ("_1", id), ("name", "納期"));
			await NgAsync("attr.edit", ("_1", id), ("name", " "));

			(await NamesAsync()).Should().Equal("納期", "区分");
			(await OkAsync("attr.edit", ("_1", id), ("name", "区分"), ("type", "int"))).GetProperty("type").GetString().Should().Be("int");
		}

		[Theory]
		[InlineData("int", "abc")]
		[InlineData("int", "1.5")]
		[InlineData("int", " ")]
		[InlineData("decimal", "1,000")]
		[InlineData("decimal", "abc")]
		[InlineData("bool", "maybe")]
		[InlineData("date", "2026-02-30")]
		[InlineData("date", "2026/12/27")]
		[InlineData("date", "明日")]
		[InlineData("enum", "C")]
		[InlineData("enum", "A,B")]
		public async Task Set_WhenValueDoesNotMatchType_IsRejected(string type, string value)
		{
			var id = await AddAsync("属性", type, type == "enum" ? "A, B" : "");

			(await NgAsync("attr.set", ("_1", _mail), ("attr", id), ("value", value))).Should().Contain("属性");
			(await ValuesAsync()).Should().BeEmpty();
		}

		[Theory]
		[InlineData("int", "-12", "-12")]
		[InlineData("int", " 5 ", "5")]
		[InlineData("decimal", "1.50", "1.50")]
		[InlineData("bool", "true", "true")]
		[InlineData("bool", "1", "true")]
		[InlineData("bool", "No", "false")]
		[InlineData("date", "2026-12-27", "2026-12-27")]
		[InlineData("enum", "B", "B")]
		[InlineData("text", " 自由 ", " 自由 ")]
		public async Task Set_WhenValueMatchesType_IsStored(string type, string value, string stored)
		{
			var id = await AddAsync("属性", type, type == "enum" ? "A, B" : "");

			(await OkAsync("attr.set", ("_1", _mail), ("attr", id), ("value", value))).GetProperty("value").GetString().Should().Be(stored);
			(await ValuesAsync()).Should().Equal(stored);
		}

		[Fact]
		public async Task Set_WhenValueIsEmpty_ClearsValueOfAnyType()
		{
			var id = await AddAsync("納期", "date");
			await OkAsync("attr.set", ("_1", _mail), ("attr", id), ("value", "2026-12-27"));

			await OkAsync("attr.set", ("_1", _mail), ("attr", id));

			(await ValuesAsync()).Should().BeEmpty();
		}

		[Fact]
		public async Task Set_WhenAttributeOrMailIsMissing_IsRejected()
		{
			var id = await AddAsync("メモ", "text");

			(await NgAsync("attr.set", ("_1", _mail), ("attr", "999"), ("value", "x"))).Should().Contain("属性が見つかりません");
			(await NgAsync("attr.set", ("_1", "999"), ("attr", id), ("value", "x"))).Should().Contain("メールが見つかりません");
			(await NgAsync("attr.set", ("_1", "4294967297"), ("attr", id), ("value", "x"))).Should().Contain("メールが見つかりません");
			(await OkAsync("attr.get", ("_1", "999"))).GetArrayLength().Should().Be(0);
		}

		[Fact]
		public async Task Remove_WhenAttributeIsMissing_IsRejected()
		{
			var id = await AddAsync("メモ", "text");

			(await NgAsync("attr.remove", ("_1", "999"), ("yes", "true"))).Should().Contain("属性が見つかりません");
			await OkAsync("attr.remove", ("_1", id), ("yes", "true"));
			await NgAsync("attr.remove", ("_1", id), ("yes", "true"));
			(await CliData.App.TryDeleteMailAttributeAsync(999)).Deleted.Should().BeFalse();
		}

		[Theory]
		[InlineData("=", "true", 1)]
		[InlineData("=", "1", 1)]
		[InlineData("=", "false", 0)]
		[InlineData("!=", "false", 1)]
		[InlineData("!=", "1", 0)]
		public async Task BoolRule_MatchesValue_RegardlessOfNotation(string op, string ruleValue, int expected)
		{
			var id = await AddAsync("対応済み", "bool");
			await OkAsync("attr.set", ("_1", _mail), ("attr", id), ("value", "1"));

			var query = ViewFolderQueryBuilder.Build(
				new[] { new FolderRuleDTO { Field = $"attr:{id}", Operator = op, Value = ruleValue } },
				new Dictionary<long, string> { [long.Parse(id)] = "bool" });
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			using var cmd = conn.CreateCommand();
			cmd.CommandText = $@"SELECT COUNT(*) FROM ""mails"" m WHERE {query.WhereSql}";
			foreach (var (name, value) in query.Parameters)
			{
				var p = cmd.CreateParameter();
				p.ParameterName = name;
				p.Value = value;
				cmd.Parameters.Add(p);
			}
			Convert.ToInt32(cmd.ExecuteScalar()).Should().Be(expected);
		}
	}
}
