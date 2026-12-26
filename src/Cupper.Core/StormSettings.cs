using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cupper.Core;

/// <summary>設定1件の現在値。</summary>
/// <param name="Key">項目名（<c>Server.Ports.AsCommand</c> など）。</param>
/// <param name="Value">有効な値。未指定なら既定値。</param>
/// <param name="IsDefault">設定ファイルに指定がなく、既定値で動くか。</param>
public sealed record StormSetting(string Key, string Value, bool IsDefault);

/// <summary>
/// CupperStorm の設定ファイル <c>cupperstorm.json</c> の表示と変更（<c>cupper config</c>）。
/// 探す順序と既定値は CupperStorm に合わせる。CupperStorm は起動時だけ読むため、変更は再起動後に有効になる。
/// </summary>
public sealed class StormSettings
{
    private const string FileName = "cupperstorm.json";
    private const string DefaultPort = "65498";
    private static readonly string[] Levels = { "Trace", "Debug", "Information", "Warning", "Error", "Critical", "None" };

    private static readonly string[] AllKeys =
        { "LogDirectory", "Server.Ports.AsCommand", "Server.Ports.AsService", "Logging.LogLevel.Default" };

    private readonly string _root;
    private readonly string _standardPath;

    /// <param name="root">対象の CupperStorm の <c>$ROOT</c>。</param>
    public StormSettings(string root)
    {
        _root = root;
        _standardPath = Path.Combine(root, CupperHome.Storm, "config", FileName);
        var beside = Path.Combine(StormBin, FileName);
        FilePath = !File.Exists(_standardPath) && File.Exists(beside) ? beside : _standardPath;
    }

    /// <summary>変更できる項目名。</summary>
    public static IReadOnlyList<string> Keys => AllKeys;

    /// <summary>CupperStorm が読む設定ファイル。まだ無い場合は、作成する場所。</summary>
    public string FilePath { get; }

    private string StormBin => Path.Combine(_root, "bin", "storm");

    /// <summary>
    /// ログの出力先。CupperStorm は書き込めない場所を飛ばして次の候補を使うため、実在する最初の候補を返す。
    /// どこにも無ければ最初の候補を返す。
    /// </summary>
    public string LogDirectory
    {
        get
        {
            var candidates = new[] { Get("LogDirectory").Value, DefaultLogDirectory, Path.Combine(StormBin, "logs"), StormBin };
            return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
        }
    }

    private string DefaultLogDirectory => Path.Combine(_root, CupperHome.Storm, "logs");

    /// <summary>1項目の値を取得する。</summary>
    /// <exception cref="ArgumentException">対応していない項目名。</exception>
    /// <exception cref="InvalidDataException">設定ファイルを解釈できない。</exception>
    public StormSetting Get(string key) => Read(Load(), Canonical(key));

    /// <summary>すべての項目の値を取得する。</summary>
    /// <exception cref="InvalidDataException">設定ファイルを解釈できない。</exception>
    public IReadOnlyList<StormSetting> GetAll()
    {
        var root = Load();
        return AllKeys.Select(k => Read(root, k)).ToList();
    }

    /// <summary>1項目を変更して保存する。ファイル内のほかの項目は残す。</summary>
    /// <param name="key">項目名（大文字と小文字は区別しない）。</param>
    /// <param name="value">新しい値。null なら指定を消して既定値に戻す。</param>
    /// <exception cref="ArgumentException">対応していない項目名、または不正な値。</exception>
    /// <exception cref="InvalidDataException">設定ファイルを解釈できない（変更しない）。</exception>
    public StormSetting Set(string key, string? value)
    {
        var name = Canonical(key);
        if (value != null) value = Normalize(name, value);
        // 標準の場所に新しく作ると、実行ファイルの隣にある設定がすべて読まれなくなる。
        if (FilePath != _standardPath)
            throw new InvalidDataException($"設定ファイルが標準の場所にありません。{FilePath} を {_standardPath} へ移してから変更してください。");

        var root = Load();
        var parts = name.Split('.');
        var node = root;
        foreach (var part in parts[..^1])
        {
            if (node[part] is null) node[part] = new JsonObject();
            node = node[part] as JsonObject
                ?? throw new InvalidDataException($"設定ファイルの {part} の形式が正しくありません: {FilePath}");
        }
        if (value == null) node.Remove(parts[^1]);
        else node[parts[^1]] = value;

        Save(root);
        return Read(root, name);
    }

    private StormSetting Read(JsonObject root, string key)
    {
        JsonNode? node = root;
        foreach (var part in key.Split('.')) node = (node as JsonObject)?[part];
        var text = (node as JsonValue)?.ToString();
        if (!string.IsNullOrWhiteSpace(text)) return new StormSetting(key, text, false);
        return new StormSetting(key, key switch
        {
            "LogDirectory" => DefaultLogDirectory,
            "Logging.LogLevel.Default" => "Information",
            _ => DefaultPort,
        }, true);
    }

    private static string Canonical(string key)
        => AllKeys.FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"対応していない項目です: {key}（指定できる項目: {string.Join(" / ", AllKeys)}）");

    /// <summary>
    /// 値を検査して保存形にする。CupperStorm は不正な値を黙って無視し、既定値で起動するため、保存する前に断る。
    /// </summary>
    private static string Normalize(string key, string value)
    {
        value = value.Trim();
        if (value.Length == 0) throw new ArgumentException($"{key} の値が空です。既定値に戻すには --default を指定してください。");
        switch (key)
        {
            case "LogDirectory":
                if (!Path.IsPathFullyQualified(value)) throw new ArgumentException($"フォルダは絶対パスで指定してください: {value}");
                if (File.Exists(value)) throw new ArgumentException($"フォルダではなくファイルです: {value}");
                return value;
            case "Logging.LogLevel.Default":
                return Levels.FirstOrDefault(l => l.Equals(value, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"ログレベルが正しくありません: {value}（指定できる値: {string.Join(" / ", Levels)}）");
            default:
                foreach (var item in value.Split(','))
                {
                    var ends = item.Split('-');
                    if (ends.Length > 2 || !ends.All(e => int.TryParse(e, out var p) && p is > 0 and <= 65535))
                        throw new ArgumentException($"ポートの指定が正しくありません: {value}（例: 65498 / 45441,45442 / 49500-49599）");
                }
                return value;
        }
    }

    private JsonObject Load()
    {
        if (!File.Exists(FilePath)) return new JsonObject();
        try
        {
            // コメントなどを許さないのは CupperStorm の読み方に合わせるため。書き戻してコメントを失うことも防ぐ。
            return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject
                ?? throw new InvalidDataException($"設定ファイルの形式が正しくありません: {FilePath}");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"設定ファイルを JSON として読めません（コメントは使えません）: {FilePath}（{ex.Message}）", ex);
        }
    }

    private void Save(JsonObject root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 日本語のパスを読める形で残す
            }) + Environment.NewLine);
            File.Move(temp, FilePath, overwrite: true); // 途中で失敗しても元の設定を壊さない
        }
        finally { File.Delete(temp); }
    }
}
