using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MoonlightWinUI;

/// <summary>
/// 客户端配对身份（client.crt / client.key / uniqueid.txt）的存放位置。
///
/// 为什么不再放 exe 目录：
///   - 安装版在 C:\Program Files，普通权限写不进去（重新配对会失败）；
///   - 开发版（bin\x64\Debug）和安装版应该是**同一份身份**，否则每换一个构建就变成“未配对”，
///     报错还是 OpenSSL 的 <c>load client certificate: No such file or directory</c>。
///
/// 现在统一放 %LOCALAPPDATA%\MoonlightForPC\creds（和日志同一个根），
/// 首次访问时如果主目录里完全没有凭据、而 exe 目录里有完整旧身份，会先验证证书与私钥匹配，
/// 再把三件套成组原子迁移过来（兼容老版本配对过的用户）。
///
/// 规则：
///   - 唯一权威目录是主目录：主目录里已有任何凭据文件（哪怕残缺或损坏）就只用主目录，绝不从 exe 目录拼凑，
///     也绝不覆盖或修复原文件；任何时候都不回退到 exe 目录；
///   - 只有主目录完全没有凭据文件时才尝试整组迁移 exe 目录的完整旧身份（需证书与私钥匹配）；
///     旧身份残缺/损坏/密钥不匹配就跳过，不动源目录，主目录照常用于新建；
///   - 主目录不可用，或已验证的完整旧身份迁移写入失败 → 阻止生成新身份（也不退回 exe），不抛异常拖垮启动；
///   - 新建身份三件套（证书、私钥、uid）先写临时文件并刷盘，再原子改名，失败回滚；已有证书或私钥绝不覆盖；
///   - 缺 uid 时稳定生成（16 位 hex）并落盘；没有有效凭据或目录不可写时只在进程内稳定兜底，不改任何文件。
/// </summary>
internal static class CredStore
{
    public const string CrtName = "client.crt";
    public const string KeyName = "client.key";
    public const string UidName = "uniqueid.txt";

    private static readonly object Gate = new();
    private static string? _dir;

    /// <summary>主目录不可用，或已验证的完整旧身份迁移写入失败：本次进程内拒绝再生成新身份（不回退 exe）。</summary>
    private static bool _newIdentityBlocked;

    /// <summary>还没有成功落盘的 uid（按目录缓存）：同一进程内始终返回同一个值。</summary>
    private static readonly Dictionary<string, string> PendingUids = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 身份目录：唯一权威的主目录（首次访问尝试一次整组迁移）。
    /// 创建失败时仍返回主目录路径（不抛、不回退 exe，由使用方按不可写处理）。
    /// </summary>
    public static string Dir
    {
        get
        {
            var dir = _dir;
            if (dir is not null)
            {
                return dir;
            }

            lock (Gate)
            {
                if (_dir is null)
                {
                    _dir = ResolveDir();
                }

                return _dir;
            }
        }
    }

    public static string PathOf(string fileName) => Path.Combine(Dir, fileName);

    /// <summary>
    /// 启动时主动搬一次旧身份。
    /// 否则只有等用户去连接/配对（第一次访问 <see cref="Dir"/>）才迁移，
    /// 而那时已经因为"证书不存在"报错了。
    /// </summary>
    public static void EnsureMigrated()
    {
        CredDiag.Report(PrimaryCredsDir, ExeCredsDir);

        _ = Dir;

        AppDataStore.Append("app.log",
            $"{DateTime.Now:HH:mm:ss.fff} creds: migrate end dir={Dir} hasIdentity={HasIdentity}{Environment.NewLine}");
    }

    public static string CrtPath => PathOf(CrtName);
    public static string KeyPath => PathOf(KeyName);
    public static string UidPath => PathOf(UidName);

    /// <summary>身份文件是否齐全（缺一个就需要重新配对）。</summary>
    public static bool HasIdentity => File.Exists(CrtPath) && File.Exists(KeyPath);

    /// <summary>旧位置：exe 所在目录的 creds（1.1.75 及更早版本都放这里，安装版就是 Program Files 下）。</summary>
    private static string ExeCredsDir => Path.Combine(AppContext.BaseDirectory, "creds");

