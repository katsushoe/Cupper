using System.Data.Common;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// mail_attributes（拡張属性の定義）と mail_attribute_values（メールごとの EAV 値）を扱うサービス。手書きSQL。
	/// </summary>
	public class DbMailAttributeService : DbServiceBase, IDbMailAttributeService
	{
		public DbMailAttributeService(ConnectionProvider provider) : base(provider)
		{
		}

		// --- 定義（mail_attributes） ---

		/// <inheritdoc/>
		public async Task<List<MailAttributeDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""ID"", ""name"", ""type"", ""options"", ""sort_order"", ""created_at""
FROM ""mail_attributes""
ORDER BY ""sort_order"" ASC, ""ID"" ASC;";

			var list = new List<MailAttributeDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(new MailAttributeDTO
				{
					ID            = reader.GetInt64(0),
					Name          = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
					Type          = reader.IsDBNull(2) ? AttributeTypeNames.Text : reader.GetString(2),
					Options       = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
					SortOrder     = reader.GetInt32(4),
					CreatedAtTick = reader.GetInt64(5),
				});
			}
			return list;
		}

		/// <inheritdoc/>
		public async Task<long> InsertAsync(OpenedConnection conn, MailAttributeDTO dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
INSERT INTO ""mail_attributes""
    (""name"", ""type"", ""options"", ""sort_order"", ""created_at"")
VALUES
    (@name, @type, @options, @sort_order, @created_at);
SELECT last_insert_rowid();";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@name", dto.Name);
			AddParameter(cmd, "@type", dto.Type);
			AddParameter(cmd, "@options", dto.Options);
			AddParameter(cmd, "@sort_order", dto.SortOrder);
			AddParameter(cmd, "@created_at", dto.CreatedAtTick == 0 ? DateTime.UtcNow.Ticks : dto.CreatedAtTick);

			var result = await cmd.ExecuteScalarAsync(cancellationToken);
			return Convert.ToInt64(result);
		}

		/// <inheritdoc/>
		public async Task<bool> UpdateAsync(OpenedConnection conn, MailAttributeDTO dto, CancellationToken cancellationToken = default)
		{
			const string sql = @"
UPDATE ""mail_attributes""
SET ""name"" = @name, ""type"" = @type, ""options"" = @options, ""sort_order"" = @sort_order
WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@id", dto.ID);
			AddParameter(cmd, "@name", dto.Name);
			AddParameter(cmd, "@type", dto.Type);
			AddParameter(cmd, "@options", dto.Options);
			AddParameter(cmd, "@sort_order", dto.SortOrder);

			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		/// <inheritdoc/>
		public async Task<bool> DeleteAsync(OpenedConnection conn, long attributeId, CancellationToken cancellationToken = default)
		{
			// ビューの条件から参照されている属性は削除できない（参照整合性）。
			// 削除すると folder_rules に attr:<id> が残り、is_empty 条件は「値の行が無い」で
			// 全メールに一致（＝ビューが全件表示に化ける）、等値条件は無言で 0 件になる。
			// どちらもユーザーには原因が見えないため、削除前に拒否して先にビューを直させる。
			// 通常経路の拒否は writer へ投入する前に済ませてある（CupperFacade.TryDeleteMailAttributeAsync）。
			// ここへ到達する参照ありは、事前チェックとの競合か、この API を直接呼んだ場合だけである。
			var referencing = await GetReferencingViewNamesAsync(conn, attributeId, cancellationToken);
			if (referencing.Count > 0)
				throw new InvalidOperationException(MailAttributeDeleteResult.BuildRejectionMessage(referencing));

			// 定義削除時はその属性の全メール値も道連れにする（孤児 EAV を残さない）。
			const string sql = @"
DELETE FROM ""mail_attribute_values"" WHERE ""attribute_id"" = @id;
DELETE FROM ""mail_attributes"" WHERE ""ID"" = @id;";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@id", attributeId);
			var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
			return affected > 0;
		}

		/// <inheritdoc/>
		/// <remarks>
		/// SQL で完全一致させない。<see cref="RuleFieldNames.TryParseAttribute"/> は <c>NumberStyles.Integer</c> で
		/// 解析するため <c>attr:01</c> / <c>attr:+1</c> / <c>attr: 1</c> も同じ属性として評価される。
		/// 完全一致で照合すると、これらの表記のルールが残っているのにチェックをすり抜けて削除できてしまう。
		/// そのため候補を接頭辞で絞り、判定は SQL 生成側と同じパーサに委ねる。
		///
		/// <c>folders.folder_type = 'view'</c> でも絞らない（意図的。2026-08-07 確認）。
		/// <c>folder_rules</c> はビューフォルダ専用で、システムフォルダには保存できない
		/// （<c>ReplaceFolderRulesCommand</c> が拒否する）ため、実際にはすべてビューにひも付く。
		/// 万一ビュー以外にルールが残っていた場合、絞り込むとそれを見落として削除を許してしまい、
		/// 参照先を失った <c>attr:&lt;id&gt;</c> が残る。安全側は「絞らない」。
		/// 例外メッセージが「ビューの条件から参照されている」と述べるのはこの前提による。
		/// なお、参照する側（条件の保存）は <c>ViewFolderValidator.DetectUnknownAttribute</c> で塞いでいる。
		/// </remarks>
		public async Task<List<string>> GetReferencingViewNamesAsync(OpenedConnection conn, long attributeId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT r.""field"", f.""name""
FROM ""folder_rules"" r
JOIN ""folders"" f ON f.""ID"" = r.""folder_id""
WHERE r.""field"" LIKE 'attr:%'
ORDER BY f.""name"" ASC;";

			var names = new List<string>();
			var seen = new HashSet<string>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				var field = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
				if (!RuleFieldNames.TryParseAttribute(field, out var id) || id != attributeId) continue;
				var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
				if (seen.Add(name)) names.Add(name);
			}
			return names;
		}

		/// <inheritdoc/>
		public async Task<Dictionary<long, string>> GetTypeMapAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
		{
			const string sql = @"SELECT ""ID"", ""type"" FROM ""mail_attributes"";";
			var map = new Dictionary<long, string>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				map[reader.GetInt64(0)] = reader.IsDBNull(1) ? AttributeTypeNames.Text : reader.GetString(1);
			}
			return map;
		}

		// --- 値（mail_attribute_values） ---

		/// <inheritdoc/>
		public async Task<List<MailAttributeValueDTO>> GetValuesByMailAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
		{
			const string sql = @"
SELECT ""mail_id"", ""attribute_id"", ""value""
FROM ""mail_attribute_values""
WHERE ""mail_id"" = @mail_id;";

			var list = new List<MailAttributeValueDTO>();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@mail_id", mailId);

			await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
			while (await reader.ReadAsync(cancellationToken))
			{
				list.Add(new MailAttributeValueDTO
				{
					MailId      = reader.GetInt64(0),
					AttributeId = reader.GetInt64(1),
					Value       = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
				});
			}
			return list;
		}

		/// <inheritdoc/>
		public async Task SetValueAsync(OpenedConnection conn, long mailId, long attributeId, string value, CancellationToken cancellationToken = default)
		{
			// 空値は「未設定」とみなして行ごと削除（is_empty 条件に正しく合致させるため）。
			if (string.IsNullOrEmpty(value))
			{
				const string del = @"DELETE FROM ""mail_attribute_values"" WHERE ""mail_id"" = @mail_id AND ""attribute_id"" = @attribute_id;";
				await using var delCmd = conn.CreateCommand();
				delCmd.CommandText = del;
				AddParameter(delCmd, "@mail_id", mailId);
				AddParameter(delCmd, "@attribute_id", attributeId);
				await delCmd.ExecuteNonQueryAsync(cancellationToken);
				return;
			}

			const string sql = @"
INSERT INTO ""mail_attribute_values"" (""mail_id"", ""attribute_id"", ""value"")
VALUES (@mail_id, @attribute_id, @value)
ON CONFLICT(""mail_id"", ""attribute_id"") DO UPDATE SET ""value"" = excluded.""value"";";

			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@mail_id", mailId);
			AddParameter(cmd, "@attribute_id", attributeId);
			AddParameter(cmd, "@value", value);
			await cmd.ExecuteNonQueryAsync(cancellationToken);
		}

		/// <inheritdoc/>
		public async Task DeleteByMailAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
		{
			const string sql = @"DELETE FROM ""mail_attribute_values"" WHERE ""mail_id"" = @mail_id;";
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			AddParameter(cmd, "@mail_id", mailId);
			await cmd.ExecuteNonQueryAsync(cancellationToken);
		}

		private static void AddParameter(DbCommand cmd, string name, object? value)
		{
			var p = cmd.CreateParameter();
			p.ParameterName = name;
			p.Value = value ?? DBNull.Value;
			cmd.Parameters.Add(p);
		}
	}
}
