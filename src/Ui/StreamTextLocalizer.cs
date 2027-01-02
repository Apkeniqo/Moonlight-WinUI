using System.Globalization;
using System.Text.RegularExpressions;

namespace MoonlightWinUI;

/// <summary>
/// 本地化 native/mlsession 的阶段与错误文本、ML_DecoderInfo 的解码器描述及原生 HUD 标签。
/// 只翻译本应用产生的固定文案；动态值（主机、appid、错误码、底层错误原文）原样保留。
/// </summary>
internal static class StreamTextLocalizer
{
    private const string HdrHint = "如果启用了 HDR，可在设置中关闭 HDR 后重试。";
    private const string HdrHintInParentheses = "（如已启用 HDR，可在设置中关闭 HDR 后重试）";
    private const RegexOptions Options = RegexOptions.Singleline | RegexOptions.CultureInvariant;

    // LiGetStageName 的稳定英文名、ClStageStarting 的简写，以及已经规范化的简体阶段名。
    private static readonly Dictionary<string, string> StageNames = new(StringComparer.Ordinal)
    {
        ["none"] = "无",
        ["platform initialization"] = "平台初始化",
        ["name resolution"] = "名称解析",
        ["audio stream initialization"] = "音频流初始化",
        ["RTSP handshake"] = "RTSP 握手",
        ["RTSP 握手"] = "RTSP 握手",
        ["control stream initialization"] = "控制流初始化",
        ["video stream initialization"] = "视频流初始化",
        ["input stream initialization"] = "输入流初始化",
        ["control stream establishment"] = "控制流建立",
        ["video stream establishment"] = "视频流建立",
        ["audio stream establishment"] = "音频流建立",
        ["input stream establishment"] = "输入流建立",
        ["microphone stream initialization"] = "麦克风流初始化",
        ["控制流握手"] = "控制流握手",
        ["启动视频流"] = "启动视频流",
        ["启动音频流"] = "启动音频流",
    };

    private static readonly Dictionary<string, string> HudLabelKeys = new(StringComparer.Ordinal)
    {
        ["编解码"] = "编码/解码：",
        ["帧延迟"] = "帧延迟：",
        ["网络"] = "网络：",
        ["丢包"] = "丢包：",
    };

    // 已经是完整固定文案的 native 阶段（不经模板）。
    private static readonly HashSet<string> FixedStageTexts = new(StringComparer.Ordinal)
    {
        "就绪",
        "已停止",
        "空闲",
        "正在建立视频会话…",
        "已连接，等待首帧",
        "已连接，正在等待首帧…",
        "串流中：首帧已到达",
        "主机关闭了会话（应用退出）",
        "连接超时",
        "读响应超时",
        "TLS 未初始化（先调 MS_Init）",
        "响应不完整（没有 header 结束标记）",
        "主机报告未配对（PairStatus=0），先用同一个客户端身份完成配对",
        "这台电脑没有记录主机证书指纹，无法确认对端身份，不会自动信任新指纹。请打开「配对电脑」输入同一地址（同一 HTTP 端口），按提示到主机网页输入弹出的 PIN 完成安全修复；成功后才会记录指纹，无需删除电脑",
    };

    public static string Stage(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return raw ?? string.Empty;
        }

