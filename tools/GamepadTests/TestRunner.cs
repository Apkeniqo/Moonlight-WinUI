using System.Diagnostics;
using System.Text;
using MoonlightWinUI;

namespace GamepadTests;

internal sealed class CheckFailedException : Exception
{
    public CheckFailedException(string message) : base(message) { }
}

/// <summary>轻量断言辅助：失败抛 CheckFailedException，由 Runner 汇报。</summary>
internal static class Check
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new CheckFailedException(message);
    }

    public static void False(bool condition, string message) => True(!condition, message);

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailedException($"{what}: 期望 {Fmt(expected)}，实际 {Fmt(actual)}");
    }

    public static void NotEqual<T>(T notExpected, T actual, string what)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            throw new CheckFailedException($"{what}: 期望不等于 {Fmt(notExpected)}，实际仍为 {Fmt(actual)}");
    }

    public static void Near(float expected, float actual, float tolerance, string what)
    {
        if (float.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
            throw new CheckFailedException($"{what}: 期望 {expected} ±{tolerance}，实际 {actual}");
    }

    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string what)
    {
        var e = expected.ToArray();
        var a = actual.ToArray();
        if (!e.SequenceEqual(a))
            throw new CheckFailedException($"{what}: 期望 [{string.Join(", ", e.Select(x => Fmt(x)))}]，实际 [{string.Join(", ", a.Select(x => Fmt(x)))}]");
    }

    public static void Contains(string haystack, string needle, string what)
    {
        if (haystack is null || !haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
            throw new CheckFailedException($"{what}: 在文本中找不到 \"{needle}\"");
    }

    private static string Fmt(object? v) => v switch
    {
        null => "null",
        int i => $"{(i < 0 ? "-" : "")}0x{Math.Abs((long)i):X}",
        float f => f.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        double d => d.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "null",
    };
}

internal sealed class TestCase
{
    public string Name { get; }
    public string Category { get; }
    public Action Body { get; }
    public TestCase(string category, string name, Action body) { Category = category; Name = name; Body = body; }
}

internal static class Runner
{
    public static int RunAll(IReadOnlyList<TestCase> cases, string[] args)
    {
        bool verbose = args.Contains("--verbose", StringComparer.OrdinalIgnoreCase);
        string? filter = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (args.Contains("--list", StringComparer.OrdinalIgnoreCase))
        {
            foreach (var c in cases) Console.WriteLine($"{c.Category} :: {c.Name}");
            return 0;
        }

        var selected = cases.Where(c => filter is null ||
                                        c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                        c.Category.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0)
        {
            Console.WriteLine($"没有匹配 \"{filter}\" 的用例。");
            return 2;
        }

        var sw = Stopwatch.StartNew();
        int passed = 0, failed = 0;
        var failures = new List<(TestCase Case, string Error)>();
        var output = new StringBuilder();

        Console.WriteLine($"==== 虚拟手柄回归测试：{selected.Count} 个用例，筛选={filter ?? "(全部)"} ====");
        string lastCategory = "";
        foreach (var c in selected)
        {
            if (c.Category != lastCategory) { Console.WriteLine($"\n[{c.Category}]"); lastCategory = c.Category; }
            GamepadBridge.Reset();
            var caseWatch = Stopwatch.StartNew();
            string? error = null;
            try
            {
                c.Body();
                // 用例结束后的隔离校验：所有虚拟设备都应已移除，真实设备始终不可见。
                var leftover = SdlSession.EnumerateVisible();
                if (leftover.Length != 0)
                    throw new CheckFailedException($"用例结束后仍有 {leftover.Length} 个可见摇杆（虚拟设备泄漏）: {string.Join(",", leftover.Select(j => j.ToString()))}");
            }
            catch (CheckFailedException ex) { error = ex.Message; }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"; }

            if (error is null)
            {
                passed++;
                Console.WriteLine($"  PASS  {c.Name}  ({caseWatch.ElapsedMilliseconds} ms)");
                if (verbose) Console.WriteLine("        " + TestLog.Dump());
            }
            else
            {
                failed++;
                failures.Add((c, error));
                Console.WriteLine($"  FAIL  {c.Name}  ({caseWatch.ElapsedMilliseconds} ms)");
                Console.WriteLine("        " + error.Replace("\n", "\n        "));
                var logDump = TestLog.Dump();
                if (logDump.Length > 0) Console.WriteLine("        日志: " + logDump.Replace("\n", "\n              "));
            }
            TestLog.Reset();
        }

        Console.WriteLine($"\n==== 汇总：{passed} 通过，{failed} 失败，用时 {sw.Elapsed.TotalSeconds:0.00}s ====");
        if (failed > 0)
        {
            Console.WriteLine("失败用例：");
            foreach (var (c, e) in failures) Console.WriteLine($"  - {c.Name}: {e.Split('\n')[0]}");
        }
        return failed == 0 ? 0 : 1;
    }
}

/// <summary>当前用例的日志缓冲（GamepadInput 的 Action&lt;string&gt; log 回调写入这里）。</summary>
internal static class TestLog
{
    private static readonly object Gate = new();
    private static readonly List<string> Lines = new();

    public static void Add(string line)
    {
        lock (Gate) Lines.Add(line);
    }

    public static void Reset()
    {
        lock (Gate) Lines.Clear();
    }

    public static string Dump()
    {
        lock (Gate) return Lines.Count == 0 ? "" : string.Join("\n", Lines);
    }
}
