
## 2026-12-14 一轮排查（1.1.79.4 ~ 1.1.79.15）

### 1.1.79.4/5 —— 升级后连不上：证书身份目录（已修）

- 现象：安装 release 1.1.78.1 后连接主机报 `load client certificate: error:80000002 system library::No such file or directory`。
- 根因两处：
  1. `CredStore.MigrateFromExeDir` 里 `var srcDir = CredStore.Dir;` 在 getter 内递归，`_dir` 尚未赋值 → 取到的是目标目录本身 → 判定"同一目录"直接 return，**迁移从未执行**；
  2. catch 回退同样写 `dir = CredStore.Dir;`（getter 内自引用，理论上会无限递归）。
- 修法：`ResolveDir()` 改为"哪里有身份用哪里"——新位置有 crt+key 用新位置；否则 exe 目录有旧身份直接用（不依赖复制）；都没有才新建主目录。`App.OnLaunched` 里加 `CredStore.EnsureMigrated()`。
- 诊断：新增 `src/Net/CredDiag.cs`，启动时输出 `creds-diag: user/admin/il/primaryWrite/exeWrite`。实测发现 DSH 启动的进程是 **Low 完整性**，写 `%LOCALAPPDATA%` 会被 MIC 拒绝（`UnauthorizedAccessException`）；用户双击（Medium）可写。

### 1.1.79.6 —— 串流闪退（EntryPointNotFoundException）

- 现象：打开串流立即崩，事件日志 `0xc000027b`（XAML），`startup-error.txt` 写 `Unable to find an entry point named ML_SetHdrOutput in DLL mlrender.dll`。
- 根因：安装包里的 `mlrender.dll` 是 **11-27 的旧构建（336KB）**，缺 HDR 导出；而 `build-native.bat` 因为缺 **PyroWave 依赖**一直失败（`ERROR: PyroWave source tree not found: ...\\deps\\pyrowave`），旧 dll 残留被当成"编译成功"。
- 修法：从 release tag `pyrowave-deps-v1` 下载 `pyrowave-deps.zip`（4.4MB），解压到 `deps/pyrowave`，重编得到 **1118KB 且含 ML_SetHdrOutput** 的新 dll。
- 教训：`build-native.bat` 失败时会保留旧 dll，构建脚本输出必须完整看，不能只 grep "OK"。

### 1.1.79.7/11/12 —— 渲染帧率：UI 线程泵上限

- 现象：2560x1440@100 串流，浮窗 fps 80 多，render-fps 只有 75~86。
- 测量：`dec=0.9ms`、`render=0.2ms`、`loss=0%`、`queue=0` → 客户端不是瓶颈，是"泵"不够。
- 修法：
  - 1.1.79.7：渲染兜底定时器 15ms → 8ms（15ms≈66fps 上限）；
  - 1.1.79.11：新增 native 渲染线程 `ML_SetRenderThread(enable, fps)`，按 fps 调 `ML_Frame()`；C# `VideoSurface.Render()` 在启用时不再自驱（避免双泵）；
  - 1.1.79.12：`perf:` 日志补 `fps/loss/kbps`（`g_perfFps` 来自 `ML_Stats` 的解码帧增量，即"解码帧率"）。
- 结果：render-fps 从 75~86 → 86~90（100 请求时），并证明进一步受限于主机的发包量。

### 1.1.79.8 —— 重连恢复后绿幕

- 现象：断线重连恢复后画面全绿（HEVC），退出串流重进正常。
- 根因：`ML_SetHdrOutput` 重建交换链后新 back buffer 内容未定义（常见"绿"），而重连后主机迟迟不发 IDR（日志反复 `Waiting for IDR frame`），于是长时间显示未定义内容。
- 修法：交换链重建后立即清黑 + Present；C# 重连恢复时 `StartIdrRecovery()` 每 2 秒请求一次 IDR（最多 4 次），已有帧（fps>1）即停，耗尽则提示"重连后未收到画面"。

### 1.1.79.13/14/15 —— 帧率设置与"跑不满"（结论在主机侧）

- 1.1.79.13：解除客户端帧率上限（240 → 500），下拉补 165/180/240/360。
- 1.1.79.14：曾给"向主机请求的 fps"加 1.15 倍余量 —— **已按用户要求撤销**。
- 1.1.79.15：恢复"设置值 = 请求值"，`sc.fps = fps`、`/launch?mode=WxHxFPS` 同值，不留余量、不做映射。

#### 帧率排查数据（客户端 2560x1440，主机 RTX 5060 Laptop / NVENC）

| 设置/请求 | 实际 | 说明 |
|---|---|---|
| 100 | 74 | |
| 144 | 110 | |
| 165（PyroWave） | 136 | PyroWave 帧内编码，码率 483Mbps |
| 165（HEVC） | 120 | |
| 240 | 180 | |
| 480 | 260 | 超过编码能力（用户允许） |

#### 主机侧证据（\\\\10.112.32.221\\Sunshine\\config\\sunshine.log）

```
Client framerate: 165 fps (165/1)
Minimum frame time set to 12.1212ms, based on client-requested target framerate 165.
```

- `12.1212ms` = 165fps 帧间隔（6.06ms）的 **2 倍**；
- 240 请求时日志是 `Minimum frame time set to 8.33333ms`（= 4.17×2）；
- 即主机把"最小帧间隔"按请求帧间隔的 2 倍设置，实际帧率被这条节流压住；
- 另有 `NvEnc: frame budget guard clamped preset P4 -> P1 (2560x1440@240fps, budget 2.71ms, P4 est 3.69ms)`，日志提示可 `Disable nvenc_frame_budget_guard`；
- 曾怀疑双客户端共享编码器（日志出现 `Requested frame rate [60fps]` 与 `[480fps]` 并存），但 165 那次是 `[active sessions: 1]`，排除。

#### 结论

- 客户端侧已闭环：`loss=0%`、`dec≈1ms`、`render=0.2ms`、`render-fps ≈ 解码 fps`，收到的每一帧都画了；
- "设置多少跑不到多少"发生在**主机的帧生成节流**（min frame time = 2×帧间隔）与编码器预设（frame budget guard），客户端无法通过请求参数修正；
- 主机侧待查：`min_fps_factor`（是否被设成 2）、`nvenc_frame_budget_guard`、`dd_refresh_rate_option`；
- qiin2333/moonlight-qt（Moonlight V+ for PC）的 launch 参数与我们的写法一致（`mode=WxHxFPS` 原样传 fps），其"超高刷新率"只解锁到 144/165，因此不会遇到 240/480 档位的错位；
- 参考实现：`RemoteStreamConfig`（`remoteFps`/`remoteResolution`）由 V+ 与 foundation-sunshine 扩展支持，作用是把"主机运行值"与"客户端渲染值"分开——**本项目按用户要求不采用该分离方案**。

#### 未推送

- 本地提交 1.1.79.4 ~ 1.1.79.15 均未推送（`github.com:443` 时通时断，`api.github.com` 可用）；
- 推送时先直连，失败再起 FlClash（`C:\\Program Files\\FlClash\\FlClash.exe`），端口 7890 起来后重试。
