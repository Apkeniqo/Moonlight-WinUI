using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MoonlightWinUI;

/// <summary>
/// 一套可复用的串流参数预设（不可变）。
/// 只保存串流字段的显式白名单快照，不持有来源设置，也不会修改创建时传入的 <see cref="StreamSettings"/>。
/// </summary>
internal sealed class StreamPreset
{
    private readonly StreamPresetSnapshot _snapshot;

    internal StreamPreset(string id, string name, StreamPresetSnapshot snapshot)
    {
        Id = id;
        Name = name;
        _snapshot = snapshot;
        Summary = BuildSummary(snapshot);
    }

    /// <summary>稳定 GUID（"D" 格式）；重命名/更新不改变。</summary>
    public string Id { get; }

    public string Name { get; }

    /// <summary>中文短摘要：分辨率、帧率、码率、编码、HDR、窗口/全屏。</summary>
    public string Summary { get; }

    internal StreamPresetSnapshot Snapshot => _snapshot;

    /// <summary>
    /// 以 <paramref name="defaults"/>（全局默认设置）为底：克隆并深拷贝列表后，
    /// 仅覆盖本预设快照里的串流字段，返回独立副本。
    /// 主机/证书、材质、卡片行数、日志、自定义候选清单等全局信息保持 defaults 原值且不共享列表。
    /// </summary>
    public StreamSettings ApplyTo(StreamSettings defaults)
    {
        if (defaults is null)
        {
            throw new ArgumentNullException(nameof(defaults), "全局默认串流设置不能为空。");
        }

        var copy = defaults.Clone(); // MemberwiseClone：下面显式深拷贝列表

        copy.CustomResolutions = defaults.CustomResolutions is null
            ? new List<string>()
            : new List<string>(defaults.CustomResolutions);
        copy.CustomRefreshRates = defaults.CustomRefreshRates is null
            ? new List<int>()
            : new List<int>(defaults.CustomRefreshRates);

        _snapshot.ApplyTo(copy);
        return copy;
    }

    private static string BuildSummary(StreamPresetSnapshot s)
    {
        var codec = s.Codec switch { 1 => "H.264", 2 => "HEVC", 3 => "AV1", 4 => "PyroWave", _ => "自动编码" };
        var hdr = s.HdrMode switch { 1 => "HDR10", 2 => "HLG", _ => "SDR" };
        var display = s.FullScreen ? "全屏" : "窗口";
        return FormattableString.Invariant(
            $"{s.Width}×{s.Height} · {s.Fps} FPS · {s.BitrateKbps / 1000.0:0.#} Mbps · {codec} · {hdr} · {display}");
    }
}

