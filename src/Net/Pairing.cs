using System;
using System.Formats.Asn1;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace MoonlightWinUI;

/// <summary>
/// Moonlight / GameStream 配对协议（Sunshine 兼容）。
///
/// 五个阶段（Gen7+ 用 SHA-256；主机 appversion 7.1.x）：
///   1. getservercert      HTTP  —— 拿服务器证书；这一请求会被主机挂起，直到用户在网页里确认 PIN
///   2. clientchallenge    HTTP  —— 发 AES 加密的随机挑战
///   3. serverchallengeresp HTTP —— 回哈希，拿 <c>pairingsecret</c>（服务器签名）
///   4. clientpairingsecret HTTP —— 客户端私钥签名，确认身份
///   5. pairchallenge      HTTPS —— 带客户端证书，主机正式收下这把证书
///
/// 密钥：AES-128-ECB，key = SHA256(salt || pin)[0..16]，无填充。
/// </summary>
internal static class Pairing
{
    public sealed record Result(bool Success, string Message, string? ServerCertPem);

    // 配对时告诉主机的客户端名：用本机主机名，主机端列表里能直接认出是哪台电脑
    private static string DeviceName =>
        string.IsNullOrWhiteSpace(Environment.MachineName) ? "Moonlight" : Environment.MachineName;

    private enum IdentityPreparation
    {
        Existing,
        Created,
        Invalid,
    }

    private sealed record PreparedIdentity(IdentityPreparation State, string UniqueId, string Error);

