using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Core.Ipc;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.App
{
	/// <summary>
	/// <c>cupper attachment list / save / scan</c> の実体。CupperStorm 内で動作する。
	/// 添付の番号（index）は、メール内の保存順に 1 から数える。
	/// </summary>
	internal static class CliAttachment
	{
		private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(120);
		private static readonly TimeSpan ScanTimeout = TimeSpan.FromSeconds(60);
		/// <summary>同名ファイルがあるときに試す連番の上限。</summary>
		private const int MaxNameAttempts = 1000;
		/// <summary>保存するファイル名の最大文字数（拡張子を含む。連番の分を残す）。</summary>
		private const int MaxNameLength = 200;

		private static CupperFacade App => CliData.App;

		/// <summary>添付の一覧（内容は含めない）。</summary>
		public static async Task<PipeResponse> ListAsync(Dictionary<string, object>? args)
		{
			var error = CliAccount.CheckOptions(args, Array.Empty<string>(), maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);

			var (items, failure) = await LoadAsync(args, "list");
			return failure ?? PipeResponse.Success(items.Select(Row).ToList());
		}

		/// <summary>添付をフォルダへ保存する。既存のファイルは上書きしない。</summary>
		public static async Task<PipeResponse> SaveAsync(Dictionary<string, object>? args)
		{
			var error = CliAccount.CheckOptions(args, new[] { "index", "all", "out" }, maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);
			if (CliData.S(args, "index") != null == CliData.Flag(args, "all"))
				return PipeResponse.Failure("--index <番号> か --all のどちらか一方を指定してください。");
			var dir = CliData.S(args, "out");
			if (string.IsNullOrWhiteSpace(dir))
				return PipeResponse.Failure("保存先フォルダを --out で指定してください。");
			if (!Path.IsPathFullyQualified(dir))
				return PipeResponse.Failure($"保存先は絶対パスで指定してください: {dir}");

			var (items, failure) = await LoadAsync(args, "save");
			if (failure != null) return failure;
			if (items.Count == 0) return PipeResponse.Failure("このメールに添付ファイルはありません。");

			// 1件でも保存できないものがあれば、途中まで書き出さずに止める。
			var contents = new List<byte[]>();
			foreach (var item in items)
			{
				if (!TryDecode(item.Dto, out var content))
					return PipeResponse.Failure($"添付の内容を読み取れません: {Label(item)}");
				contents.Add(content);
			}
			if (App.IsAttachmentScanAvailable)
			{
				for (int i = 0; i < items.Count; i++) await ScanIfNeededAsync(items[i].Dto, contents[i]);
			}
			var detected = items.Where(x => Status(x.Dto) == EnumAttachmentScanStatus.Detected).ToList();
			if (detected.Count > 0)
				return PipeResponse.Failure($"ウイルスが検出された添付は保存できません（何も保存していません）: {string.Join(", ", detected.Select(Label))}");

			var saved = new List<object>();
			try
			{
				Directory.CreateDirectory(dir);
				for (int i = 0; i < items.Count; i++)
				{
					var path = await WriteNewFileAsync(dir, SafeFileName(items[i].Dto.FileName), contents[i]);
					saved.Add(new
					{
						index = items[i].Index,
						path,
						size = contents[i].LongLength,
						scanStatus = Status(items[i].Dto).ToString(),
					});
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
			{
				CpLog.Warn($"添付の保存に失敗しました: {ex.Message}");
				return PipeResponse.Failure($"保存に失敗しました（{items.Count}件中{saved.Count}件は保存済み）: {ex.Message}");
			}
			return PipeResponse.Success(saved);
		}

		/// <summary>未スキャンの添付を判定して保存する。判定済みのものは保存済みの結果を返す。</summary>
		public static async Task<PipeResponse> ScanAsync(Dictionary<string, object>? args)
		{
			var error = CliAccount.CheckOptions(args, new[] { "index" }, maxPositional: 1);
			if (error != null) return PipeResponse.Failure(error);

			var (items, failure) = await LoadAsync(args, "scan");
			if (failure != null) return failure;
			if (!App.IsAttachmentScanAvailable && items.Any(x => Status(x.Dto) == EnumAttachmentScanStatus.NotScanned))
				return PipeResponse.Failure("ウイルススキャンは Pro 版（CupperStorm）で利用できます（スキャナ未登録）。");

			var failed = new List<string>();
			foreach (var item in items)
			{
				if (!TryDecode(item.Dto, out var content) || !await ScanIfNeededAsync(item.Dto, content))
					failed.Add(Label(item));
			}
			return failed.Count > 0
				? PipeResponse.Failure($"スキャンできなかった添付があります: {string.Join(", ", failed)}")
				: PipeResponse.Success(items.Select(Row).ToList());
		}

		/// <summary>メールの添付を読み込み、--index があればその1件に絞る。</summary>
		private static async Task<(List<(int Index, AttachmentDto Dto)> Items, PipeResponse? Failure)> LoadAsync(
			Dictionary<string, object>? args, string verb)
		{
			var none = new List<(int Index, AttachmentDto Dto)>();
			var mailId = CliData.I(args, "_1");
			if (mailId == null)
				return (none, PipeResponse.Failure($"メールIDが必要です（例: cupper attachment {verb} 5）。"));

			await CliData.EnsureAccountsAsync(); // 本文が未取得のときに、サーバーへの接続情報が要る
			using var cts = new CancellationTokenSource(FetchTimeout);
			List<AttachmentDto>? attachments;
			try
			{
				attachments = await App.GetMailAttachmentsAsync(mailId.Value, cts.Token);
			}
			catch (OperationCanceledException) when (cts.IsCancellationRequested)
			{
				return (none, PipeResponse.Failure($"本文と添付を{FetchTimeout.TotalSeconds:0}秒以内に取得できませんでした (ID={mailId})。"));
			}
			catch (InvalidOperationException ex)
			{
				return (none, PipeResponse.Failure(ex.Message));
			}
			if (attachments == null)
				return (none, PipeResponse.Failure($"メールが見つかりません (ID={mailId})。"));

			var items = attachments.Select((dto, i) => (Index: i + 1, Dto: dto)).ToList();
			if (CliData.S(args, "index") is not { } text) return (items, null);

			if (!int.TryParse(text, out var index) || index < 1 || index > items.Count)
				return (none, PipeResponse.Failure(items.Count == 0
					? "このメールに添付ファイルはありません。"
					: $"--index は 1 から {items.Count} までの番号を指定してください: {text}"));
			return (new List<(int Index, AttachmentDto Dto)> { items[index - 1] }, null);
		}

		/// <summary>未スキャンなら判定して結果を保存する。判定済みになったら true。</summary>
		private static async Task<bool> ScanIfNeededAsync(AttachmentDto dto, byte[] content)
		{
			if (Status(dto) != EnumAttachmentScanStatus.NotScanned) return true;

			using var cts = new CancellationTokenSource(ScanTimeout);
			try
			{
				dto.ScanStatus = (int)await App.ScanAttachmentAsync(dto, content, cts.Token);
			}
			catch (Exception ex)
			{
				CpLog.Warn($"添付のスキャンに失敗しました (attachmentId={dto.ID}): {ex.Message}");
				return false;
			}
			return Status(dto) != EnumAttachmentScanStatus.NotScanned;
		}

		private static EnumAttachmentScanStatus Status(AttachmentDto dto) => (EnumAttachmentScanStatus)dto.ScanStatus;

		private static string Label((int Index, AttachmentDto Dto) item) => $"{item.Index}: {item.Dto.FileName}";

		private static object Row((int Index, AttachmentDto Dto) item) => new
		{
			index = item.Index,
			name = item.Dto.FileName,
			type = item.Dto.ContentType,
			size = item.Dto.FileSize,
			scanStatus = Status(item.Dto).ToString(),
		};

		private static bool TryDecode(AttachmentDto dto, out byte[] content)
		{
			try
			{
				content = Convert.FromBase64String(dto.Base64Content);
				return true;
			}
			catch (FormatException)
			{
				content = Array.Empty<byte>();
				return false;
			}
		}

		/// <summary>
		/// 送信者が付けた名前を、保存先フォルダの外へ出ない安全なファイル名にする
		/// （区切り文字・制御文字・Windows の予約名・末尾の点と空白を除く）。
		/// </summary>
		internal static string SafeFileName(string? name)
		{
			var invalid = Path.GetInvalidFileNameChars();
			var sb = new StringBuilder();
			foreach (var c in name ?? string.Empty)
				sb.Append(c is '/' or '\\' or ':' || char.IsControl(c) || invalid.Contains(c) ? '_' : c);
			var safe = sb.ToString().Trim().TrimEnd('.', ' ');
			if (safe.Length == 0) return "unknown";

			// CON・NUL・COM1 などは、拡張子を付けても装置名として扱われる
			var stem = safe.Split('.')[0].TrimEnd().ToUpperInvariant();
			if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
				(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³')))
				safe = "_" + safe;

			if (safe.Length > MaxNameLength)
			{
				var ext = Path.GetExtension(safe);
				if (ext.Length > 20) ext = string.Empty;
				safe = safe.Substring(0, MaxNameLength - ext.Length) + ext;
			}
			return safe;
		}

		/// <summary>新しいファイルとして書き込む。同名のファイルがあれば「名前 (2).拡張子」のように番号を付ける。</summary>
		private static async Task<string> WriteNewFileAsync(string dir, string fileName, byte[] content)
		{
			var stem = Path.GetFileNameWithoutExtension(fileName);
			var ext = Path.GetExtension(fileName);
			for (int n = 1; n <= MaxNameAttempts; n++)
			{
				var path = Path.Combine(dir, n == 1 ? fileName : $"{stem} ({n}){ext}");
				if (File.Exists(path) || Directory.Exists(path)) continue;

				FileStream stream;
				try
				{
					stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
				}
				catch (IOException) when (File.Exists(path))
				{
					continue; // 確認した直後に、ほかの処理が同じ名前で作った
				}
				await using (stream)
				{
					await stream.WriteAsync(content);
				}
				return path;
			}
			throw new IOException($"同じ名前のファイルが多すぎます: {fileName}");
		}
	}
}