/// <summary>
/// 预设的显式字段快照（白名单），同时也是 stream-presets.json 中 Settings 的结构。
/// 只允许串流字段：HostPort/HostCertSha256、材质(BackdropKind)、卡片行数(AppCardRows)、
/// 日志(LogDir/EnableLogging)、自定义候选清单(CustomResolutions/CustomRefreshRates) 不在此列。
/// 不做 Normalized() 的旧配置迁移：OverlayItems=0x3F 等用户显式组合原样保留。
/// </summary>
internal sealed class StreamPresetSnapshot
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 60;
    public int BitrateKbps { get; set; } = 20000;
    public bool FullScreen { get; set; }
    public int Codec { get; set; }
    public int HdrMode { get; set; }

    public bool SwapMouseButtons { get; set; }
    public bool ReverseScroll { get; set; }
    public bool HideRemoteCursor { get; set; }
    public bool AbsoluteMouse { get; set; } = true;
    public int PointerCaptureMode { get; set; }
    public double MouseSensitivity { get; set; } = 1.0;

    public bool XboxGamepadEnabled { get; set; } = true;
    public bool DualSenseGamepadEnabled { get; set; } = true;
    public GamepadMode? VirtualGamepadMode { get; set; }

    public bool ClipboardImageSync { get; set; } = true;
    public int FileTransferMaxMb { get; set; } = 1024;
    public bool FileTransferNotifySuccess { get; set; } = true;

    public bool ShowPerformanceOverlay { get; set; } = true;
    public double OverlayOpacity { get; set; } = 1.0;
    public int OverlayPosition { get; set; }
    public bool OverlayCornerSingleLine { get; set; } = true;
    public int OverlayItems { get; set; } = 0x7F;

    public bool KeepAwake { get; set; } = true;
    public bool QuitAfterStream { get; set; }

    /// <summary>从传入的设置里逐项读取白名单字段，生成与来源脱钩的新快照。</summary>
    internal static StreamPresetSnapshot Capture(StreamSettings settings)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings), "串流设置不能为空。");
        }

        var s = settings;
        return new StreamPresetSnapshot
        {
            Width = s.Width, Height = s.Height, Fps = s.Fps, BitrateKbps = s.BitrateKbps,
            FullScreen = s.FullScreen, Codec = s.Codec, HdrMode = s.HdrMode,
            SwapMouseButtons = s.SwapMouseButtons, ReverseScroll = s.ReverseScroll, HideRemoteCursor = s.HideRemoteCursor,
            AbsoluteMouse = s.AbsoluteMouse, MouseSensitivity = s.MouseSensitivity,
            PointerCaptureMode = s.PointerCaptureMode,
            XboxGamepadEnabled = s.XboxGamepadEnabled, DualSenseGamepadEnabled = s.DualSenseGamepadEnabled,
            VirtualGamepadMode = s.VirtualGamepadMode,
            ClipboardImageSync = s.ClipboardImageSync, FileTransferMaxMb = s.FileTransferMaxMb,
            FileTransferNotifySuccess = s.FileTransferNotifySuccess,
            ShowPerformanceOverlay = s.ShowPerformanceOverlay, OverlayOpacity = s.OverlayOpacity,
            OverlayPosition = s.OverlayPosition, OverlayCornerSingleLine = s.OverlayCornerSingleLine,
            OverlayItems = s.OverlayItems,
            KeepAwake = s.KeepAwake, QuitAfterStream = s.QuitAfterStream,
        };
    }

    /// <summary>把快照里的串流字段写回目标副本（只由 StreamPreset.ApplyTo 对克隆调用）。</summary>
    internal void ApplyTo(StreamSettings c)
    {
        c.Width = Width; c.Height = Height; c.Fps = Fps; c.BitrateKbps = BitrateKbps;
        c.FullScreen = FullScreen; c.Codec = Codec; c.HdrMode = HdrMode;
        c.SwapMouseButtons = SwapMouseButtons; c.ReverseScroll = ReverseScroll; c.HideRemoteCursor = HideRemoteCursor;
        c.AbsoluteMouse = AbsoluteMouse; c.MouseSensitivity = MouseSensitivity;
        c.PointerCaptureMode = PointerCaptureMode;
        c.XboxGamepadEnabled = XboxGamepadEnabled; c.DualSenseGamepadEnabled = DualSenseGamepadEnabled;
        c.VirtualGamepadMode = VirtualGamepadMode;
        c.ClipboardImageSync = ClipboardImageSync; c.FileTransferMaxMb = FileTransferMaxMb;
        c.FileTransferNotifySuccess = FileTransferNotifySuccess;
        c.ShowPerformanceOverlay = ShowPerformanceOverlay; c.OverlayOpacity = OverlayOpacity;
        c.OverlayPosition = OverlayPosition; c.OverlayCornerSingleLine = OverlayCornerSingleLine;
        c.OverlayItems = OverlayItems;
        c.KeepAwake = KeepAwake; c.QuitAfterStream = QuitAfterStream;
    }
}

/// <summary>stream-presets.json 的顶层结构。</summary>
internal sealed class StreamPresetFile
{
    public int Version { get; set; }
    public List<StreamPresetRecord?>? Presets { get; set; }
}

/// <summary>stream-presets.json 中的单条预设。</summary>
internal sealed class StreamPresetRecord
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public StreamPresetSnapshot? Settings { get; set; }
}

