using System;
using System.IO;
using System.Security.Cryptography;
using Cupper.Core;
using CupperCommand;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>既存の暗号鍵を失わないこと（読めない鍵の上書き・確認なしの置き換えの防止）の検証。</summary>
	public sealed class KeyLossPreventionTests : IDisposable
	{
		private const string EnvVarName = "CUPPERMAIL_ENCRYPTION_KEY";

		private readonly string _root = Path.Combine(Path.GetTempPath(), "cupper-key-" + Guid.NewGuid().ToString("N"));
		private readonly string? _envKey = Environment.GetEnvironmentVariable(EnvVarName);

		public KeyLossPreventionTests()
		{
			CupperHome.SetRoot(_root); // 環境変数より優先される（ほかのテストの設定に影響されない）
			Environment.SetEnvironmentVariable(EnvVarName, null);
			Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
		}

		public void Dispose()
		{
			Environment.SetEnvironmentVariable(EnvVarName, _envKey);
			foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
				File.SetAttributes(file, FileAttributes.Normal);
			Directory.Delete(_root, recursive: true);
		}

		private string KeyPath => Path.Combine(_root, "Storm", "dat", "key.dat");
		private string DpapiPath => KeyPath + ".dpapi";

		private string WriteFile(string name, int length)
		{
			var path = Path.Combine(_root, name);
			File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(length));
			return path;
		}

		private byte[] InitAndExport()
		{
			CryptoUtil.Init(KeyPath);
			var path = Path.Combine(_root, Guid.NewGuid().ToString("N"));
			CryptoUtil.ExportPlainKey(path);
			return File.ReadAllBytes(path);
		}

		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public void Init_WithUnreadableDpapiKey_FailsAndKeepsEveryKeyFile(bool withPlainKey)
		{
			if (!OperatingSystem.IsWindows()) return;
			var broken = RandomNumberGenerator.GetBytes(200);
			File.WriteAllBytes(DpapiPath, broken);
			if (withPlainKey) File.WriteAllBytes(KeyPath, RandomNumberGenerator.GetBytes(32));

			var act = () => CryptoUtil.Init(KeyPath);

			act.Should().Throw<CryptographicException>().WithMessage($"*{DpapiPath}*key import*");
			File.ReadAllBytes(DpapiPath).Should().Equal(broken);
			File.Exists(KeyPath).Should().Be(withPlainKey);
		}

		[Fact]
		public void Init_WithDpapiKeyOfWrongLength_FailsAndKeepsTheFile()
		{
			if (!OperatingSystem.IsWindows()) return;
			var blob = ProtectedData.Protect(new byte[10], null, DataProtectionScope.LocalMachine);
			File.WriteAllBytes(DpapiPath, blob);

			var act = () => CryptoUtil.Init(KeyPath);

			act.Should().Throw<CryptographicException>();
			File.ReadAllBytes(DpapiPath).Should().Equal(blob);
		}

		[Fact]
		public void Init_WithLockedDpapiKey_FailsAndSucceedsAfterRelease()
		{
			if (!OperatingSystem.IsWindows()) return;
			var key = InitAndExport();

			File.SetAttributes(DpapiPath, FileAttributes.Normal);
			using (new FileStream(DpapiPath, FileMode.Open, FileAccess.Read, FileShare.None))
			{
				var act = () => CryptoUtil.Init(KeyPath);
				act.Should().Throw<CryptographicException>();
			}

			InitAndExport().Should().Equal(key, "一時的に読めなかっただけの鍵は、変わらずに使える");
		}

		[Fact]
		public void Init_WithPlainKeyOfWrongLength_FailsWithoutCreatingAKey()
		{
			File.WriteAllBytes(KeyPath, new byte[10]);

			var act = () => CryptoUtil.Init(KeyPath);

			act.Should().Throw<CryptographicException>().WithMessage($"*{KeyPath}*");
			File.ReadAllBytes(KeyPath).Should().HaveCount(10);
			File.Exists(DpapiPath).Should().BeFalse();
		}

		[Theory]
		[InlineData("not base64!")]
		[InlineData("AAAA")]
		public void Init_WithInvalidEnvironmentKeyAndNoFile_FailsWithoutCreatingAKey(string value)
		{
			Environment.SetEnvironmentVariable(EnvVarName, value);

			var act = () => CryptoUtil.Init(KeyPath);

			act.Should().Throw<CryptographicException>().WithMessage($"*{EnvVarName}*");
			Directory.GetFiles(Path.GetDirectoryName(KeyPath)!).Should().BeEmpty();
		}

		[Fact]
		public void Init_CreatesOnlyTheKeyFile_AndProtectsIt()
		{
			if (!OperatingSystem.IsWindows()) return;
			CryptoUtil.Init(KeyPath);

			Directory.GetFiles(Path.GetDirectoryName(KeyPath)!).Should().Equal(DpapiPath);
			File.GetAttributes(DpapiPath).Should().HaveFlag(FileAttributes.ReadOnly);
			new FileInfo(DpapiPath).GetAccessControl().AreAccessRulesProtected.Should().BeTrue();
		}

		[Fact]
		public void Init_WhenMigrationCannotBeSaved_KeepsUsingTheOldKeyFile()
		{
			if (!OperatingSystem.IsWindows()) return;
			var key = RandomNumberGenerator.GetBytes(32);
			var blob = ProtectedData.Protect(key, null, DataProtectionScope.LocalMachine);
			File.WriteAllBytes(DpapiPath, blob);

			// 読み取りはできるが置き換えられない状態にする
			using (new FileStream(DpapiPath, FileMode.Open, FileAccess.Read, FileShare.Read))
				InitAndExport().Should().Equal(key);

			File.ReadAllBytes(DpapiPath).Should().Equal(blob);
			Directory.GetFiles(Path.GetDirectoryName(KeyPath)!).Should().Equal(DpapiPath);
		}

		[Fact]
		public void Init_WhenItFails_KeepsTheKeyInUse()
		{
			if (!OperatingSystem.IsWindows()) return;
			CryptoUtil.Init(KeyPath);
			var encrypted = CryptoUtil.Encrypt("dummy");
			var other = Path.Combine(_root, "other.dat");
			File.WriteAllBytes(other + ".dpapi", new byte[200]);

			var act = () => CryptoUtil.Init(other);

			act.Should().Throw<CryptographicException>();
			CryptoUtil.InitializedKeyPath.Should().Be(KeyPath);
			CryptoUtil.Decrypt(encrypted).Should().Be("dummy");
		}

		[Fact]
		public void Export_WithUnreadableKey_FailsWithoutWritingAnything()
		{
			if (!OperatingSystem.IsWindows()) return;
			var broken = RandomNumberGenerator.GetBytes(200);
			File.WriteAllBytes(DpapiPath, broken);
			var output = Path.Combine(_root, "out.dat");

			Program.KeyCommand(["key", "export", "--out", output]).Should().Be(1);

			File.Exists(output).Should().BeFalse();
			File.ReadAllBytes(DpapiPath).Should().Equal(broken);
		}

		[Theory]
		[InlineData(0)]
		[InlineData(31)]
		[InlineData(33)]
		public void Import_RejectsAFileThatIsNotAKey(int length)
		{
			Program.KeyCommand(["key", "import", WriteFile("new.dat", length)]).Should().Be(1);

			File.Exists(KeyPath).Should().BeFalse();
		}

		[Fact]
		public void Import_DoesNotReplaceAnExistingPlainKey()
		{
			var existing = RandomNumberGenerator.GetBytes(32);
			File.WriteAllBytes(KeyPath, existing);

			Program.KeyCommand(["key", "import", WriteFile("new.dat", 32)]).Should().Be(1);

			File.ReadAllBytes(KeyPath).Should().Equal(existing);
		}

		[Fact]
		public void Import_ThenInit_UsesTheImportedKey()
		{
			var source = WriteFile("new.dat", 32);

			Program.KeyCommand(["key", "import", source]).Should().Be(0);

			InitAndExport().Should().Equal(File.ReadAllBytes(source));
		}
	}
}
