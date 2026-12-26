using System.Text;

namespace Cupper.Core;

/// <summary>CupperStorm のログの末尾を読む（<c>cupper log tail</c>）。書き込み中のログも読める。</summary>
public sealed class StormLogReader
{
    private const int BlockSize = 64 * 1024;
    private readonly string _directory;
    private readonly string _prefix;
    private string? _path;
    private long _position;

    /// <param name="directory">ログのフォルダ。</param>
    /// <param name="type">pop3 / imap / smtp。null なら CupperStorm 全体のログ。</param>
    /// <exception cref="ArgumentException">対応していない種別。</exception>
    public StormLogReader(string directory, string? type)
    {
        _directory = directory;
        _prefix = "cupperstorm_" + type?.ToLowerInvariant() switch
        {
            null => "",
            "pop3" => "pop3_",
            "imap" or "imap4" => "imap4_",
            "smtp" => "smtp_",
            _ => throw new ArgumentException($"ログの種別が正しくありません: {type}（pop3 / imap / smtp）"),
        };
    }

    /// <summary>最新のログファイル。無ければ null。名前の日付で選び、別の種別のログは対象にしない。</summary>
    public string? FindLatest()
        => !Directory.Exists(_directory) ? null : Directory.EnumerateFiles(_directory, _prefix + "*.log")
            .Where(f => Path.GetFileNameWithoutExtension(f)[_prefix.Length..] is { Length: 8 } d && d.All(char.IsAsciiDigit))
            .MaxBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

    /// <summary>最新のログの末尾を読み、続きを <see cref="ReadNew"/> で読めるようにする。</summary>
    /// <param name="lines">行数の上限。</param>
    /// <returns>読んだ内容。ログが無ければ null。</returns>
    public string? ReadTail(int lines)
    {
        _path = FindLatest();
        if (_path == null) return null;
        using var stream = Open(_path);
        var end = LastLineEnd(stream, stream.Length);
        var start = end;
        var buffer = new byte[BlockSize];
        // 末尾から改行を数える。最後の行を閉じる改行の分だけ1つ多く数える。
        for (var remaining = lines + 1; start > 0 && remaining > 0;)
        {
            var size = (int)Math.Min(BlockSize, start);
            stream.Position = start - size;
            stream.ReadExactly(buffer, 0, size);
            var i = size - 1;
            for (; i >= 0; i--)
                if (buffer[i] == '\n' && --remaining == 0) break;
            start = start - size + i + 1;
        }
        return ReadRange(stream, start, end);
    }

    /// <summary>前回以降に書かれた行を読む。日付が変わって新しいファイルができたら、残りを読んでから移る。</summary>
    public string ReadNew()
    {
        var text = new StringBuilder();
        if (_path != null) text.Append(ReadAppended(_path));
        var latest = FindLatest();
        if (latest != null && latest != _path)
        {
            _path = latest;
            _position = 0;
            text.Append(ReadAppended(latest));
        }
        return text.ToString();
    }

    private string ReadAppended(string path)
    {
        if (!File.Exists(path)) return string.Empty;
        using var stream = Open(path);
        if (stream.Length < _position) _position = 0; // 作り直された
        // 溜まっていても一度に読む量を抑える。長い1行の途中なら、行末まで広げる。
        for (var limit = 16L * 1024 * 1024; ; limit *= 2)
        {
            var until = Math.Min(stream.Length, _position + limit);
            var end = Math.Max(LastLineEnd(stream, until), _position);
            if (end > _position || until == stream.Length) return ReadRange(stream, _position, end);
        }
    }

    /// <summary>最後の改行の直後の位置。書きかけの行（文字の途中のこともある）を読まないために使う。</summary>
    private static long LastLineEnd(Stream stream, long end)
    {
        var buffer = new byte[BlockSize];
        while (end > 0)
        {
            var size = (int)Math.Min(BlockSize, end);
            stream.Position = end - size;
            stream.ReadExactly(buffer, 0, size);
            var i = Array.LastIndexOf(buffer, (byte)'\n', size - 1, size);
            if (i >= 0) return end - size + i + 1;
            end -= size;
        }
        return 0;
    }

    private string ReadRange(Stream stream, long start, long end)
    {
        var bytes = new byte[end - start];
        stream.Position = start;
        stream.ReadExactly(bytes);
        _position = end;
        return Encoding.UTF8.GetString(bytes);
    }

    private static FileStream Open(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
