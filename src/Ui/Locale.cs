using System.Globalization;
using System.Text.RegularExpressions;
using System.IO;

namespace MoonlightWinUI;

internal static class Locale
{
    internal static readonly string[] Choices = { "system", "zh-CN", "en-US", "zh-TW", "ja-JP" };
#if LOCALE_TESTS
    private static string PathName => Path.Combine(AppContext.BaseDirectory, "language-test.txt");
#else
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoonlightForPC", "language.txt");
#endif
    internal static int Choice { get; private set; } = ReadChoice();
    private static volatile int _column = Choice == 0 ? Resolve(CultureInfo.CurrentUICulture.Name) : Choice - 1;
    internal static int Column => _column;
    private static readonly Dictionary<string,string[]> Exact = new(StringComparer.Ordinal);
    private static readonly List<(string Anchor, Lazy<Regex> Pattern, string[] Values)> Templates = new();
    private static readonly Dictionary<string,string[]> Rows = new(StringComparer.Ordinal);

    internal static string Template(string key) => Rows.TryGetValue(key, out var row) ? row[Column] : key;

    internal static int Resolve(string name)
    {
        var language = name.ToLowerInvariant().Split('-');
        return language[0] switch {
            "zh" => language.Contains("hant") || (!language.Contains("hans") && language.Any(x => x is "tw" or "hk" or "mo")) ? 2 : 0,
            "ja" => 3, _ => 1
        };
    }
    private static int ReadChoice()
    {
        try { return Math.Max(0, Array.IndexOf(Choices, File.ReadAllText(PathName).Trim())); }
        catch { return 0; }
    }
    internal static void Save(int index)
    {
        var path = PathName;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(tmp, Choices[index]); File.Move(tmp, path, true); }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
        Choice = index;
        _column = index == 0 ? Resolve(CultureInfo.CurrentUICulture.Name) : index - 1;
    }
    static Locale()
    {
        Load("Moonlight.Translations");
        Load("Moonlight.Messages");
    }
    private static void Load(string resource)
    {
        using var input = typeof(Locale).Assembly.GetManifestResourceStream(resource);
        if (input == null) return;
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is string line)
        {
            var row = line.Replace(@"\n", "\n").Split('|');
            if (row.Length != 4) continue;
            Rows[row[0]] = row;
            if (!row[0].Contains("{0}")) { Exact[row[0]] = row; continue; }
            var pattern = Regex.Escape(row[0]);
            for (int i = 0; i < 7; i++) pattern = pattern.Replace(Regex.Escape("{" + i + "}"), "(.*?)");
            var anchor = Regex.Split(row[0], @"\{\d\}").MaxBy(part => part.Length)!;
            Templates.Add((anchor, new Lazy<Regex>(() => new Regex("\\A" + pattern + "\\z", RegexOptions.Singleline | RegexOptions.NonBacktracking)), row));
        }
    }
    // Only pass application-owned labels/status messages, never user input, host names or clipboard content.
    internal static string T(string text)
    {
        var column = Column;
        if (column == 0 || string.IsNullOrEmpty(text)) return text;
        if (Exact.TryGetValue(text, out var result)) return result[column];
        if (!text.Any(c => c >= '\u3400' && c <= '\u9fff')) return text;
        foreach (var (anchor,pattern,value) in Templates)
        {
            if (!text.Contains(anchor, StringComparison.Ordinal)) continue;
            var m = pattern.Value.Match(text);
            if (!m.Success) continue;
            var args = m.Groups.Cast<Group>().Skip(1).Select(g => (object)g.Value).ToArray();
            if (anchor is "编码：" or "性能信息位置：" or "（下次串流生效）" or "改码率失败：" or "设置失败：" or "配对失败：")
                args[0] = Exact.TryGetValue((string)args[0], out var nested) ? nested[column] : args[0];
            return string.Format(value[column], args);
        }
        return text;
    }
}
