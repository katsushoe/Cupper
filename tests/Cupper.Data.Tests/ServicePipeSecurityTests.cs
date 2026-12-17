using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using Cupper.Core.Ipc;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="ServicePipeSecurity"/>（Windows サービス用パイプの DACL・所有者検証）。
	/// 実際の SYSTEM 所有パイプは管理者環境でのサービス登録が必要なため、ここでは
	/// DACL の中身・所有者判定・「SYSTEM 以外が作ったパイプは拒否する」ことを確認する（G5-V1 の実機確認とは別）。
	/// </summary>
	[SupportedOSPlatform("windows")]
	public sealed class ServicePipeSecurityTests
	{
		private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
		private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
		private static readonly SecurityIdentifier Everyone = new(WellKnownSidType.WorldSid, null);

		[Fact]
		public void CreateSecurity_GrantsOnlySystemAndAdministrators_WhenNoUsers()
		{
			if (!OperatingSystem.IsWindows()) return;

			var rules = ServicePipeSecurity.CreateSecurity(Array.Empty<SecurityIdentifier>())
				.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

			rules.Select(r => r.IdentityReference.Value)
				.Should().BeEquivalentTo(new[] { System.Value, Admins.Value });
			rules.Should().OnlyContain(r => r.AccessControlType == AccessControlType.Allow);
			rules.Should().OnlyContain(r => (r.PipeAccessRights & PipeAccessRights.FullControl) == PipeAccessRights.FullControl);
		}

		[Fact]
		public void CreateSecurity_AddsListedUsersWithReadWriteOnly_AndNeverEveryone()
		{
			if (!OperatingSystem.IsWindows()) return;

			var user = WindowsIdentity.GetCurrent().User!;
			var rules = ServicePipeSecurity.CreateSecurity(new[] { user })
				.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

			var userRule = rules.Single(r => r.IdentityReference.Equals(user));
			userRule.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite).Should().BeTrue();
			userRule.PipeAccessRights.HasFlag(PipeAccessRights.ChangePermissions).Should().BeFalse("利用者に ACL 変更権限は与えない");
			rules.Should().NotContain(r => r.IdentityReference.Equals(Everyone));
		}

		[Fact]
		public void IsServiceOwner_AcceptsOnlyLocalSystem()
		{
			if (!OperatingSystem.IsWindows()) return;

			ServicePipeSecurity.IsServiceOwner(System).Should().BeTrue();
			ServicePipeSecurity.IsServiceOwner(Admins).Should().BeFalse("管理者ユーザーが立てた同名パイプは受け入れない");
			ServicePipeSecurity.IsServiceOwner(WindowsIdentity.GetCurrent().User).Should().BeFalse();
			ServicePipeSecurity.IsServiceOwner(null).Should().BeFalse();
		}

		[Fact]
		public async Task CreateServer_AcceptsAllowedUser_AndClientRejectsNonSystemOwner()
		{
			if (!OperatingSystem.IsWindows()) return;

			var name = "cupper.test." + Guid.NewGuid().ToString("N");
			var me = WindowsIdentity.GetCurrent().User!;

			using var server = ServicePipeSecurity.CreateServer(name, new[] { me });
			var accept = server.WaitForConnectionAsync();

			using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
			await client.ConnectAsync(5000);
			await accept;

			// 許可リストにいる利用者は接続・読み書きできる（DACL が実際に効く）。
			using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
			using var reader = new StreamReader(server, leaveOpen: true);
			var readTask = reader.ReadLineAsync(cts.Token).AsTask();
			using (var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true })
				await writer.WriteLineAsync("ping".AsMemory(), cts.Token);
			(await readTask).Should().Be("ping");

			// このテストのパイプの所有者は SYSTEM ではないため、CLI 側の検証は拒否する。
			var act = () => ServicePipeSecurity.VerifyServiceOwner(client);
			act.Should().Throw<UnauthorizedAccessException>();
		}
	}
}
