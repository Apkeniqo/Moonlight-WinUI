using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MoonlightWinUI;

/// <summary>局域网 mDNS 发现到的一台主机。仅用于展示和发起配对，不视为已验证或已配对。</summary>
internal sealed record LanDiscoveredHost(
    string InstanceName,
    string DisplayName,
    string HostName,
    string Address,
    int HttpPort);

internal sealed record LanDiscoveryResult(
    IReadOnlyList<LanDiscoveredHost> Hosts,
    int InterfaceCount,
    int PacketsReceived,
    int QueriesSent,
    string Error);

/// <summary>
/// 主动局域网发现：在每个可用的 IPv4 网卡上发 mDNS PTR 查询，按应答补齐 SRV/A。
/// 不使用系统缓存的被动浏览列表，因此刚启动、尚未广播的主机也能在多播查询后出现。
/// 同时支持新版 Sunshine 的 _nvstream._tcp 与旧版 _moonlight._tcp。
/// </summary>
internal static class LanDiscovery
{
    private static readonly IPAddress MulticastAddress = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;
    private static readonly string[] ServiceTypes =
    {
        "_nvstream._tcp.local",
        "_moonlight._tcp.local",
    };

    private sealed record LanAddress(IPAddress Address, int PrefixLength);

    private sealed record LanInterface(int Index, string Name, IReadOnlyList<LanAddress> Addresses);

    private sealed class ScanChannel
    {
        public LanInterface Interface { get; init; } = null!;
        public Socket Socket { get; init; } = null!;
        public MdnsCollector Collector { get; } = new();
        public bool SharedPort { get; init; }
        public bool Joined { get; init; }
        public int Packets { get; set; }
        public int Sent { get; set; }
        public int Bursts { get; set; }
        public TimeSpan NextBurstAt { get; set; }
        public TimeSpan NextFollowupAt { get; set; }
        public string? FatalSendError { get; set; }
    }

    public static Task<LanDiscoveryResult> DiscoverAsync(
        TimeSpan? timeout = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var duration = timeout ?? TimeSpan.FromMilliseconds(2500);
        return Task.Run(() => Discover(duration, log, cancellationToken), cancellationToken);
    }