/// <summary>
/// 串流预设的持久化：独立文件 stream-presets.json，经 <see cref="AppDataStore"/> 原子写入。
/// 每次变更立即落盘；写入失败抛中文异常且内存保持原样；损坏的文件不会被覆盖。
/// 主机的 StreamPresetId 绑定由 UI 写入 HostEntry 并调用 HostStore.Save，本类不触碰主机记录。
/// </summary>
internal sealed class StreamPresetStore
{
    private const string FileName = "stream-presets.json";
    private const int SchemaVersion = 1;
    private const int MaxNameLength = 32;
    private const string ReservedName = "全局默认";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private List<StreamPreset> _items;

    private StreamPresetStore(List<StreamPreset> items, string? loadError = null)
    {
        _items = items;
        LoadError = loadError;
    }

    /// <summary>加载失败时的中文错误（仅 LoadSafe 可能非 null）；非 null 时拒绝一切写入，防止覆盖原文件。</summary>
    public string? LoadError { get; }

    /// <summary>当前预设（只读快照）。每次变更后列表整体替换，已取得的只读视图不会被原地改写。</summary>
    public IReadOnlyList<StreamPreset> Items
    {
        get
        {
            lock (_gate)
            {
                return _items.AsReadOnly();
            }
        }
    }

    /// <summary>
    /// 读取 stream-presets.json。文件不存在时返回空存储。
    /// 文件存在但损坏/格式无效时抛 <see cref="InvalidDataException"/>（中文消息），
    /// 不改动、不覆盖原文件，也不提供可写入的半成品存储。
    /// </summary>
    public static StreamPresetStore Load()
    {
        string? existing;
        try
        {
            existing = AppDataStore.FindExisting(FileName);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("读取预设文件失败，原文件未被覆盖。", ex);
        }

        if (existing is null)
        {
            return new StreamPresetStore(new List<StreamPreset>());
        }

        string text;
        try
        {
            text = File.ReadAllText(existing);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"读取预设文件失败，原文件未被覆盖。请检查 {FileName} 是否可读取。", ex);
        }

        StreamPresetFile? file;
        try
        {
            file = JsonSerializer.Deserialize<StreamPresetFile>(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw Corrupt("JSON 无法解析", ex);
        }

        if (file is null) throw Corrupt("文件内容为空");
        if (file.Version != SchemaVersion) throw Corrupt($"不支持的版本 {file.Version}");
        if (file.Presets is null) throw Corrupt("缺少预设列表");

        var items = new List<StreamPreset>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var record in file.Presets)
        {
            if (record is null) throw Corrupt("预设记录为空");

            var rawId = record.Id?.Trim();
            if (string.IsNullOrEmpty(rawId) || !Guid.TryParse(rawId, out var guid))
            {
                throw Corrupt("预设 Id 不是有效的 GUID");
            }

            // 统一成稳定的小写 "D" 格式；同一 GUID 的不同写法视为重复。
            var id = guid.ToString("D");
            if (!ids.Add(id)) throw Corrupt("预设 Id 重复");

            var name = record.Name?.Trim() ?? string.Empty;
            if (name.Length == 0) throw Corrupt("预设名称为空");
            if (name.Length > MaxNameLength) throw Corrupt($"预设名称超过 {MaxNameLength} 个字符");
            if (string.Equals(name, ReservedName, StringComparison.OrdinalIgnoreCase))
            {
                throw Corrupt("预设名称不能使用保留名“全局默认”");
            }
            if (!names.Add(name)) throw Corrupt("存在重名预设");

            var snapshot = record.Settings ?? throw Corrupt("预设缺少串流设置");
            if (FindSnapshotError(snapshot) is { } error) throw Corrupt(error);

            items.Add(new StreamPreset(id, name, snapshot));
        }