    /// <summary>
    /// 准备客户端身份（证书、私钥、uid 三者同目录）。
    ///   - 已有证书+私钥：只校验是否匹配；匹配就沿用，绝不因为 uid 缺失/参数变化而重新生成证书；
    ///     不匹配/损坏则报错并保留原文件（不覆盖、不轮换）。缺 uid 时由 CredStore 生成并原子落盘，之后稳定。
    ///   - 只有证书或只有私钥（残缺身份）：报错并保留原文件，不生成新文件去覆盖；
    ///   - 两者都不存在：生成新证书+私钥+全新 uid，通过 CredStore 成组安全落盘。
    /// 返回的 UniqueId 始终非空。
    /// </summary>
    private static PreparedIdentity PrepareClientIdentity(string certPath, string keyPath, string? uniqueId)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(certPath));
        var keyDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(keyPath));
        if (string.IsNullOrEmpty(dir) || !string.Equals(dir, keyDir, StringComparison.OrdinalIgnoreCase))
        {
            return new PreparedIdentity(IdentityPreparation.Invalid, string.Empty,
                "客户端证书与私钥必须位于同一目录");
        }

        var certExists = System.IO.File.Exists(certPath);
        var keyExists = System.IO.File.Exists(keyPath);

        if (certExists || keyExists)
        {
            if (!certExists || !keyExists)
            {
                return new PreparedIdentity(IdentityPreparation.Invalid, string.Empty,
                    "客户端配对身份不完整（client.crt / client.key 只剩其中一个），已保留原文件；请先备份，再手动清理后重新配对");
            }

            string certPem;
            string keyPem;
            try
            {
                certPem = System.IO.File.ReadAllText(certPath);
                keyPem = System.IO.File.ReadAllText(keyPath);
            }
            catch (Exception ex)
            {
                return new PreparedIdentity(IdentityPreparation.Invalid, string.Empty,
                    "读取客户端证书失败：" + ex.Message);
            }

            if (!CredStore.IsMatchingKeyPair(certPem, keyPem))
            {
                return new PreparedIdentity(IdentityPreparation.Invalid, string.Empty,
                    "客户端证书与私钥不匹配或已损坏，已保留原文件、不会自动轮换；请先备份，再手动清理后重新配对");
            }

            // 证书有效：沿用；只补稳定 uid（已有非空 uid 时原样返回，不轮换）
            var stableUid = CredStore.GetOrCreateUidForVerifiedIdentity(dir, uniqueId);
            return new PreparedIdentity(IdentityPreparation.Existing, stableUid, string.Empty);
        }

        // 既没有证书也没有私钥：可以新建。目录里若只有旧安装包留下的孤立 uniqueid.txt，
        // 新证书一律配全新 uid（由 CredStore 成组替换并支持失败还原），不阻止首次配对。
        var newUid = CredStore.NewUniqueId();
        try
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=Moonlight For PC",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            using var cert = request.CreateSelfSigned(
                DateTimeOffset.Now.AddDays(-1),
                DateTimeOffset.Now.AddYears(10));

            var certPem = cert.ExportCertificatePem();
            var keyPem = rsa.ExportPkcs8PrivateKeyPem();
            if (!CredStore.IsMatchingKeyPair(certPem, keyPem))
            {
                return new PreparedIdentity(IdentityPreparation.Invalid, string.Empty,
                    "生成客户端证书失败：新证书与私钥不匹配");
            }

            // 新证书必须配新 uid（主机端认证书；证书换了 uid 没换会被当成同一台已配对设备）。
            // 成组安全落盘；目录里若已有证书或私钥则拒绝覆盖，由 CredStore 抛出异常。
            CredStore.WriteNewIdentity(certPath, keyPath, certPem, keyPem, newUid);
            return new PreparedIdentity(IdentityPreparation.Created, newUid, string.Empty);
        }
        catch (Exception ex)
        {
            return new PreparedIdentity(IdentityPreparation.Invalid, string.Empty,
                "生成并保存客户端证书失败：" + ex.Message);
        }
    }

    /// <summary>生成一个 16 位十六进制设备 ID（和原有格式一致）。</summary>
    internal static string NewUniqueId() => CredStore.NewUniqueId();

    /// <summary>完整配对流程。host 可以是主机名或 IP；httpPort 是主机的 HTTP 端口（默认 47989，HTTPS 取 -5）。</summary>
    public static async Task<Result> PairAsync(
        string host,
        string pin,
        string certPath,
        string keyPath,
        string uniqueId,
        int httpPort = 47989,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        void Log(string line) => log?.Invoke(line);

        if (string.IsNullOrWhiteSpace(host))
        {
            return new Result(false, "主机为空", null);
        }

        if (pin.Length != 4 || !int.TryParse(pin, out _))
        {
            return new Result(false, "PIN 必须是 4 位数字", null);
        }

        // 身份准备：已有完整且匹配的证书/私钥沿用（缺 uid 只补稳定 uid，不轮换证书）；
        // 残缺/损坏/不匹配保留原文件并报错；只有证书和私钥都不存在时才新建，新证书配新 uid 并成组安全落盘。
        var identity = PrepareClientIdentity(certPath, keyPath, uniqueId);
        if (identity.State == IdentityPreparation.Invalid)
        {
            return new Result(false, identity.Error, null);
        }

        uniqueId = identity.UniqueId;
        if (identity.State == IdentityPreparation.Created)
        {
            Log($"新证书配新 uid：{uniqueId}");
        }

        X509Certificate2 clientCert;
        try
        {
            clientCert = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        }
        catch (Exception ex)
        {
            return new Result(false, "读取客户端证书失败：" + ex.Message, null);
        }

        using (clientCert)
        {
            var certPem = await System.IO.File.ReadAllTextAsync(certPath, cancellationToken).ConfigureAwait(false);
            var uid = Uri.EscapeDataString(uniqueId);
            var salt = RandomNumberGenerator.GetBytes(16);
            var aesKey = AesKey(salt, pin);
            var httpBase = $"http://{host}:{httpPort}";
            var httpsPort = Math.Max(1, httpPort - 5);   // Sunshine：47989 HTTP ↔ 47984 HTTPS

            using var shortHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            // 阶段 1 要等用户在主机网页上点确认，单独给它长超时
            using var pinHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

            try
            {
                // ---------------- 阶段 1：服务器证书 ----------------
                var query1 =
                    $"pair?uniqueid={uid}&uuid={uid}&devicename={DeviceName}&updateState=1" +
                    $"&phrase=getservercert&salt={Hex(salt)}&clientcert={Hex(Encoding.UTF8.GetBytes(certPem))}";
                Log("stage1: 请求服务器证书（等待主机确认 PIN）");
                var x1 = await GetXmlAsync(pinHttp, httpBase + "/" + query1, cancellationToken).ConfigureAwait(false);
                if (!CheckStatus(x1, out var status1))
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段1 " + status1, log).ConfigureAwait(false);
                }

                if (XmlValue(x1, "paired") != "1")
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段1 未配对（主机可能正在配对）", log).ConfigureAwait(false);
                }

                var serverCertPem = Encoding.UTF8.GetString(HexDecode(XmlValue(x1, "plaincert")));
                var serverCert = X509Certificate2.CreateFromPem(serverCertPem);
                Log($"stage1: 拿到服务器证书 {serverCert.Subject}");

                // ---------------- 阶段 2：客户端挑战 ----------------
                var clientChallenge = RandomNumberGenerator.GetBytes(16);
                var encryptedChallenge = AesEcb(clientChallenge, aesKey, encrypt: true);
                var query2 =
                    $"pair?uniqueid={uid}&uuid={uid}&devicename={DeviceName}&updateState=1" +
                    $"&clientchallenge={Hex(encryptedChallenge)}";
                Log("stage2: 发送客户端挑战");
                var x2 = await GetXmlAsync(shortHttp, httpBase + "/" + query2, cancellationToken).ConfigureAwait(false);
                if (!CheckStatus(x2, out var status2) || XmlValue(x2, "paired") != "1")
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段2 " + status2, log).ConfigureAwait(false);
                }

                var challengeResponseData = AesEcb(HexDecode(XmlValue(x2, "challengeresponse")), aesKey, encrypt: false);
                if (challengeResponseData.Length < 32 + 16)
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段2 挑战响应长度不对", log).ConfigureAwait(false);
                }

                var serverResponse = challengeResponseData[..32];               // SHA256(...)
                var challengeTail = challengeResponseData[32..48];              // 服务器 challenge 后半段

                // ---------------- 阶段 3：回应服务器挑战 ----------------
                var clientSecret = RandomNumberGenerator.GetBytes(16);
                var toHash = Concat(challengeTail, CertificateSignature(clientCert), clientSecret);
                var encryptedHash = AesEcb(SHA256.HashData(toHash), aesKey, encrypt: true);
                var query3 =
                    $"pair?uniqueid={uid}&uuid={uid}&devicename={DeviceName}&updateState=1" +
                    $"&serverchallengeresp={Hex(encryptedHash)}";
                Log("stage3: 回应服务器挑战");
                var x3 = await GetXmlAsync(shortHttp, httpBase + "/" + query3, cancellationToken).ConfigureAwait(false);
                if (!CheckStatus(x3, out var status3) || XmlValue(x3, "paired") != "1")
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段3 " + status3, log).ConfigureAwait(false);
                }

                var pairingSecret = HexDecode(XmlValue(x3, "pairingsecret"));
                if (pairingSecret.Length <= 16)
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段3 pairingsecret 太短", log).ConfigureAwait(false);
                }

                var serverSecret = pairingSecret[..16];
                var serverSignature = pairingSecret[16..];

                // 服务器签名必须能用 serverCert 验过，否则是中间人
                using (var serverRsa = serverCert.GetRSAPublicKey())
                {
                    if (serverRsa is null ||
                        !serverRsa.VerifyData(serverSecret, serverSignature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    {
                        return await FailAsync(shortHttp, httpBase, uid, "服务器签名校验失败（可能的中间人）", log).ConfigureAwait(false);
                    }
                }

                // PIN 校验：SHA256(clientChallenge || serverCertSig || serverSecret) 应等于 serverResponse
                var expected = Concat(clientChallenge, CertificateSignature(serverCert), serverSecret);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(expected), serverResponse))
                {
                    return await FailAsync(shortHttp, httpBase, uid, "PIN 不正确", log).ConfigureAwait(false);
                }

                // 到这里 serverCert 已被 PIN 挑战证明是本次用户确认的那台主机。记录它的 DER SHA-256（小写 hex），
                // 阶段 5 的 HTTPS 必须严格固定到这张证书（原生 OpenSSL 与 SChannel 回退同样校验）。
                var serverPin = CertSha256(serverCert);

                // 已知主机重配时不能绕过已存指纹：hosts.json 里该主机已保存的指纹必须与之一致。
                // 不一致时在提交客户端配对密钥（阶段 4）之前就拒绝，不覆盖已存指纹。
                var storedPinError = CheckStoredServerPin(host, httpPort, serverPin);
                if (storedPinError.Length > 0)
                {
                    Log("stage3: " + storedPinError);
                    return await FailAsync(shortHttp, httpBase, uid, storedPinError, log).ConfigureAwait(false);
                }

                // ---------------- 阶段 4：客户端配对密钥 ----------------
                byte[] clientSignature;
                using (var clientRsa = clientCert.GetRSAPrivateKey())
                {
                    if (clientRsa is null)
                    {
                        return new Result(false, "客户端证书没有私钥", null);
                    }

                    clientSignature = clientRsa.SignData(clientSecret, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }

                var clientPairingSecret = Concat(clientSecret, clientSignature);
                var query4 =
                    $"pair?uniqueid={uid}&uuid={uid}&devicename={DeviceName}&updateState=1" +
                    $"&clientpairingsecret={Hex(clientPairingSecret)}";
                Log("stage4: 提交客户端配对密钥");
                var x4 = await GetXmlAsync(shortHttp, httpBase + "/" + query4, cancellationToken).ConfigureAwait(false);
                if (!CheckStatus(x4, out var status4) || XmlValue(x4, "paired") != "1")
                {
                    return await FailAsync(shortHttp, httpBase, uid, "阶段4 " + status4, log).ConfigureAwait(false);
                }

                // ---------------- 阶段 5：HTTPS 收尾 ----------------
                Log("stage5: HTTPS pairchallenge");
                var x5 = await PairChallengeAsync(host, httpsPort, BuildChallengeQuery(uid), certPath, keyPath, serverPin, cancellationToken).ConfigureAwait(false);
                if (!CheckStatus(x5, out var status5) || XmlValue(x5, "paired") != "1")
                {
                    // 别调 unpair：阶段 4 主机已经收下证书，清会话会把刚建立的配对撤销
                    return new Result(false, "收尾阶段失败 " + status5 + "（主机可能已接受证书）", null);
                }

                Log("pairing: 成功");
                return new Result(true, "配对成功", serverCertPem);
            }
            catch (TaskCanceledException)
            {
                // 区分「用户点取消」和「HTTP 超时」：两者都抛 TaskCanceledException
                return new Result(
                    false,
                    cancellationToken.IsCancellationRequested
                        ? "已取消"
                        : "配对超时（PIN 没在主机网页确认？）",
                    null);
            }
            catch (Exception ex)
            {
                Log("pairing: 异常 " + ex);
                return new Result(false, "配对异常：" + ex.Message, null);
            }
        }
    }

    /// <summary>自检：只走「客户端证书 + HTTPS」这一段（ML_TLS_TEST 用），返回状态摘要。</summary>
    internal static async Task<string> ProbeTlsAsync(string host, string certPath, string keyPath, string uniqueId)
    {
        var uid = Uri.EscapeDataString(uniqueId);
        var target = $"/serverinfo?uniqueid={uid}&uuid={uid}";

        if (NativeTls.TryGet(host, 47984, target, certPath, keyPath, out var nativeBody, out var nativeError))
        {
            return "native OK " + Summarize(nativeBody);
        }

        try
        {
            using var tlsCert = LoadTlsClientCert(certPath, keyPath);
            using var handler = new HttpClientHandler
            {
                ClientCertificateOptions = ClientCertificateOption.Manual,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            handler.ClientCertificates.Add(tlsCert);
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var response = await http.GetAsync($"https://{host}:47984{target}").ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return $"native FAIL({nativeError}) | sChannel {(int)response.StatusCode} {Summarize(body)}";
        }
        catch (Exception ex)
        {
            return $"native FAIL({nativeError}) | sChannel EX {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static string Summarize(string xml)
    {
        var status = System.Text.RegularExpressions.Regex.Match(xml, "PairStatus>(\\d+)<");
        var hostname = System.Text.RegularExpressions.Regex.Match(xml, "<hostname>([^<]*)</hostname>");
        return $"host={hostname.Groups[1].Value} pairStatus={(status.Success ? status.Groups[1].Value : "?")}";
    }

    /// <summary>pairtls.dll（OpenSSL）：带客户端证书的 HTTPS GET，不依赖证书库。</summary>

    // ---------------- 底层 ----------------

    private static string BuildChallengeQuery(string uid) =>
        $"pair?uniqueid={uid}&uuid={uid}&devicename={DeviceName}&updateState=1&phrase=pairchallenge";

    /// <summary>证书 DER 的 SHA-256（64 位小写 hex）。</summary>
    private static string CertSha256(X509Certificate2 cert) =>
        Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

    /// <summary>把已保存的指纹规范化成小写 hex（去空白、冒号和连字符）；空/无效返回空串。</summary>
    private static string NormalizePin(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(stored.Length);
        foreach (var ch in stored)
        {
            if (ch == ':' || ch == '-' || char.IsWhiteSpace(ch))
            {
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    private static bool IsSha256Hex(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CertificateMatchesPin(X509Certificate2 certificate, string expectedPin)
    {
        try
        {
            var actual = CertSha256(certificate);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(actual),
                Encoding.ASCII.GetBytes(expectedPin));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 重配已知主机时不能绕过已存指纹：hosts.json（地址主名或别名）里该主机在**本次 HTTP 端口**上的已存指纹
    /// 必须与本次 PIN 验证过的 serverCert 指纹一致，否则拒绝继续（不覆盖已存 pin、不提交客户端密钥）。
    /// HostStore 存的是 HTTP 端口，只按传入的 httpPort 精确匹配，绝不猜测 https / ±5 端口（相邻端口可能是不同设备）。
    /// 没有已存指纹（首次配对/老记录）则通过，后续由 PIN 验证出的指纹严格固定本次请求并由上层保存。
    /// 返回空串表示没有已存指纹或一致；否则返回错误说明。
    /// </summary>
    private static string CheckStoredServerPin(string host, int httpPort, string verifiedPin)
    {
        try
        {
            var hosts = HostStore.Load();
            var entryPin = NormalizePin(HostStore.FindByAddress(hosts, host, httpPort)?.ServerCertSha256);
            if (entryPin.Length > 0 && !string.Equals(entryPin, verifiedPin, StringComparison.Ordinal))
            {
                return "主机证书指纹与本机已保存的不一致（可能不是原来那台主机）；已保留原有指纹，未继续配对";
            }

            return string.Empty;
        }
        catch (Exception ex)
        {
            return "核对已保存的主机证书指纹失败，已拒绝继续：" + ex.Message;
        }
    }

    /// <summary>
    /// 阶段 5 收尾：只信任本次 PIN 挑战已验证的 serverCert 指纹（expectedPin，64 位小写 hex）。
    /// 原生 OpenSSL 与 SChannel 回退都严格固定到此指纹，且都不跟随重定向。
    /// </summary>
    private static async Task<XDocument> PairChallengeAsync(
        string host, int httpsPort, string query5, string certPath, string keyPath, string expectedPin, CancellationToken ct)
    {
        // 没有经过 PIN 验证的指纹就绝不发收尾请求（fail closed），杜绝回退到“接受任意证书”
        if (!IsSha256Hex(expectedPin))
        {
            throw new InvalidOperationException("缺少 PIN 验证过的服务器证书指纹，拒绝收尾请求");
        }

        // 首选原生 OpenSSL：不碰证书库，低完整性进程也能用（见 PROGRESS.md §8）
        // expectedPin 非空 = 仅本次严格固定到该指纹（不读、不修改 hosts.json 的已存 pin）
        if (NativeTls.TryGet(host, httpsPort, "/" + query5, certPath, keyPath,
                out var body, out _, expectedPin: expectedPin))
        {
            return XDocument.Parse(body);
        }

        // 回退：SChannel（需要把私钥持久化进用户证书库；应用在 Low IL 下会失败）
        // 与原生路径同一标准：仅接受指纹完全相等的对端证书（DER SHA-256），并禁止自动跟随重定向。
        using var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                certificate is not null && CertificateMatchesPin(certificate, expectedPin),
            AllowAutoRedirect = false,
        };
        handler.ClientCertificates.Add(LoadTlsClientCert(certPath, keyPath));
        using var https = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        using var response = await https.GetAsync($"https://{host}:{httpsPort}/{query5}", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // 3xx 绝不跟随：按状态码失败返回，交给调用方走“收尾阶段失败”
            var code = (int)response.StatusCode;
            return new XDocument(new XElement(
                "root",
                new XAttribute("status_code", code.ToString()),
                new XAttribute("status_message", code is >= 300 and < 400 ? "重定向已拒绝" : response.ReasonPhrase ?? "请求失败")));
        }

        var fallbackBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return XDocument.Parse(fallbackBody);
    }

    /// <summary>
    /// SChannel 不认「临时密钥」的客户端证书（会报“没有识别提供给安全包的凭证”或“拒绝访问”），
    /// 必须把 PEM 转成 PFX 再以用户密钥集导入并把密钥持久化；容器随用户配置保存（DPAPI 保护）。
    /// </summary>
    private static X509Certificate2 LoadTlsClientCert(string certPath, string keyPath)
    {
        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        var pfx = pem.Export(X509ContentType.Pfx, "moonlight");
#pragma warning disable SYSLIB0057 // net8 还没有 X509CertificateLoader
        return new X509Certificate2(pfx, "moonlight", X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
#pragma warning restore SYSLIB0057
    }

    private static async Task<XDocument> GetXmlAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return XDocument.Parse(body);
    }

    private static bool CheckStatus(XDocument doc, out string message)
    {
        var root = doc.Root;
        var code = root?.Attribute("status_code")?.Value ?? "?";
        message = $"(status={code} {root?.Attribute("status_message")?.Value})";
        return code == "200";
    }

    private static string XmlValue(XDocument doc, string name) =>
        doc.Root?.Element(name)?.Value ?? string.Empty;

    private static async Task<Result> FailAsync(HttpClient http, string httpBase, string uid, string message, Action<string>? log)
    {
        log?.Invoke("pairing: 失败 " + message + "，清理主机侧会话");
        try
        {
            using var _ = await http.GetAsync($"{httpBase}/unpair?uniqueid={uid}").ConfigureAwait(false);
        }
        catch
        {
            // 清理失败不影响结论
        }

        return new Result(false, message, null);
    }

    private static byte[] AesKey(byte[] salt, string pin)
    {
        var salted = Concat(salt, Encoding.UTF8.GetBytes(pin));
        var hash = SHA256.HashData(salted);
        return hash[..16];
    }

    private static byte[] AesEcb(byte[] data, byte[] key, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
        return transform.TransformFinalBlock(data, 0, data.Length);
    }

    /// <summary>证书自身的签名字节（DER 里 signatureValue BIT STRING 的内容，RSA 2048 是 256 字节）。</summary>
    private static byte[] CertificateSignature(X509Certificate2 cert)
    {
        var reader = new AsnReader(cert.RawData, AsnEncodingRules.DER);
        var certificate = reader.ReadSequence();
        certificate.ReadEncodedValue();   // tbsCertificate
        certificate.ReadEncodedValue();   // signatureAlgorithm
        return certificate.ReadBitString(out _).ToArray();
    }

    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

    private static byte[] HexDecode(string hex) => Convert.FromHexString(hex.Trim());

    private static byte[] Concat(params byte[][] parts)
    {
        var length = 0;
        foreach (var part in parts)
        {
            length += part.Length;
        }

        var result = new byte[length];
        var offset = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }

        return result;
    }
}