    /// <summary>新位置：%LOCALAPPDATA%\MoonlightForPC\creds。</summary>
    private static string PrimaryCredsDir => Path.Combine(AppDataStore.PrimaryDir, "creds");

    /// <summary>
    /// 选身份目录并（仅首次、且主目录完全没有任何凭据文件时）整组迁移旧身份。
    /// 唯一权威目录是主目录；任何情况都不回退 exe 目录，也不按单文件混拼：
    ///   1. 主目录已有任何凭据文件（client.crt / client.key / uniqueid.txt）→ 用主目录；
    ///      即使残缺或损坏也保留现场，不从 exe 目录补任何文件；
    ///   2. 主目录为空 → 创建主目录并尝试整组迁移 exe 目录的完整旧身份（需证书与私钥匹配）：
    ///      旧身份残缺/损坏 → 不迁移，留在主目录新建；主目录不可用或迁移写入失败 → 阻止再生成新身份；
    /// 启动不抛异常（Dir / EnsureMigrated 不崩），失败原因写 app.log。
    /// 注意：不要在这里再次访问 <see cref="Dir"/>，会递归。
    /// </summary>
    private static string ResolveDir()
    {
        var primary = PrimaryCredsDir;
        if (HasAnyCredentialIn(primary))
        {
            return primary;
        }

        try
        {
            Directory.CreateDirectory(primary);
        }
        catch (Exception ex)
        {
            // 主目录不可写：不回退 exe，只允许 GetOrCreateUid 的内存兜底；新证书/私钥一律拒绝落盘
            _newIdentityBlocked = true;
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 主目录不可用，已阻止生成新身份（不回退 exe 目录） {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
            return primary;
        }

        try
        {
            MigrateLegacyIdentity(primary, ExeCredsDir);
        }
        catch (Exception ex)
        {
            // 只有“完整且密钥匹配的旧身份”写入失败才会走到这里：源目录保持原样，阻止生成新身份（不回退 exe）
            _newIdentityBlocked = true;
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 迁移失败 {ex.GetType().Name}: {ex.Message}；已阻止生成新身份{Environment.NewLine}");
        }

        return primary;
    }

    /// <summary>目录里是否存在任意一个凭据文件（证书、私钥或 uid）。</summary>
    private static bool HasAnyCredentialIn(string dir) =>
        File.Exists(Path.Combine(dir, CrtName)) ||
        File.Exists(Path.Combine(dir, KeyName)) ||
        File.Exists(Path.Combine(dir, UidName));

    /// <summary>
    /// 首次整组迁移 exe 目录的旧身份。只有证书和私钥都存在、可读且密钥匹配才迁移；
    /// 任一文件缺失/损坏/不匹配就原样保留源目录并跳过（一个文件也不复制；旧版仅有孤立 uid 不会阻止新安装首次配对）。
    /// 旧 uid 非空则原样沿用（只去掉首尾空白）；缺失/空白时生成新 uid 与旧证书配套，一起成组落盘。
    /// 源不可读/残缺时直接返回；只有“已验证有效的旧身份”写入失败才向上抛出，由 ResolveDir 标记阻止新建。
    /// </summary>
    private static void MigrateLegacyIdentity(string targetDir, string srcDir)
    {
        if (SameDirectory(srcDir, targetDir) || !HasAnyCredentialIn(srcDir))
        {
            return;
        }

        var srcCrt = Path.Combine(srcDir, CrtName);
        var srcKey = Path.Combine(srcDir, KeyName);
        if (!File.Exists(srcCrt) || !File.Exists(srcKey))
        {
            // 只有证书、只有私钥或只有 uid：残缺旧身份不迁移、不覆盖，也不拿它阻止新安装首次配对
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 旧身份不完整，跳过迁移（原文件保留在 {srcDir}）{Environment.NewLine}");
            return;
        }

        string certPem;
        string keyPem;
        try
        {
            certPem = File.ReadAllText(srcCrt);
            keyPem = File.ReadAllText(srcKey);
        }
        catch (Exception ex)
        {
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 旧身份不可读，跳过迁移 {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
            return;
        }

        if (!IsMatchingKeyPair(certPem, keyPem))
        {
            // 证书/私钥损坏或不匹配：保留原文件；不迁移半坏身份，也不生成新证书覆盖
            AppDataStore.Append("app.log",
                $"{DateTime.Now:HH:mm:ss.fff} creds: 旧证书与私钥不匹配或已损坏，跳过迁移（原文件保留在 {srcDir}）{Environment.NewLine}");
            return;
        }

        var srcUid = Path.Combine(srcDir, UidName);
        string? uid = null;
        if (File.Exists(srcUid))
        {
            try
            {
                var trimmed = File.ReadAllText(srcUid).Trim();
                if (trimmed.Length > 0)
                {
                    uid = trimmed;
                }
            }
            catch (Exception ex)
            {
                // 旧 uid 文件存在却读不出来：不猜、不生成新值，整组不迁移（避免凭空换 uid）
                AppDataStore.Append("app.log",
                    $"{DateTime.Now:HH:mm:ss.fff} creds: 旧 uid 不可读，跳过迁移 {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
                return;
            }
        }

        uid ??= NewUniqueId();
        WriteNewIdentity(Path.Combine(targetDir, CrtName), Path.Combine(targetDir, KeyName), certPem, keyPem, uid);

        AppDataStore.Append("app.log",
            $"{DateTime.Now:HH:mm:ss.fff} creds: 已从 exe 目录迁移 {CrtName},{KeyName},{UidName} → {targetDir}{Environment.NewLine}");
    }

    /// <summary>
    /// 把一整套新身份（证书、私钥、uid）成组安全写入。
    /// 仅当目标目录还没有证书和私钥时允许；已有证书或私钥一律拒绝（不覆盖残缺/损坏/已有身份）。
    /// 只有孤立 uid（旧安装包只带 uniqueid.txt、没有证书私钥）时，它随新证书一起换成配套的新 uid；
    /// 若写入失败则回滚本次改名的文件并还原旧 uid 内容。
    /// 先把三个临时文件都写完并刷盘，再按 私钥 → uid → 证书 的顺序原子改名（证书最后出现 = 完整身份才可见）。
    /// 任一环节失败抛出异常，由调用方记录/提示。
    /// </summary>
    internal static void WriteNewIdentity(string certPath, string keyPath, string certPem, string keyPem, string uid)
    {
        var fullCert = Path.GetFullPath(certPath);
        var fullKey = Path.GetFullPath(keyPath);
        var dir = Path.GetDirectoryName(fullCert);
        var keyDir = Path.GetDirectoryName(fullKey);
        if (string.IsNullOrEmpty(dir) || !SameDirectory(dir, keyDir ?? string.Empty))
        {
            throw new InvalidOperationException("客户端证书与私钥必须位于同一目录");
        }

        uid = (uid ?? string.Empty).Trim();
        if (uid.Length == 0 || string.IsNullOrWhiteSpace(certPem) || string.IsNullOrWhiteSpace(keyPem))
        {
            throw new InvalidOperationException("客户端身份内容不完整");
        }

        var uidPath = Path.Combine(dir, UidName);
        lock (Gate)
        {
            // 主目录不可用或已验证的完整旧身份迁移失败：本次进程内不允许再生成新身份（不回退 exe）
            if (_newIdentityBlocked && SameDirectory(dir, PrimaryCredsDir))
            {
                throw new InvalidOperationException("主目录不可用或旧身份迁移失败，已阻止生成新的客户端身份");
            }

            if (File.Exists(fullCert) || File.Exists(fullKey))
            {
                throw new InvalidOperationException("目标目录已有客户端证书或私钥，拒绝覆盖");
            }

            // 孤立 uid（只有 uniqueid.txt、没有证书/私钥）可被新证书的新 uid 替换；先记住原内容用于失败回滚。
            string? oldUid = null;
            if (File.Exists(uidPath))
            {
                try
                {
                    oldUid = File.ReadAllText(uidPath);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("残留的 uniqueid.txt 不可读，拒绝覆盖", ex);
                }
            }

            var targets = new[] { fullKey, uidPath, fullCert };
            var contents = new[] { keyPem, uid, certPem };
            var temps = new string[targets.Length];
            var moved = new List<string>();
            try
            {
                Directory.CreateDirectory(dir);

                for (var i = 0; i < targets.Length; i++)
                {
                    if (File.Exists(fullCert) || File.Exists(fullKey))
                    {
                        throw new InvalidOperationException("目标目录已有客户端证书或私钥，拒绝覆盖");
                    }

                    var tmp = Path.Combine(dir, $".{Path.GetFileName(targets[i])}.{Guid.NewGuid():N}.tmp");
                    temps[i] = tmp;
                    WriteAllBytesDurable(tmp, Encoding.UTF8.GetBytes(contents[i]));
                }

                File.Move(temps[0], targets[0], overwrite: false);
                moved.Add(targets[0]);

                // uid 允许替换孤立残留（上面已确认没有证书和私钥）；失败时下面会还原原内容
                File.Move(temps[1], targets[1], overwrite: true);
                moved.Add(targets[1]);

                // 最后移动证书：它一出现，私钥和 uid 都已就位
                File.Move(temps[2], targets[2], overwrite: false);
                moved.Add(targets[2]);
            }
            catch
            {
                for (var i = moved.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        if (string.Equals(moved[i], uidPath, StringComparison.OrdinalIgnoreCase) && oldUid is not null)
                        {
                            RestoreFileContent(uidPath, oldUid);
                        }
                        else
                        {
                            File.Delete(moved[i]);
                        }
                    }
                    catch
                    {
                        // 尽力回滚；回滚失败时残留文件，下次因证书/私钥存在而拒绝覆盖（保留现场）
                    }
                }

                throw;
            }
            finally
            {
                foreach (var tmp in temps)
                {
                    if (string.IsNullOrEmpty(tmp))
                    {
                        continue;
                    }

                    try
                    {
                        if (File.Exists(tmp))
                        {
                            File.Delete(tmp);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private static void RestoreFileContent(string path, string content)
    {
        var dir = Path.GetDirectoryName(path) ?? Path.GetTempPath();
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.restore");
        try
        {
            WriteAllBytesDurable(tmp, Encoding.UTF8.GetBytes(content));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }
        }
    }

    private static void WriteAllBytesDurable(string path, byte[] bytes)
    {
        using var stream = new FileStream(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// 只读校验证书与私钥是否匹配：证书的 RSA 公钥参数必须与私钥导出的公钥参数一致。
    /// 解析失败、非 RSA、不匹配都返回 false（不抛异常、不写盘）。
    /// </summary>
    internal static bool IsMatchingKeyPair(string certPem, string keyPem)
    {
        try
        {
            using var cert = X509Certificate2.CreateFromPem(certPem, keyPem);
            using var pub = cert.GetRSAPublicKey();
            if (pub is null)
            {
                return false;
            }

            using var priv = RSA.Create();
            priv.ImportFromPem(keyPem);
            var publicParams = pub.ExportParameters(false);
            var privateParams = priv.ExportParameters(false);
            if (publicParams.Modulus is null || publicParams.Exponent is null ||
                privateParams.Modulus is null || privateParams.Exponent is null)
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(publicParams.Modulus, privateParams.Modulus) &&
                   CryptographicOperations.FixedTimeEquals(publicParams.Exponent, privateParams.Exponent);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>目录里是否有完整且证书与私钥匹配的身份（只读）。</summary>
    internal static bool HasValidIdentityIn(string dir)
    {
        try
        {
            var crt = Path.Combine(dir, CrtName);
            var key = Path.Combine(dir, KeyName);
            if (!File.Exists(crt) || !File.Exists(key))
            {
                return false;
            }

            return IsMatchingKeyPair(File.ReadAllText(crt), File.ReadAllText(key));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>生成一个 16 位十六进制设备 ID（和原有格式一致）。</summary>
    internal static string NewUniqueId() => Guid.NewGuid().ToString("N")[..16];

    /// <summary>
    /// 取共享的唯一设备 ID（HostApi / VideoSurface / 配对等所有调用方共用，不再用硬编码兜底）。
    ///   - 已有非空 uid → 原样返回（只 Trim），不校验证书、不改任何文件；
    ///   - 没有可用 uid，且证书+私钥完整匹配 → 生成 16 位 hex（或采用传入的候选值）并原子落盘，之后始终稳定；
    ///   - 无凭据、身份残缺/损坏/不可读或目录不可写 → 不改任何文件，返回本进程内稳定的新 uid，不抛异常。
    /// 这里永远不会修改证书/私钥，也不会覆盖已有的非空 uid。
    /// </summary>
    public static string GetOrCreateUid()
    {
        var dir = Dir;
        return GetOrCreateUidCore(dir, null, identityVerified: false);
    }

    /// <summary>
    /// 供配对流程在已经验证过“证书与私钥匹配”后调用：缺 uid 时优先采用 preferredUid（为空则生成新的）
    /// 并原子落盘；磁盘上已有非空 uid 时永远以磁盘为准。与 <see cref="GetOrCreateUid"/> 共用同一套稳定性规则。
    /// </summary>
    internal static string GetOrCreateUidForVerifiedIdentity(string dir, string? preferredUid) =>
        GetOrCreateUidCore(dir, preferredUid, identityVerified: true);

    private static string GetOrCreateUidCore(string dir, string? preferredUid, bool identityVerified)
    {
        var path = Path.Combine(dir, UidName);
        var key = NormalizeDirKey(dir);

        lock (Gate)
        {
            if (TryReadNonBlankUid(path, out var existing))
            {
                PendingUids.Remove(key);
                return existing;
            }

            if (!PendingUids.TryGetValue(key, out var pending) || string.IsNullOrEmpty(pending))
            {
                var preferred = preferredUid?.Trim();
                pending = string.IsNullOrEmpty(preferred) ? NewUniqueId() : preferred!;
                PendingUids[key] = pending;
            }

            // 只有证书与私钥完整且匹配（或调用方刚刚验证过）才允许把 uid 落盘；否则绝不触碰原文件
            if (!identityVerified && !HasValidIdentityIn(dir))
            {
                return pending;
            }

            try
            {
                if (TryPersistUid(dir, path, pending, out var winner))
                {
                    if (TryReadNonBlankUid(path, out var persisted) && string.Equals(persisted, winner, StringComparison.Ordinal))
                    {
                        PendingUids.Remove(key);
                    }
                    else
                    {
                        PendingUids[key] = winner;
                    }

                    return winner;
                }
            }
            catch
            {
                // 落盘失败不影响本次使用：内存里的 uid 本进程内保持稳定
            }

            return pending;
        }
    }

    private static bool TryReadNonBlankUid(string path, out string uid)
    {
        uid = string.Empty;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var value = File.ReadAllText(path).Trim();
            if (value.Length == 0)
            {
                return false;
            }

            uid = value;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 原子落盘 uid：先写临时文件；目标已有非空 uid 就沿用它的值（winner），
    /// 目标缺失或只是空白文件才改名过去。目标存在但不可读/不可写时不覆盖，返回 false。
    /// </summary>
    private static bool TryPersistUid(string dir, string path, string candidate, out string winner)
    {
        winner = candidate;
        var tmp = Path.Combine(dir, $".{UidName}.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(dir);
            WriteAllBytesDurable(tmp, Encoding.UTF8.GetBytes(candidate));

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (File.Exists(path))
                {
                    string current;
                    try
                    {
                        current = File.ReadAllText(path).Trim();
                    }
                    catch
                    {
                        return false;
                    }

                    if (current.Length > 0)
                    {
                        winner = current;
                        return true;
                    }

                    try
                    {
                        File.Move(tmp, path, overwrite: true);
                        return true;
                    }
                    catch (IOException)
                    {
                        // 可能刚被其他调用方写入或占用，重读一次再决定
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        return false;
                    }
                }

                try
                {
                    File.Move(tmp, path, overwrite: false);
                    return true;
                }
                catch (IOException) when (File.Exists(path))
                {
                    // 竞态：目标刚出现，下一轮重读（非空就沿用，空白才替换）
                }
            }

            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                {
                    File.Delete(tmp);
                }
            }
            catch
            {
            }
        }
    }

    private static string NormalizeDirKey(string dir)
    {
        try
        {
            return Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return dir;
        }
    }

    private static bool SameDirectory(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        try
        {
            return string.Equals(NormalizeDirKey(a), NormalizeDirKey(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