    private static LanDiscoveryResult Discover(TimeSpan timeout, Action<string>? log, CancellationToken cancellationToken)
    {
        var interfaces = GetLanInterfaces(log);
        if (interfaces.Count == 0)
        {
            return new LanDiscoveryResult(Array.Empty<LanDiscoveredHost>(), 0, 0, 0, "未找到可用的局域网 IPv4 接口");
        }

        var channels = new List<ScanChannel>();
        try
        {
            foreach (var item in interfaces)
            {
                var socket = OpenSocket(item, log, out var sharedPort, out var joined);
                if (socket is not null)
                {
                    channels.Add(new ScanChannel
                    {
                        Interface = item, Socket = socket, SharedPort = sharedPort, Joined = joined,
                    });
                }
            }

            if (channels.Count == 0)
            {
                return new LanDiscoveryResult(Array.Empty<LanDiscoveredHost>(), 0, 0, 0, "无法创建 mDNS 查询端口");
            }

            var baseQueries = ServiceTypes.Select(type => MdnsPacket.BuildQuery(type, 12)).ToArray();
            var packetCount = 0;
            var sentCount = 0;
            var buffer = new byte[16384];
            var watch = Stopwatch.StartNew();
            var followupInterval = TimeSpan.FromMilliseconds(500);

            void SendBatch(ScanChannel channel, IReadOnlyList<byte[]> packets)
            {
                foreach (var packet in packets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        _ = channel.Socket.SendTo(packet, new IPEndPoint(MulticastAddress, MdnsPort));
                        channel.Sent++;
                        sentCount++;
                    }
                    catch (SocketException ex)
                    {
                        channel.FatalSendError ??= ex.Message;
                        if (channel.Bursts == 0)
                        {
                            log?.Invoke($"send failed if={channel.Interface.Index}:{channel.Interface.Name} " +
                                        $"({ex.SocketErrorCode}) {ex.Message}");
                        }
                    }
                }
            }

            void SendMissing(ScanChannel channel, TimeSpan now)
            {
                // 追问有独立于 PTR 三批上限的节奏：即使第三批后发出的 SRV/A 追问丢失，也在本轮结束前重试。
                var missing = channel.Collector.BuildFollowupQueries();
                if (missing.Count > 0)
                {
                    SendBatch(channel, missing);
                }

                channel.NextFollowupAt = now + followupInterval;
            }

            while (watch.Elapsed < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var receivedAny = false;
                foreach (var channel in channels)
                {
                    var now = watch.Elapsed;
                    // 每块网卡各自一份 socket + collector，同名但位于不同链路的设备不会串数据。
                    if (channel.Bursts < 3 && now >= channel.NextBurstAt)
                    {
                        SendBatch(channel, baseQueries);
                        channel.Bursts++;
                        channel.NextBurstAt = TimeSpan.FromMilliseconds(channel.Bursts * 800);
                    }
                    if (now >= channel.NextFollowupAt)
                    {
                        SendMissing(channel, now);
                    }

                    var reads = 0;
                    while (reads < 16 && channel.Socket.Poll(0, SelectMode.SelectRead))
                    {
                        reads++;
                        receivedAny = true;
                        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                        int length;
                        try
                        {
                            length = channel.Socket.ReceiveFrom(buffer, ref remote);
                        }
                        catch (SocketException ex)
                        {
                            if (ex.SocketErrorCode != SocketError.ConnectionReset)
                            {
                                log?.Invoke($"receive failed if={channel.Interface.Index}: {ex.SocketErrorCode} {ex.Message}");
                            }

                            break;   // ConnectionReset 是 Windows 对 ICMP 的映射，不影响后续轮询。
                        }

                        if (length < 12 || (buffer[2] & 0x80) == 0)
                        {
                            continue;   // 太短或是我们自己回环收到的查询。
                        }

                        channel.Packets++;
                        packetCount++;
                        if (!MdnsPacket.TryParse(buffer, length, out var packet, out var parseError))
                        {
                            log?.Invoke($"ignore packet from {remote} if={channel.Interface.Index}: {parseError}");
                            continue;
                        }

                        if (channel.Collector.Consume(packet))
                        {
                            // 有的实现只在 PTR 应答里带服务名，需要再主动问这个实例的 SRV/A。
                            SendMissing(channel, watch.Elapsed);
                        }
                    }
                }

                if (!receivedAny)
                {
                    Thread.Sleep(8);
                }
            }

            var allHosts = new List<LanDiscoveredHost>();
            foreach (var channel in channels)
            {
                var found = SelectHosts(channel.Collector.BuildHosts(), channel.Interface);
                allHosts.AddRange(found);
                log?.Invoke($"channel if={channel.Interface.Index}:{channel.Interface.Name} " +
                            $"packets={channel.Packets} sent={channel.Sent} sharedPort={channel.SharedPort} " +
                            $"joined={channel.Joined} hosts={found.Count}");
            }

            // 本机自己开机自启的 Sunshine 也会响应 mDNS；它不能被当作可连接的远端主机。
            var localAddresses = GetLocalIPv4Addresses(log);
            var remoteHosts = ExcludeLocalAddresses(allHosts, localAddresses);
            var localExcluded = allHosts.Count - remoteHosts.Count;

            // 跨网卡只按可达端点去重；不能仅凭主机名合并，否则两个隔离链路里的同名主机会互相覆盖。
            var hosts = remoteHosts
                .GroupBy(h => $"{h.Address}|{h.HttpPort}", StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .OrderBy(h => h.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(h => h.Address, StringComparer.Ordinal)
                .ToList();
            if (hosts.Count == 0 && sentCount == 0 && channels.All(c => !string.IsNullOrWhiteSpace(c.FatalSendError)))
            {
                return new LanDiscoveryResult(hosts, channels.Count, packetCount, sentCount,
                    "无法发送局域网发现请求：" + channels[0].FatalSendError);
            }

            log?.Invoke($"done channels={channels.Count} packets={packetCount} sent={sentCount} " +
                        $"hosts={hosts.Count} localExcluded={localExcluded}");
            return new LanDiscoveryResult(hosts, channels.Count, packetCount, sentCount, string.Empty);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Invoke($"failed {ex.GetType().Name}: {ex.Message}");
            return new LanDiscoveryResult(Array.Empty<LanDiscoveredHost>(), interfaces.Count, 0, 0,
                $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            foreach (var channel in channels)
            {
                channel.Socket.Dispose();
            }
        }
    }

    private static List<LanInterface> GetLanInterfaces(Action<string>? log)
    {
        var result = new List<LanInterface>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                // 只走常见物理局域网介质：Meta/TUN/WireGuard 等虚拟网卡可能伪装成普通 Ethernet，
                // 但类型不是下面这些，避免把 mDNS 查询发进代理/隧道接口。
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or
                        NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet or
                        NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx or
                        NetworkInterfaceType.Ethernet3Megabit) ||
                    !nic.SupportsMulticast)
                {
                    continue;
                }

                IPInterfaceProperties properties;
                IPv4InterfaceProperties? ipv4;
                try
                {
                    properties = nic.GetIPProperties();
                    ipv4 = properties.GetIPv4Properties();
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                if (ipv4 is null)
                {
                    continue;
                }

                var addresses = new List<LanAddress>();
                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(unicast.Address) ||
                        IsLinkLocalV4(unicast.Address))
                    {
                        continue;
                    }

                    addresses.Add(new LanAddress(unicast.Address, unicast.PrefixLength));
                }

