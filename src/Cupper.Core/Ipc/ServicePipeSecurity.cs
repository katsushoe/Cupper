using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Cupper.Core.Ipc
{
	/// <summary>
	/// 名前付きパイプのアクセス制御（Windows）。
	///
	/// 対話ユーザーのプロセスとして動く CupperService は <c>PipeOptions.CurrentUserOnly</c> で十分だが、
	/// Windows サービス（LocalSystem）として動く場合は、パイプの所有者・DACL が SYSTEM になるため
	/// <c>CurrentUserOnly</c> の相互確認が成立しない。そこで次の方針を取る。
	/// <list type="bullet">
	/// <item>サーバー（サービス）：DACL を SYSTEM／Administrators／明示された利用者だけに限定する（他ユーザー・Everyone は不可）。</item>
	/// <item>クライアント（CLI）：接続後に、サーバー側パイプの所有者が SYSTEM であることを確認する。
	///   一般ユーザーや管理者ユーザーが作ったパイプの所有者は SYSTEM にならないため、同名パイプの先取り（なりすまし）を拒否できる。</item>
	/// </list>
	/// </summary>
	[SupportedOSPlatform("windows")]
	public static class ServicePipeSecurity
	{
		/// <summary>
		/// サービス用の DACL を作る。SYSTEM・Administrators は全権、<paramref name="allowedUsers"/> は読み書きのみ。
		/// 上記以外（他ユーザー・Everyone 等）は許可しない。
		/// </summary>
		public static PipeSecurity CreateSecurity(IEnumerable<SecurityIdentifier> allowedUsers)
		{
			if (allowedUsers == null) throw new ArgumentNullException(nameof(allowedUsers));

			var security = new PipeSecurity();
			security.AddAccessRule(new PipeAccessRule(
				new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
				PipeAccessRights.FullControl, AccessControlType.Allow));
			security.AddAccessRule(new PipeAccessRule(
				new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
				PipeAccessRights.FullControl, AccessControlType.Allow));

			foreach (var sid in allowedUsers)
			{
				security.AddAccessRule(new PipeAccessRule(
					sid, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
			}
			return security;
		}

		/// <summary>
		/// サービス用のパイプサーバーを作る（インスタンスは 1 本に限定して同名パイプの割り込み作成を防ぐ）。
		/// </summary>
		public static NamedPipeServerStream CreateServer(string pipeName, IEnumerable<SecurityIdentifier> allowedUsers)
		{
			return NamedPipeServerStreamAcl.Create(
				pipeName, PipeDirection.InOut,
				maxNumberOfServerInstances: 1,
				PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
				inBufferSize: 4096, outBufferSize: 4096,
				CreateSecurity(allowedUsers));
		}

		/// <summary>パイプの所有者がサービス（LocalSystem）か判定する。</summary>
		public static bool IsServiceOwner(SecurityIdentifier? owner)
			=> owner != null && owner.IsWellKnown(WellKnownSidType.LocalSystemSid);

		/// <summary>接続済みクライアントストリームの相手（サーバー）の所有者が SYSTEM であることを検証する。違えば例外。</summary>
		public static void VerifyServiceOwner(NamedPipeClientStream client)
		{
			if (client == null) throw new ArgumentNullException(nameof(client));

			SecurityIdentifier? owner;
			try
			{
				owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
			}
			catch (Exception ex)
			{
				throw new UnauthorizedAccessException("接続先パイプの所有者を確認できません。接続を中止します。", ex);
			}

			if (!IsServiceOwner(owner))
				throw new UnauthorizedAccessException($"サービスの所有者が SYSTEM ではありません（{owner?.Value ?? "不明"}）。接続を中止します。");
		}
	}
}