        return new StreamPresetStore(items);
    }

    /// <summary>
    /// UI 初始化专用：读失败或文件损坏时不抛异常，返回空存储并通过 <see cref="LoadError"/>
    /// 暴露中文错误；该实例拒绝所有写入（<see cref="Persist"/> 开头拦截），损坏的原文件不会被覆盖。
    /// </summary>
    public static StreamPresetStore LoadSafe()
    {
        try
        {
            return Load();
        }
        catch (Exception ex)
        {
            var message = ex is InvalidDataException or InvalidOperationException
                ? ex.Message
                : $"读取预设文件失败，原文件未被覆盖：{ex.Message}";
            return new StreamPresetStore(new List<StreamPreset>(), message);
        }
    }

    /// <summary>按 Id 查找；null/空白/非法 Id 或已删除的预设返回 null。</summary>
    public StreamPreset? Find(string? id)
    {
        lock (_gate)
        {
            var index = IndexOfLocked(id);
            return index >= 0 ? _items[index] : null;
        }
    }

    /// <summary>
    /// 新建预设并立即落盘。名称 trim 后非空、最长 32 字符、不得重名（忽略大小写）、不得叫“全局默认”。
    /// 校验失败抛 <see cref="ArgumentException"/>，写入失败抛 <see cref="InvalidOperationException"/>，内存与磁盘保持原样。
    /// </summary>
    public StreamPreset Create(string name, StreamSettings settings)
    {
        var snapshot = CaptureForWrite(settings);

        lock (_gate)
        {
            var validName = ValidateNameLocked(name, excludeId: null);

            string id;
            do
            {
                id = Guid.NewGuid().ToString("D");
            }
            while (_items.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)));

            var preset = new StreamPreset(id, validName, snapshot);
            Persist(new List<StreamPreset>(_items) { preset });
            return preset;
        }
    }

    /// <summary>重命名（Id、快照与顺序不变）并立即落盘；找不到 Id 抛 <see cref="KeyNotFoundException"/>。</summary>
    public void Rename(string id, string name)
    {
        lock (_gate)
        {
            var index = IndexOfLocked(id);
            if (index < 0) throw new KeyNotFoundException("找不到要重命名的预设，可能已被删除。");

            var old = _items[index];
            var validName = ValidateNameLocked(name, excludeId: old.Id);
            var next = new List<StreamPreset>(_items) { [index] = new StreamPreset(old.Id, validName, old.Snapshot) };
            Persist(next);
        }
    }

    /// <summary>用新串流设置更新指定预设（Id、名称与顺序不变）并立即落盘。</summary>
    public void Update(string id, StreamSettings settings)
    {
        var snapshot = CaptureForWrite(settings);

        lock (_gate)
        {
            var index = IndexOfLocked(id);
            if (index < 0) throw new KeyNotFoundException("找不到要更新的预设，可能已被删除。");

            var old = _items[index];
            var next = new List<StreamPreset>(_items) { [index] = new StreamPreset(old.Id, old.Name, snapshot) };
            Persist(next);
        }
    }

    /// <summary>删除指定预设并立即落盘；找不到 Id 抛 <see cref="KeyNotFoundException"/>。</summary>
    public void Delete(string id)
    {
        lock (_gate)
        {
            var index = IndexOfLocked(id);
            if (index < 0) throw new KeyNotFoundException("找不到要删除的预设，可能已被删除。");

            var next = new List<StreamPreset>(_items);
            next.RemoveAt(index);
            Persist(next);
        }
    }

    private static StreamPresetSnapshot CaptureForWrite(StreamSettings settings)
    {
        var snapshot = StreamPresetSnapshot.Capture(settings);
        if (FindSnapshotError(snapshot) is { } error)
        {
            throw new ArgumentException($"串流设置无效：{error}。", nameof(settings));
        }

        return snapshot;
    }

    /// <summary>
    /// 有效范围与 StreamSettings.Normalized 及设置页控件一致（旧设置兼容）：
    /// 码率 1000–1000000 kbps、HDR 0–2、浮窗透明度 0.2–1.0、位置 0–5、显示项掩码 0–0x7F。
    /// 0x3F 是用户显式取消分辨率后的有效组合，不按旧配置迁移成 0x7F。
    /// </summary>
    private static string? FindSnapshotError(StreamPresetSnapshot s)
    {
        if (s.Width < 320 || s.Height < 200) return "分辨率超出有效范围";
        if (s.Fps < 10 || s.Fps > 500) return "帧率超出有效范围";
        if (s.BitrateKbps < 1000 || s.BitrateKbps > 1000000) return "码率超出有效范围";
        if (s.Codec < 0 || s.Codec > 4) return "编码选项无效";
        if (s.HdrMode < 0 || s.HdrMode > 2) return "HDR 模式无效";
        if (s.PointerCaptureMode is < 0 or > 2) return "光标捕获模式无效";
        if (!double.IsFinite(s.MouseSensitivity) || s.MouseSensitivity < 0.2 || s.MouseSensitivity > 3.0) return "鼠标灵敏度超出有效范围";
        if (s.VirtualGamepadMode is { } mode && !Enum.IsDefined(typeof(GamepadMode), mode)) return "虚拟手柄类型无效";
        if (s.FileTransferMaxMb < 0 || s.FileTransferMaxMb > 1048576) return "文件传输大小上限超出有效范围";
        if (!double.IsFinite(s.OverlayOpacity) || s.OverlayOpacity < 0.2 || s.OverlayOpacity > 1.0) return "性能浮窗透明度超出有效范围";
        if (s.OverlayPosition < 0 || s.OverlayPosition > 5) return "性能浮窗位置无效";
        if (s.OverlayItems < 0 || s.OverlayItems > 0x7F) return "性能浮窗显示项目无效";
        return null;
    }

    /// <summary>调用方须持有 _gate。</summary>
    private string ValidateNameLocked(string? name, string? excludeId)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) throw new ArgumentException("预设名称不能为空。", nameof(name));
        if (trimmed.Length > MaxNameLength) throw new ArgumentException($"预设名称不能超过 {MaxNameLength} 个字符。", nameof(name));
        if (string.Equals(trimmed, ReservedName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("“全局默认”是保留名称，不能用作预设名称。", nameof(name));
        }

        var duplicate = _items.Any(p =>
            !string.Equals(p.Id, excludeId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (duplicate) throw new ArgumentException("已存在同名预设，请换一个名称。", nameof(name));

        return trimmed;
    }

    /// <summary>调用方须持有 _gate。接受 GUID 的各种写法，统一按 "D" 格式比较。</summary>
    private int IndexOfLocked(string? id)
    {
        var trimmed = id?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Guid.TryParse(trimmed, out var guid)) return -1;

        var canonical = guid.ToString("D");
        for (var i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Id, canonical, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return -1;
    }

    /// <summary>
    /// 把拟修改后的完整列表写入 stream-presets.json；只有落盘成功才替换内存列表。
    /// 调用方须持有 _gate。LoadSafe 失败的实例在开头直接拒写，避免覆盖损坏的原文件。
    /// </summary>
    private void Persist(List<StreamPreset> next)
    {
        if (LoadError is not null)
        {
            throw new InvalidOperationException(
                $"预设保存失败：预设文件当前不可用，已拒绝写入以免覆盖原文件。{LoadError}");
        }

        string json;
        try
        {
            json = JsonSerializer.Serialize(BuildFile(next), JsonOptions);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("预设保存失败：无法序列化预设数据，原有预设保持不变。", ex);
        }

        bool written;
        try
        {
            written = AppDataStore.TryWrite(FileName, json);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"预设保存失败：无法写入 {FileName}，原有预设保持不变。", ex);
        }

        if (!written)
        {
            throw new InvalidOperationException($"预设保存失败：无法写入 {FileName}，原有预设保持不变。");
        }

        _items = next;
    }

    private static StreamPresetFile BuildFile(List<StreamPreset> items)
    {
        var records = new List<StreamPresetRecord?>(items.Count);
        foreach (var item in items)
        {
            records.Add(new StreamPresetRecord { Id = item.Id, Name = item.Name, Settings = item.Snapshot });
        }

        return new StreamPresetFile { Version = SchemaVersion, Presets = records };
    }

    private static InvalidDataException Corrupt(string detail, Exception? inner = null)
    {
        var message = $"预设文件已损坏或格式不正确（{detail}），原文件未被覆盖。请修复或删除 {FileName} 后重试。";
        return inner is null ? new InvalidDataException(message) : new InvalidDataException(message, inner);
    }
}