                if (addresses.Count > 0)
                {
                    result.Add(new LanInterface(ipv4.Index, nic.Name, addresses));
                    log?.Invoke($"interface {nic.Name} if={ipv4.Index} ip={string.Join(",", addresses.Select(a => $"{a.Address}/{a.PrefixLength}"))}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"enumerate interfaces failed: {ex.Message}");
        }

        return result;
    }

    /// <summary>本机所有网卡的 IPv4（含隧道/虚拟适配器），用于剔除本机 Sunshine 的自我发现结果。</summary>
    private static HashSet<string> GetLocalIPv4Addresses(Action<string>? log)
    {
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            addresses.Add(unicast.Address.ToString());
                        }
                    }
                }
                catch (NetworkInformationException)
                {
                    // 虚拟/未启用的伪网卡没有可读的 IPv4 属性，不影响其他本机地址的采集。
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"enumerate local addresses failed: {ex.Message}");
        }

        return addresses;
    }

    internal static List<LanDiscoveredHost> ExcludeLocalAddresses(
        IEnumerable<LanDiscoveredHost> hosts,
        IReadOnlySet<string> localAddresses)
    {
        return hosts.Where(h => !localAddresses.Contains(h.Address)).ToList();
    }

    private static Socket? OpenSocket(LanInterface item, Action<string>? log, out bool sharedPort, out bool joined)
    {
        sharedPort = false;
        joined = false;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.ExclusiveAddressUse = false;

            try
            {
                socket.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                sharedPort = true;
            }
            catch (SocketException ex)
            {
                // 端口被独占时退回临时端口：仍能收到遵守旧式单播规则的应答。
                log?.Invoke($"bind 5353 failed ({ex.SocketErrorCode})，改用临时端口: {ex.Message}");
                socket.Bind(new IPEndPoint(IPAddress.Any, 0));
            }

            socket.ReceiveBufferSize = 65536;
            socket.SendTimeout = 500;
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                IPAddress.HostToNetworkOrder(item.Index));

            try
            {
                // Windows 的 UDP 收到 ICMP Port Unreachable 后可能让下一次 Receive 抛 10054。
                socket.IOControl(unchecked((IOControlCode)0x9800000C), new byte[] { 0, 0, 0, 0 }, null);
            }
            catch
            {
                // 非 Windows / 不支持该控制码时忽略，接收循环另有 ConnectionReset 保护。
            }

            if (sharedPort)
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership,
                        new MulticastOption(MulticastAddress, item.Index));
                    joined = true;
                }
                catch (SocketException ex)
                {
                    log?.Invoke($"join failed if={item.Index}:{item.Name} ({ex.SocketErrorCode}) {ex.Message}");
                }
            }

            return socket;
        }
        catch (Exception ex)
        {
            log?.Invoke($"open socket failed if={item.Index}:{item.Name}: {ex.Message}");
            socket.Dispose();
            return null;
        }
    }

    private static List<LanDiscoveredHost> SelectHosts(
        IReadOnlyList<LanDiscoveredHost> hosts,
        LanInterface item)
    {
        var selected = new List<LanDiscoveredHost>();
        foreach (var group in hosts.GroupBy(h => $"{h.HostName}|{h.HttpPort}", StringComparer.OrdinalIgnoreCase))
        {
            // 同一主机可能广播多个 A 记录（虚拟网卡/VPN）。能用本机局域网子网直连的优先。
            var best = group
                .OrderBy(h => IsInLocalSubnet(IPAddress.Parse(h.Address), item) ? 0 : 1)
                .ThenBy(h => h.Address, StringComparer.Ordinal)
                .First();
            selected.Add(best);
        }

        return selected
            .OrderBy(h => h.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Address, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsInLocalSubnet(IPAddress address, LanInterface item)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }

        var value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        foreach (var localInfo in item.Addresses)
        {
            var local = localInfo.Address.GetAddressBytes();
            if (local.Length != 4)
            {
                continue;
            }

            var localValue = ((uint)local[0] << 24) | ((uint)local[1] << 16) | ((uint)local[2] << 8) | local[3];
            var mask = localInfo.PrefixLength <= 0 ? 0u : localInfo.PrefixLength >= 32 ? uint.MaxValue : uint.MaxValue << (32 - localInfo.PrefixLength);
            if ((value & mask) == (localValue & mask))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLinkLocalV4(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }
}

/// <summary>mDNS 应答中需要的最小记录集。类型和压缩名都按 RFC 1035 wire format 解析。</summary>
internal sealed class MdnsPacket
{
    internal sealed class Record
    {
        public string Name { get; set; } = string.Empty;
        public ushort Type { get; init; }
        public ushort Class { get; init; } = 1;
        public uint Ttl { get; init; }
        public string? TargetName { get; set; }
        public int Port { get; set; }
        public string? Address { get; set; }
    }

    public List<Record> Records { get; } = new();

    public static byte[] BuildQuery(string name, ushort type)
    {
        var bytes = new List<byte>(32)
        {
            0, 0,      // ID：mDNS 查询为 0
            0, 0,      // flags：标准查询
            0, 1,      // QDCOUNT
            0, 0,      // ANCOUNT
            0, 0,      // NSCOUNT
            0, 0,      // ARCOUNT
        };

        var wireNameBytes = 1;   // 末尾根标签。
        foreach (var label in ParsePresentationName(name))
        {
            var encoded = Encoding.UTF8.GetBytes(label);
            if (encoded.Length is 0 or > 63)
            {
                throw new ArgumentException("mDNS label length is invalid", nameof(name));
            }

            wireNameBytes += 1 + encoded.Length;
            if (wireNameBytes > 255)
            {
                throw new ArgumentException("mDNS name is longer than 255 wire bytes", nameof(name));
            }

            bytes.Add((byte)encoded.Length);
            bytes.AddRange(encoded);
        }

        bytes.Add(0);                       // root label
        bytes.Add((byte)(type >> 8));
        bytes.Add((byte)type);
        bytes.Add(0);
        bytes.Add(1);                       // IN
        return bytes.ToArray();
    }

    public static bool TryParse(byte[] message, int length, out MdnsPacket packet, out string error)
    {
        packet = new MdnsPacket();
        error = string.Empty;
        if (message is null || length < 12 || length > message.Length)
        {
            error = "short DNS header";
            return false;
        }

        var flags = ReadU16(message, 2);
        if ((flags & 0x8000) == 0 || ((flags >> 11) & 0x0F) != 0 || (flags & 0x000F) != 0)
        {
            error = "not a standard DNS response";
            return false;
        }

        var questionCount = ReadU16(message, 4);
        var answerCount = ReadU16(message, 6);
        var authorityCount = ReadU16(message, 8);
        var additionalCount = ReadU16(message, 10);
        var totalRecords = answerCount + authorityCount + additionalCount;
        if (totalRecords > 512)
        {
            error = "too many DNS records";
            return false;
        }

        var offset = 12;
        for (var i = 0; i < questionCount; i++)
        {
            if (!TryReadName(message, length, offset, out _, out offset) || offset + 4 > length)
            {
                error = "truncated DNS question";
                return false;
            }

            offset += 4;
        }

        for (var i = 0; i < totalRecords; i++)
        {
            if (!TryReadName(message, length, offset, out var name, out offset) || offset + 10 > length)
            {
                error = "truncated DNS record header";
                return false;
            }

            var type = ReadU16(message, offset);
            var dnsClass = ReadU16(message, offset + 2);
            var ttl = ReadU32(message, offset + 4);
            var dataLength = ReadU16(message, offset + 8);
            var dataOffset = offset + 10;
            var dataEnd = dataOffset + dataLength;
            if (dataEnd > length)
            {
                error = "truncated DNS record data";
                return false;
            }

            var record = new Record
            {
                Name = name,
                Type = type,
                Class = dnsClass,
                Ttl = ttl,
            };

            switch (type)
            {
                case 12:   // PTR
                    if (!TryReadName(message, length, dataOffset, out var target, out var afterTarget) ||
                        afterTarget != dataEnd)
                    {
                        error = "invalid PTR target";
                        return false;
                    }

                    record.TargetName = target;
                    break;
                case 33:   // SRV
                    if (dataLength < 7 ||
                        !TryReadName(message, length, dataOffset + 6, out var srvTarget, out var afterSrv) ||
                        afterSrv != dataEnd)
                    {
                        error = "invalid SRV data";
                        return false;
                    }

                    record.Port = ReadU16(message, dataOffset + 4);
                    record.TargetName = srvTarget;
                    break;
                case 1:    // A
                    if (dataLength != 4)
                    {
                        error = "invalid A record length";
                        return false;
                    }

                    record.Address = new IPAddress(new[]
                    {
                        message[dataOffset], message[dataOffset + 1], message[dataOffset + 2], message[dataOffset + 3],
                    }).ToString();
                    break;
            }

            packet.Records.Add(record);
            offset = dataEnd;
        }

        return true;
    }

    /// <summary>转义 DNS 展示名中的字面量点号和反斜杠，保证标签边界可逆（RFC 1035 presentation format）。</summary>
    internal static string EscapeLabel(string label)
    {
        var builder = new StringBuilder(label.Length);
        foreach (var ch in label)
        {
            if (ch is '.' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    internal static string UnescapeLabel(string presentation)
    {
        var builder = new StringBuilder(presentation.Length);
        for (var i = 0; i < presentation.Length; i++)
        {
            var ch = presentation[i];
            if (ch == '\\' && i + 1 < presentation.Length)
            {
                i++;
                builder.Append(presentation[i]);
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    private static List<string> ParsePresentationName(string name)
    {
        var labels = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (ch == '\\')
            {
                if (i + 1 >= name.Length)
                {
                    throw new ArgumentException("mDNS name ends with an escape character", nameof(name));
                }

                current.Append(name[++i]);
                continue;
            }

            if (ch == '.')
            {
                if (current.Length == 0)
                {
                    if (i == name.Length - 1 && labels.Count > 0)
                    {
                        break;   // 最后一个点表示根标签，不是空标签。
                    }

                    throw new ArgumentException("mDNS name contains an empty label", nameof(name));
                }

                labels.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            labels.Add(current.ToString());
        }

        if (labels.Count == 0)
        {
            throw new ArgumentException("mDNS name is empty", nameof(name));
        }

        return labels;
    }

    private static bool TryReadName(byte[] message, int length, int start, out string name, out int nextOffset)
    {
        name = string.Empty;
        nextOffset = start;
        if (start < 0 || start >= length)
        {
            return false;
        }

        var labels = new List<string>();
        var offset = start;
        var jumped = false;
        var jumps = 0;
        var totalNameBytes = 1;   // 末尾根标签也占 1 字节。

        while (true)
        {
            if (offset < 0 || offset >= length)
            {
                return false;
            }

            var size = message[offset];
            if (size == 0)
            {
                if (!jumped)
                {
                    nextOffset = offset + 1;
                }

                name = string.Join(".", labels);
                return true;
            }

            if ((size & 0xC0) == 0xC0)
            {
                if (offset + 1 >= length)
                {
                    return false;
                }

                var pointer = ((size & 0x3F) << 8) | message[offset + 1];
                if (!jumped)
                {
                    nextOffset = offset + 2;
                    jumped = true;
                }

                if (++jumps > 32 || pointer >= length)
                {
                    return false;
                }

                offset = pointer;
                continue;
            }

            if ((size & 0xC0) != 0 || size > 63 || offset + 1 + size > length || labels.Count >= 128)
            {
                return false;
            }

            totalNameBytes += size + 1;
            if (totalNameBytes > 255)
            {
                return false;
            }

            labels.Add(EscapeLabel(Encoding.UTF8.GetString(message, offset + 1, size)));
            offset += 1 + size;
        }
    }

    private static ushort ReadU16(byte[] message, int offset)
        => (ushort)((message[offset] << 8) | message[offset + 1]);

    private static uint ReadU32(byte[] message, int offset)
        => ((uint)message[offset] << 24) |
           ((uint)message[offset + 1] << 16) |
           ((uint)message[offset + 2] << 8) |
           message[offset + 3];
}

/// <summary>把一轮发现中多个 UDP 应答里的 PTR/SRV/A 按实例和主机名拼起来。</summary>
internal sealed class MdnsCollector
{
    private sealed class Instance
    {
        public string Key { get; init; } = string.Empty;
        public string InstanceName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string HostName { get; set; } = string.Empty;
        public int Port { get; set; }
    }

    private static readonly string[] ServiceTypes =
    {
        "_nvstream._tcp.local",
        "_moonlight._tcp.local",
    };

    private readonly Dictionary<string, Instance> _instances = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _addresses = new(StringComparer.OrdinalIgnoreCase);

    public bool Consume(MdnsPacket packet)
    {
        var changed = false;
        foreach (var record in packet.Records)
        {
            if ((record.Class & 0x7fff) != 1)
            {
                continue;   // 只处理 IN 类记录；最高位是 mDNS 的 cache-flush 标志。
            }

            var owner = Normalize(record.Name);
            if (owner.Length == 0)
            {
                continue;
            }

            if (record.Ttl == 0)
            {
                changed |= Remove(record, owner);
                continue;   // goodbye 包，撤销已知记录而不是当作在线设备。
            }

            switch (record.Type)
            {
                case 12:   // PTR：服务类型 → 实例名
                    if (!string.IsNullOrEmpty(record.TargetName) &&
                        TryServiceType(record.Name, exact: true, out var ptrType))
                    {
                        var instanceName = record.TargetName;
                        if (!_instances.ContainsKey(Normalize(instanceName)))
                        {
                            changed |= GetInstance(record.TargetName, ptrType) is not null;
                        }
                    }

                    break;

                case 33:   // SRV：实例名 → 目标主机 + HTTP 端口
                    if (!string.IsNullOrEmpty(record.TargetName) && record.Port is > 0 and <= 65535)
                    {
                        Instance? instance = null;
                        if (_instances.TryGetValue(owner, out var existing))
                        {
                            instance = existing;
                        }
                        else if (TryServiceType(record.Name, exact: false, out var srvType))
                        {
                            instance = GetInstance(record.Name, srvType);
                        }

                        if (instance is not null)
                        {
                            var host = Normalize(record.TargetName);
                            if (host.Length > 0 && instance.HostName.Length == 0)
                            {
                                instance.HostName = host;
                                changed = true;
                            }

                            if (instance.Port == 0)
                            {
                                instance.Port = record.Port;
                                changed = true;
                            }
                        }
                    }

                    break;

                case 1:    // A：目标主机名 → IPv4
                    if (record.Address is not null &&
                        IPAddress.TryParse(record.Address, out var address) &&
                        address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address) && !IsLinkLocal(address))
                    {
                        if (!_addresses.TryGetValue(owner, out var list))
                        {
                            list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            _addresses[owner] = list;
                        }

                        if (list.Add(record.Address))
                        {
                            changed = true;
                        }
                    }

                    break;
            }
        }

        return changed;
    }

    public List<LanDiscoveredHost> BuildHosts()
    {
        var hosts = new List<LanDiscoveredHost>();
        foreach (var instance in _instances.Values)
        {
            if (instance.HostName.Length == 0 || instance.Port is <= 0 or > 65535)
            {
                continue;
            }

            if (!_addresses.TryGetValue(instance.HostName, out var addresses) || addresses.Count == 0)
            {
                continue;
            }

            foreach (var address in addresses)
            {
                hosts.Add(new LanDiscoveredHost(instance.InstanceName, instance.DisplayName,
                    instance.HostName, address, instance.Port));
            }
        }

        return hosts;
    }

    /// <summary>本轮还缺 SRV 或 A 的实例：按应答中的信息继续追问（而不是被动等广播）。</summary>
    public List<byte[]> BuildFollowupQueries()
    {
        var result = new List<byte[]>();
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var instance in _instances.Values)
        {
            if (instance.HostName.Length == 0 || instance.Port == 0)
            {
                var key = "SRV|" + instance.Key;
                if (asked.Add(key))
                {
                    try
                    {
                        result.Add(MdnsPacket.BuildQuery(instance.InstanceName, 33));
                    }
                    catch (ArgumentException)
                    {
                        // 对端广播的实例名不符合可重新编码的标签格式，跳过追问，不影响其他主机。
                    }
                }
            }

            if (instance.HostName.Length > 0 &&
                (!_addresses.TryGetValue(instance.HostName, out var addresses) || addresses.Count == 0))
            {
                var key = "A|" + instance.HostName;
                if (asked.Add(key))
                {
                    try
                    {
                        result.Add(MdnsPacket.BuildQuery(instance.HostName, 1));
                    }
                    catch (ArgumentException)
                    {
                        // 同上：只忽略这个主机名的追问。
                    }
                }
            }
        }

        return result;
    }

    private Instance? GetInstance(string rawName, string serviceType)
    {
        var name = rawName;
        var key = Normalize(name);
        if (key.Length == 0)
        {
            return null;
        }

        if (_instances.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var suffix = "." + serviceType;
        var presentation = name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? name[..^suffix.Length]
            : name.Split('.')[0];
        var display = Sanitize(MdnsPacket.UnescapeLabel(presentation));
        if (display.Length == 0)
        {
            display = "未命名主机";
        }

        var instance = new Instance { Key = key, InstanceName = name, DisplayName = display };
        _instances[key] = instance;
        return instance;
    }

    private static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            builder.Append(char.IsControl(ch) ? ' ' : ch);
        }

        return builder.ToString().Trim();
    }

    private static bool IsLinkLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }

    private bool Remove(MdnsPacket.Record record, string owner)
    {
        switch (record.Type)
        {
            case 12:
                return !string.IsNullOrEmpty(record.TargetName) && _instances.Remove(Normalize(record.TargetName));
            case 33:
                return _instances.Remove(owner);
            case 1:
                if (record.Address is not null && _addresses.TryGetValue(owner, out var list))
                {
                    var removed = list.Remove(record.Address);
                    if (list.Count == 0)
                    {
                        _addresses.Remove(owner);
                    }

                    return removed;
                }

                return false;
            default:
                return false;
        }
    }

    private static string Normalize(string name) => name.Trim().ToLowerInvariant();

    private static bool TryServiceType(string name, bool exact, out string type)
    {
        var normalized = Normalize(name);
        foreach (var candidate in ServiceTypes)
        {
            if (exact
                ? normalized.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                : normalized.EndsWith("." + candidate, StringComparison.OrdinalIgnoreCase))
            {
                type = candidate;
                return true;
            }
        }

        type = string.Empty;
        return false;
    }
}