        return TryStage(raw, out var localized) ? localized : raw;
    }

    public static string Decoder(string raw)
    {
        if (string.IsNullOrEmpty(raw) || raw is "PyroWave")
        {
            return raw ?? string.Empty;
        }

        if (raw == "未知")
        {
            return Locale.T(raw);
        }

        var separator = raw.IndexOf('·');
        if (separator <= 0)
        {
            return raw;
        }

        var codec = raw[..separator];
        var accel = raw[(separator + 1)..];
        if (codec is not ("H.264" or "HEVC" or "AV1" or "未知") || accel is not ("软解" or "硬解"))
        {
            return raw;
        }

        // 未知编码名仍由四列词表翻译；解码方式的标点/语序随语言变化。
        var codecText = codec == "未知" ? Locale.T(codec) : codec;
        return Format(accel == "软解" ? "{0}·软解" : "{0}·硬解", codecText);
    }

    public static string HudLabel(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return key ?? string.Empty;
        }

        if (!HudLabelKeys.TryGetValue(key, out var label))
        {
            return key;
        }

        // 英文 HUD 的半角冒号与数值之间需要一个空格；四列词表保存标签本身，不保存尾随空白。
        var localized = Locale.T(label);
        return Locale.Column == 1 ? localized + " " : localized;
    }

    private static bool TryStage(string raw, out string localized)
    {
        localized = raw;

        // HDR 建议是独立的固定词条，也可能原样追加在阶段/超时文案之后。
        if (raw == HdrHint || raw == HdrHintInParentheses)
        {
            localized = Locale.T(raw);
            return true;
        }

        if (raw.EndsWith(HdrHint, StringComparison.Ordinal))
        {
            return TryStageWithHint(raw, HdrHint, out localized);
        }

        if (raw.EndsWith(HdrHintInParentheses, StringComparison.Ordinal))
        {
            return TryStageWithHint(raw, HdrHintInParentheses, out localized);
        }

        // Fail() 固定加「失败：」前缀；内部可能是中文错误，也可能是 MLC 的英文阶段名。
        const string failurePrefix = "失败：";
        if (raw.StartsWith(failurePrefix, StringComparison.Ordinal))
        {
            var detail = raw[failurePrefix.Length..];
            if (!detail.StartsWith(failurePrefix, StringComparison.Ordinal) && TryStageBody(detail, out var translated))
            {
                localized = Format("失败：{0}", translated);
                return true;
            }

            // 内层未知时整段保留，包括原有前缀。
            return false;
        }

        return TryStageBody(raw, out localized);
    }

    private static bool TryStageWithHint(string raw, string hint, out string localized)
    {
        localized = raw;
        var prefix = raw[..^hint.Length];
        var connectorStart = prefix.Length;
        while (connectorStart > 0 && prefix[connectorStart - 1] is '\r' or '\n')
        {
            connectorStart--;
        }

        var message = prefix[..connectorStart];
        if (!TryStage(message, out var translatedMessage))
        {
            return false;
        }

        var separator = prefix[connectorStart..];
        var localizedHint = Locale.T(hint);
        // 英文括号/句子直接接在前文后时需要空格；中日文直接相接。
        if (Locale.Column == 1 && separator.Length == 0)
        {
            localizedHint = " " + localizedHint;
        }

        localized = translatedMessage + separator + localizedHint;
        return true;
    }

    private static bool TryStageBody(string raw, out string localized)
    {
        localized = raw;

        // connecting 只是 native 的内部进度前缀，展示时直接进入 RTSP 阶段。
        const string connectingPrefix = "connecting：";
        if (raw.StartsWith(connectingPrefix, StringComparison.Ordinal))
        {
            return TryStageBody(raw[connectingPrefix.Length..], out localized);
        }

        if (FixedStageTexts.Contains(raw) || IsStageTerm(raw))
        {
            localized = Locale.T(StageNames.GetValueOrDefault(raw, raw));
            return true;
        }

        // ClStageStarting 在已知阶段后统一追加省略号。
        if (raw.EndsWith('…') && StageNames.TryGetValue(raw[..^1], out var stage))
        {
            localized = Locale.T(stage) + "…";
            return true;
        }

        if (TryMatch(raw, @"\Aserverinfo：查询 (.*)…\z", out var m))
        {
            localized = Format("正在查询主机 {0}…", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A(?:launch|resume)：查应用列表…\z", out m))
        {
            localized = Format("正在查询应用列表…");
            return true;
        }

        if (TryMatch(raw, @"\Alaunch：请主机启动应用 (\d+)…\z", out m))
        {
            localized = Format("正在启动应用 {0}…", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\Aresume：请主机启动应用 (\d+)…\z", out m))
        {
            localized = Format("正在恢复应用 {0}…", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A(?:launch|resume)：改用 appid=(\d+)…\z", out m))
        {
            localized = Format("正在改用应用 {0}…", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\Aresume：接管已运行的应用 (\d+)…\z", out m))
        {
            localized = Format("正在接管已运行的应用 {0}…", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A连接中断（错误码 (-?\d+)）\z", out m))
        {
            localized = Format("连接中断（错误码 {0}）", m.Groups[1].Value);
            return true;
        }

        // ClStageFailed：Fail 前缀已在 TryStage 拆掉，这里只处理「阶段名 + 错误码」。
        if (TryMatch(raw, @"\A(.+?) 失败（错误码 (-?\d+)）\z", out m))
        {
            localized = Format("{0}失败（错误码 {1}）", TranslateStageName(m.Groups[1].Value), m.Groups[2].Value);
            return true;
        }

        // LiStartConnection 的返回值本身也是 LiGetStageName 的阶段号。
        if (TryMatch(raw, @"\ALiStartConnection 失败：(.*)（(-?\d+)）\z", out m))
        {
            localized = Format("启动连接失败：{0}（{1}）", TranslateStageName(m.Groups[1].Value), m.Groups[2].Value);
            return true;
        }

        if (TryMatch(raw, @"\A生成 rikey 随机数失败：(.*)\z", out m))
        {
            localized = Format("生成输入密钥随机数失败：{0}", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A连不上 (.*):(\d+)（WSA=(\d+)）\z", out m))
        {
            localized = Format("连不上 {0}:{1}（WSA={2}）", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
            return true;
        }

        if (TryMatch(raw, @"\A主机证书校验失败（verify=(-?\d+)）：(.*)\z", out m))
        {
            localized = Format("主机证书校验失败（verify={0}）：{1}", m.Groups[1].Value, m.Groups[2].Value);
            return true;
        }

        if (TryMatch(raw, @"\ASSL_new 失败：(.*)\z", out m))
        {
            localized = Format("SSL_new 失败：{0}", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\ATLS 握手失败：(.*)\z", out m))
        {
            localized = Format("TLS 握手失败：{0}", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A发送请求失败：(.*)\z", out m))
        {
            localized = Format("发送请求失败：{0}", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A读响应失败：(.*)\z", out m))
        {
            localized = Format("读响应失败：{0}", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A主机不认可这个客户端证书（(\d+)：(.*?)）——需要用这个身份重新配对\z", out m))
        {
            localized = Format("主机不认可这个客户端证书（{0}：{1}）——需要用这个身份重新配对", m.Groups[1].Value, m.Groups[2].Value);
            return true;
        }

        if (TryMatch(raw, @"\Aserverinfo 返回 (\d+)：(.*)\z", out m))
        {
            localized = Format("查询主机信息失败（HTTP {0}）：{1}", m.Groups[1].Value, m.Groups[2].Value);
            return true;
        }

        if (TryMatch(raw, @"\A原会话应用（appid=(\d+)）已不在主机上运行（currentgame=(-?\d+)，state=(.*?)）；重连只做 /resume，不自动启动新应用\z", out m))
        {
            localized = Format("原会话应用（应用 ID {0}）已不在主机上运行（当前应用 {1}，状态 {2}）；自动重连只恢复原会话，不会启动新应用",
                m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
            return true;
        }

        if (TryMatch(raw, @"\A主机不支持任何已知编码（codecModeSupport=0x([0-9A-Fa-f]+)）\z", out m))
        {
            localized = Format("主机不支持任何已知编码（codecModeSupport=0x{0}）", m.Groups[1].Value);
            return true;
        }

        if (TryMatch(raw, @"\A主机不支持所选编码（(.*?)，codecModeSupport=0x([0-9A-Fa-f]+)）\z", out m))
        {
            var wanted = m.Groups[1].Value == "自动" ? Locale.T("自动") : m.Groups[1].Value;
            localized = Format("主机不支持所选编码（{0}，codecModeSupport=0x{1}）", wanted, m.Groups[2].Value);
            return true;
        }

        if (TryMatch(raw, @"\A启动失败（(\d+)）：(.*)\z", out m))
        {
            localized = Format("启动失败（{0}）：{1}", m.Groups[1].Value, m.Groups[2].Value);
            return true;
        }

        if (TryMatch(raw, @"\Alaunch 响应里没有 sessionUrl0：(.*)\z", out m))
        {
            localized = Format("启动响应中缺少会话地址：{0}", m.Groups[1].Value);
            return true;
        }

        return false;
    }

    private static bool IsStageTerm(string raw) => StageNames.ContainsKey(raw);

    private static string TranslateStageName(string name)
    {
        return StageNames.TryGetValue(name, out var canonical) ? Locale.T(canonical) : name;
    }

    private static bool TryMatch(string input, string pattern, out Match match)
    {
        match = Regex.Match(input, pattern, Options);
        return match.Success;
    }

    // 先取目标语言的模板，再填已经本地化/保留原样的参数；避免动态值参与模板匹配。
    private static string Format(string template, params object[] args)
    {
        return string.Format(CultureInfo.InvariantCulture, Locale.Template(template), args);
    }
}
