using System;
using System.IO;
using Cupper.Core;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="MailDbConnection.MailDbFilePath"/> の解決順を検証する。
	/// 環境変数 CUPPER_MAILDB があればそれを絶対パスとして使い、無ければ $ROOT\DB\cupper_mail.db。
	/// DB切り替え（再起動方式）で使う後方互換の基盤。実ファイル・ネットワークには依存しない。
	/// </summary>
	public sealed class MailDbFilePathOverrideTests : IDisposable
	{
		private const string EnvName = "CUPPER_MAILDB";

		private readonly string _root;
		private readonly string? _savedEnv;

		public MailDbFilePathOverrideTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);

			// 他テストへ影響しないよう、開始時の環境変数を退避し、確実にクリアしておく。
			_savedEnv = Environment.GetEnvironmentVariable(EnvName);
			Environment.SetEnvironmentVariable(EnvName, null);
		}

		public void Dispose()
		{
			Environment.SetEnvironmentVariable(EnvName, _savedEnv);
		}

		[Fact]
		public void MailDbFilePath_WhenEnvUnset_UsesDefaultRootDbPath()
		{
			// Assert（後方互換：既定パスのまま）
			MailDbConnection.MailDbFilePath
				.Should().Be(Path.Combine(_root, CupperHome.Db, "cupper_mail.db"));
		}

		[Fact]
		public void MailDbFilePath_WhenEnvSet_UsesEnvAbsolutePath()
		{
			// Arrange
			var overridePath = Path.Combine(Path.GetTempPath(), "cupper-tests", "other_mail.db");
			Environment.SetEnvironmentVariable(EnvName, overridePath);

			// Assert
			MailDbConnection.MailDbFilePath.Should().Be(overridePath);
		}

		[Fact]
		public void MailDbFilePath_WhenEnvHasSurroundingWhitespace_IsTrimmed()
		{
			// Arrange
			var overridePath = Path.Combine(Path.GetTempPath(), "cupper-tests", "trim_mail.db");
			Environment.SetEnvironmentVariable(EnvName, "  " + overridePath + "  ");

			// Assert
			MailDbConnection.MailDbFilePath.Should().Be(overridePath);
		}

		[Fact]
		public void MailDbFilePath_WhenEnvIsWhitespaceOnly_FallsBackToDefault()
		{
			// Arrange
			Environment.SetEnvironmentVariable(EnvName, "   ");

			// Assert（空白のみは未設定扱い）
			MailDbConnection.MailDbFilePath
				.Should().Be(Path.Combine(_root, CupperHome.Db, "cupper_mail.db"));
		}
	}
}
