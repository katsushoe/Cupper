using Cupper.Mail.Constants;
using System.Collections.Generic;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// アカウント作成時に生成するシステムフォルダの「事前定義テンプレート」。
	/// サブフォルダのセットを増やす場合はここを編集する（例: 下書き・アーカイブ）。
	/// これが「アカウントテンプレート」の正本。
	/// </summary>
	public static class FolderTemplate
	{
		/// <summary>システムフォルダのテンプレート（並び順は SortOrder）。</summary>
		public static IReadOnlyList<FolderTemplateEntry> SystemFolders { get; } = new[]
		{
			new FolderTemplateEntry(FolderTypeNames.Inbox, "受信トレイ", 0),
			new FolderTemplateEntry(FolderTypeNames.Sent,  "送信済み",   1),
			new FolderTemplateEntry(FolderTypeNames.Trash, "ごみ箱",     2),
			// 既存アカウントの sort_order と衝突させないため既存の番号は変えず末尾に追加。
			// 既存アカウントへは起動時の EnsureSystemFoldersCommand（不足分のみ挿入・冪等）でバックフィルされる。
			new FolderTemplateEntry(FolderTypeNames.Junk,  "迷惑メール", 3),
			new FolderTemplateEntry(FolderTypeNames.Draft, "下書き",     4),
		};
	}

	/// <summary>テンプレートの1エントリ（フォルダ種別・既定表示名・並び順）。</summary>
	public sealed record FolderTemplateEntry(string FolderType, string DefaultName, int SortOrder);
}
