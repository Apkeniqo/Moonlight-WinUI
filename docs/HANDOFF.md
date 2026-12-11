# HANDOFF —— 交接说明

> 读者对象：接手的开发者（人或 AI）。这份文件只记**现在仍然有效**的信息：
> 当前状态、代码在哪、为什么这么写、别再踩的坑、接下来做什么。
> 逐日的过程记录见 [PROGRESS.md](PROGRESS.md) 与 `git log`；构建/使用入门见 [README.md](README.md)。

**当前版本：`1.1.76.5`**（`VERSION` 文件是唯一来源；已发布 Release：`v1.1.75`，1.1.76.x 未发版）

---

## 0. 一句话现状

Windows 上能用的 Moonlight 客户端：WinUI 3 界面 + 独立 Win32 串流窗口，复用 `moonlight-common-c`
（AlkaidLab Sunshine 分支），因此支持动态分辨率、剪贴板同步、主机显示缩放等扩展能力。
配对 → 选应用 → 串流 → 控制面板调参 的主链路已经跑通，剩下的都是增强项（§6）。

| 环节 | 状态 |
|---|---|
| WinUI 3 外壳（材质 / 导航 / 原生标题栏 / 卡片） | ✅ |
| 配对（`/pair` 五阶段，PIN） | ✅ |
| 主机列表 / 在线探测 / 应用列表与封面 | ✅ 多地址（换 IP / 新域名后任一可达即可连，1.1.74） |
| 独立 Win32 串流窗口（标题栏、全屏、比例适配、材质） | ✅ |
| D3D11VA 解码 + NV12/P010 上屏（H.264 / HEVC / AV1） | ✅ |
| HDR10 / HLG 串流（10-bit 交换链 + BT.2020/PQ） | ✅ 已解决全屏/切换时的白闪（1.1.73，见 §10.3） |
| 主机证书 pinning / 非标准端口 / 多主机按地址+端口 | ✅ |
| 降级提示（硬解回退、PyroWave 回退、HDR 降级） | ✅ |
| Opus → WASAPI 音频 | ✅ |
| 键鼠 / 指针锁定 / 多点触控 | ✅ 双路径（`WM_TOUCH` + `WM_POINTER*`），已实测通过 |
| 控制面板（分辨率 / 码率 / 全屏 / 主机缩放） | ✅ |
| 性能浮窗（位置 / 透明度 / 前台置顶） | ✅ |
| 剪贴板（文本 + 图片） | ✅ |
| 主机显示缩放（DPI，`/display-scale`） | ✅ |
| 断线自动重连（3 次后退出并提示） | ✅ |
| 手柄 / mDNS | ❌ 未做，见 §6 |

---

## 1. 环境与构建

```
Windows 10 1809+ / Windows 11，x64
Visual Studio 2022+（.NET 桌面开发 + 使用 C++ 的桌面开发 + Windows App SDK）
.NET 8 SDK
```

三步构建（**顺序不能反**）：

```bat
cd native
build-mlc.bat        :: 1) moonlight-common-c + enet → native/mlc-build/*.lib
build-native.bat     :: 2) mlrender.dll
build-pairtls.bat    :: 3) pairtls.dll
cd ..
build.bat            :: 4) WinUI 主程序（内部用 -restore + VS 的 MSBuild）
```

硬性约束：**主程序必须用 Visual Studio 自带的 MSBuild**。
`dotnet build` 会报 `MSB4062`（PriGen 任务 `Microsoft.Build.Packaging.Pri.Tasks.dll` 只在 VS 里）。

运行时依赖（**除配对证书外都已入库**）：

| 路径 | 说明 |
|---|---|
| `native/redist/x64/*.dll` | FFmpeg / opus / OpenSSL 运行库 |
| `SDL2.dll` + `SDL3.dll` | sdl2-compat **必须成对**，只放 SDL2 会假死 |
| `native/openssl` | 编译 pairtls / mlrender 用的头与导入库 |
| `native/creds/` | **不入库**：客户端证书 + uniqueid（配对身份） |
| `test-1080p60.mp4` | 可选：`ML_AUTOSTART=demo` 演示模式片源 |

`native/creds/` 缺失时仍能编译运行，但连不上任何主机 —— 需要在应用内对主机完成一次配对生成。

---

## 2. 代码地图

### C#（UI 与胶水层）

源码在 `src/` 下按职责分目录（命名空间仍是 `MoonlightWinUI`，所以搬文件不影响 XAML 的 `local:` 引用）：
`Windows/` 窗口与页面、`Net/` 主机 HTTP / 配对 / TLS / WOL、`Streaming/` 串流封装与设置、
`Ui/` 卡片与布局面板、`Interop/` Win32 输入与子类化；入口 `App.xaml(.cs)` 留在项目根。
下表只写文件名，实际路径在对应子目录。

| 文件 | 职责 |
|---|---|
| `App.xaml/.cs` | 应用入口、全局异常兜底 |
| `MainWindow.xaml/.cs` | 主窗口：电脑页、主机详情页（应用卡片）、设置页、配对对话框 |
| `StreamWindow.xaml/.cs` | 串流窗口：承载视频、HUD、控制面板；输入分发；剪贴板/分辨率/重连逻辑 |
| `ControlWindow.cs` | 无边框「传输控制」浮层（分辨率/码率/全屏/主机缩放） |
| `VideoSurface.cs` | 与 native 层的 P/Invoke 封装（创建窗口、推包、鼠标键盘、光标） |
| `HostApi.cs` | 主机 HTTP 接口（`/applist`、`/serverinfo`、`/display-scale*`、剪贴板 blob） |
| `HostStore.cs` | `hosts.json` 持久化；同一台电脑的主地址 + 备选地址（`AltAddresses`）、证书指纹（按主地址或任一别名都能查到） |
| `Pairing.cs` | 配对协议五阶段 |
| `NativeTls.cs` | `pairtls.dll` 封装（带客户端证书的 GET / POST） |
| `StreamSettings.cs` | 设置模型 + `Saved` 事件（材质/行数/码率/剪贴板开关等） |
| `ScreenInfo.cs` | 主屏**物理**分辨率（`EnumDisplaySettings`，与 DPI 缩放无关） |
| `FluentCard.cs` | 卡片磁贴动画（slot 预留悬停放大的空间） |
| `AdaptiveWrapPanel.cs` / `HorizontalGridPanel.cs` | 自适应换行 / 两行横向排列面板 |
| `NativeMouse.cs` / `NativeKeyboardHook.cs` | 指针锁定、全局键盘钩子（Win 键拦截） |
| `WakeOnLan.cs` | 局域网唤醒 |

### native（C++ / Win32）

| 文件 | 职责 |
|---|---|
| `mlrender.cpp` | D3D11 解码 + NV12 上屏 + 子窗口与输入（`ML_HostChildWin32`、`HostWndProc`） |
| `mlsession.cpp` | `moonlight-common-c` 会话封装：`/serverinfo`、`LiStartConnection`、输入/剪贴板/动态参数 |
| `mlaudio.cpp` | Opus 多流解码 → WASAPI |
| `streamwin.cpp` | 串流主窗口：标题栏、全屏、比例适配、材质、控制面板回调 |
| `perfcard.cpp` | 性能浮窗（分层窗口，按前台状态置顶） |
| `hud.cpp` / `panel.cpp` | 旧版 HUD 与原生控制面板 |
| `pairtls.cpp` | OpenSSL 实现的 HTTPS 客户端（配对、剪贴板、显示缩放） |
| `logpath.h` | 日志落点选择：`ML_OpenLogFile` / `ML_LogFilePath`，`%LOCALAPPDATA%\MoonlightForPC` → `%TEMP%\MoonlightForPC` → exe 目录（1.1.75 起所有 native 日志都走它） |
| `third_party/moonlight-common-c` | MLC 源码（含 Sunshine 扩展），`build-mlc.bat` 编译 |

---

## 3. 关键设计（为什么这么写）

**双窗口结构**：WinUI 3 没有 `HwndHost`，视频用独立顶层 `WS_OVERLAPPEDWINDOW` 承载
（`streamwin.cpp`），WinUI 只做壳与设置。好处是渲染/输入零拷贝、可直接用 Moonlight 原生管线；
代价是两套窗口要同步材质、全屏、输入焦点。

**材质统一**：`StreamSettings.BackdropKind` 是唯一来源。主窗口用 WinUI 的
`MicaBackdrop/DesktopAcrylicBackdrop`；串流窗口是原生窗口，用 `DWMWA_SYSTEMBACKDROP_TYPE (38)`
设同一档；控制面板订阅 `StreamSettings.Saved` 实时跟随。

**控制面板跟随**：串流窗口在 `WM_MOVE/WM_SIZE` 里回调 C#（`SUI_SetMoveCallback`），
C# 立即重算面板位置。早期用 120ms 轮询，拖动时明显滞后。

**性能浮窗层级**：卡片是独立分层窗口，普通层级会被全屏 `WS_POPUP` 下面。
按 `WM_ACTIVATE` 决定 topmost：串流窗口在前台时置顶，切走恢复普通层级（不挡别的应用）。

**全屏**：`ToggleFullscreen` 里**先**设 `g_fullscreen/adjustingAspect`，**再** `SetWindowPos`。
顺序反了的话窗口收到的第一个 `WM_SIZE` 仍走"按比例缩窗"逻辑，结果画面只占屏幕一部分。

**本机分辨率**：用 `ScreenInfo.PrimaryPixels()`（`EnumDisplaySettings` 的 `dmPelsWidth`）。
不能用 `GetSystemMetrics × RasterizationScale`：进程是 per-monitor v2 DPI-aware，
`GetSystemMetrics` 已经是物理像素，再乘缩放会放大 1.5 倍。

**触摸**：双路径 —— `RegisterTouchWindow(TWF_FINETOUCH)` + `WM_TOUCH`，以及 `WM_POINTER*`（部分 WinUI 3 进程启用 mouse-in-pointer，触摸只发 pointer 消息、`WM_TOUCH` 一次都不来），两条都归一化后走 `LiSendTouchEvent`（每指一个 `pointerId`）。
坐标要判别"屏幕坐标 / 窗口坐标"（实测 `TOUCHINPUT` 给的是屏幕坐标），减去 `ClientToScreen` 原点；
主机支持触摸时吞掉触摸模拟出来的鼠标消息（`GetMessageExtraInfo() & 0xFFFFFF00 == 0xFF515700`），
但**必须先确认 500ms 内真的收到过 `WM_TOUCH`**：否则鼠标被丢、触摸又没发，画面会完全没反应 —— 这时用模拟鼠标消息合成触摸兜底（见 §4 #12）。

**配对身份**：客户端证书 + `creds/uniqueid.txt` 是全局的一份，与主机地址无关。
Sunshine 的 `named_devices` 只记 `cert/uuid/name`，**不绑 IP**。
所以换 IP 不需要重新配对 —— 判据用 **hostname**（`/serverinfo` 明文可取），不要用 `PairStatus`（见 §4）。

**同一台电脑多地址（1.1.74）**：`HostEntry.Address` 是首选地址，`AltAddresses` 存旧 IP / 新域名等。
- 加主机时按 hostname + 端口匹配到已有条目 → **不替换 Address，追加成备选地址**（用户要求：换 IP 不丢原地址）；
- 在线探测、进入主机详情、开串流都按 `AllAddresses`（Address → AltAddresses）依次探测，第一个可达的即用；卡片状态显示实际走的是哪个地址（如 `在线 · 127.0.0.1`）；
- 证书指纹按「主地址或任一备选地址」都能查到（`HostStore.FindByAddress`），串流 pinning 不用改；
- 换 IP 后第一次配对探测：新地址还没有指纹会被 pinning 挡掉 → 误判未配对。
  配对对话框先用明文 `/serverinfo` 取 hostname，找到同端口同名的旧条目，把旧指纹挂成
  `HostStore.SetPinOverride` 临时覆盖再探（配对结束清除）。
- 注意：**hostname 也改了**（或旧条目已被删除）就匹配不到了，仍需重配（见 §5 限制）。

**显示缩放**：走 Sunshine 扩展的三个接口（47984，客户端证书）：
`GET /displays`、`GET /display-scale-options`、`POST /display-scale`（JSON `scale_percent`）。
返回的 `supported_scale_percents` 直接填下拉；`restart_required/effective_immediately` 决定提示文案。

**日志落点（1.1.75 统一）**：C# 统一走 `DiagLog.Write`（内部 `AppDataStore`：
`%LOCALAPPDATA%\MoonlightForPC` → `%TEMP%\MoonlightForPC` → 程序目录，逐级降级、写失败静默）；
native 统一走 `native/logpath.h` 的 `ML_OpenLogFile` / `ML_LogFilePath`，候选顺序相同。
**任何日志都不许直接写 `AppContext.BaseDirectory` / `GetModuleFileNameA` 的目录**：
安装版在 Program Files，普通权限写不进去；更危险的是「写入失败 → 进 catch → catch 里又写同一个文件」
会把异常二次抛出（§4 #30，表现为串流窗口打不开）。
文件名约定：`app.log`（主窗口）、`childdiag.log`（串流窗口）、`decoder.log`（native 会话/解码/菜单/音频/触摸）、
`hud.log`、`pointer-lock.log`、`pairing.log`、`cursor-diag.log`、`crash-*.dmp`。

---

## 4. 踩过的坑（现象 → 原因 → 修法）

| # | 现象 | 原因 | 修法 |
|---|---|---|---|
| 1 | 构建报 `MSB4062` | `dotnet` SDK 缺 PriGen 任务 | 用 VS 的 `MSBuild.exe` |
| 2 | 首次调用 SDL 卡死 | `SDL2.dll` 是 sdl2-compat，内部要 `SDL3.dll` | 两个 DLL 必须同时存在 |
| 3 | 启动即卡死 | `ApplyAppCardRows()` 在 ItemsPanel 未生成时无限重排 | 只在有应用时重试，最多 3 次 |
| 4 | 设置页滚轮**只能滚一次** | 滚轮处理挂在被平移的 `SettingsPage` 上，命中区域跟着移走 | 挂到不移动的 `SettingsViewport` |
| 5 | 设置页滚轮完全没反应 | `Grid` 无 `Background` 不参与命中测试 | `Background="Transparent"` |
| 6 | 设置页滚动反向抽搐 | `ChangeView` 的框架动画被打断 + 框架仍在处理滚轮（`handledEventsToo`） | 放弃 `ScrollViewer`，自绘 `Grid + ScrollBar + TranslateTransform` |
| 7 | 设置页刷新循环（8ms 一次） | `SettingsPage_SizeChanged` → 改 `ScrollBar` → 又触发 `SizeChanged` | 防重入标志 + 只在内容高度真变时刷新 |
| 8 | 应用卡片尺寸反复算不准 | 输入用 `AppScroll.ActualHeight`，而它由 `VerticalAlignment="Center"` 变成内容高度 → 依赖环 | `Stretch` + 面板 DP 注入尺寸 + 四件套防循环 |
| 9 | 切单行闪退 `LayoutCycleException` | 改卡片尺寸在 `SizeChanged` 同一次布局递归里立即再 measure | 改动推到 `DispatcherQueuePriority.Low`，并加 1epx 死区 |
| 4 | 启动偶发崩溃（XAML `E_POINTER`） | 设置加载期间设置 `SelectedIndex` 触发了 `SelectionChanged` | 处理函数加 `_settingsReady` 守卫，材质在加载后延迟应用 |
| 5 | 全屏只见上半屏 / 下面露桌面 | `g_fullscreen` 在 `SetWindowPos` 之后才置位 | 先置位再改窗口样式 |
| 6 | 切「本机分辨率」串流卡死 | 控制面板把 `(0,0)` 直接下发，`LiSendDynamicResolution` 返回 -1 | 先解析成真实像素再发 |
| 7 | 性能栏时有时无 | 卡片是普通层级，串流窗口激活后被压到下面 | `WM_ACTIVATE` 控制 topmost |
| 8 | 控制面板「闪一下就消失」 | 全屏下 `SetForegroundWindow` 常失败，失焦看门狗误关 | 同进程前台容忍 + topmost + 1.2s 宽限 |
| 9 | 控制面板拖动时跟不上 | 120ms 轮询 | native `WM_MOVE/WM_SIZE` 回调 |
| 10 | 触控位置漂移 | `TOUCHINPUT` 给的是屏幕坐标，却按窗口尺寸归一化 | 判别后减去 `ClientToScreen` 原点 |
| 11 | 双指只剩单点 | 用了 `TWF_WANTPALM`（要求手掌拒绝） | 改 `TWF_FINETOUCH` |
| 12 | 单击触发两次 / 触控完全没反应 | 触摸同时产生 `WM_TOUCH` 和模拟鼠标消息；只丢鼠标、不看 `WM_TOUCH` 是否真到过，pointer 路径下会两边都丢 | 过滤带 `0xFF5157xx` 签名的鼠标消息，但仅限 500ms 内收到过 `WM_TOUCH`；否则用鼠标消息合成触摸 |
| 13 | 长按出现两个指示标 | 系统触摸反馈（长按圆环）叠在远程光标上 | `SetWindowFeedbackSetting` 关掉全套触摸反馈 |
| 14 | 150% 缩放下本机分辨率变 3840×2400 | `GetSystemMetrics × RasterizationScale` 重复放大 | `ScreenInfo.PrimaryPixels()` |
| 15 | 最外侧应用卡片悬停被裁 | `FluentCard` 的 slot 等于卡片尺寸，放大 5% 溢出 | slot = 卡片 × 1.05，模板宽度用 `SlotWidth` |
| 16 | 主机换 IP 就要求重新配对 | 添加主机的唯一入口就是配对流程；而且新地址在 hosts.json 里没有证书指纹，pinning 会在探配对状态时直接拒绝（误判"未配对"） | ① 按 hostname + 端口认到已有条目（1.1.74 起**追加为备选地址，不替换**）；② 配对探测前 `AdoptPinnedCertAsync` 用 hostname 找到旧条目、`SetPinOverride` 挂旧指纹再探 |
| 17 | `PairStatus` 判断“未配对”但实际能连 | `PairStatus` 按 uniqueid 判，与证书是否被接受无关；同一台主机同一时刻：证书 HTTPS 返回 1、**明文 HTTP 返回 0** | 判配对只用客户端证书访问 `/applist`，明文 `PairStatus` 不可作判据 |
| 18 | MLC 编译以 `LNK2019` 失败退出 | 自带测试工程 `ControllerHandoffQueueTest.c` 没有 `main` | `build-mlc.bat` 加 `-DBUILD_TESTING=OFF` |
| 19 | 新克隆第一次构建报 `NETSDK1004` | 没有 `project.assets.json` | MSBuild 加 `-restore` |
| 20 | 串流退出后主机仍认为在运行 | 没调 `LiStopConnection` | 退出路径统一 `MS_StopStream` |
| 21 | 改完代码构建却“没生效” | 编辑工具保留原文件时间戳，MSBuild 增量判定无变化 | 改完先 `touch` 目标文件再 build |
| 22 | 应用卡片四角不圆（图直角盖住圆角） | WinUI `Border.CornerRadius` **不裁剪子元素** | 封面用 `ImageBrush` 作 Border 背景（Background 遵守圆角） |
| 23 | 内容比视口多但横向滚不动 | 面板宽度按“视口能放几列”算 → extent 停在视口宽 | 宽度按内容实际所需列数（`ceil(items/rows)`） |
| 24 | 删除电脑后重新配对**永远跳过 PIN** | `MoonlightWinUI.csproj` 把 `native/creds/client.crt` 复制到输出目录 → 每次构建都让旧证书复活 | 删掉复制项和预置证书，证书改由 `Pairing.EnsureClientCertificate` 首次配对时生成 |
| 25 | 配对 stage5 `401 Certificate verification failed` | `pairtls.cpp` 的 SSL_CTX 按「证书路径」缓存，重建同名证书后复用旧上下文 | 缓存键加入证书/私钥的修改时间 |
| 26 | 删除电脑「闪一下又出现」 | `BuildDeviceCards` 内部 `_hosts = HostStore.Load()`，保存失败时从旧文件读回 | 只在构造时 Load 一次，重建卡片用内存数据 |
| 27 | 帧延迟永远 0 / `perf:` 日志不出现 | `PerfStats` 加字段后 C# 没重编，旧 dll 只有 6 个 float，native 写 `out[6]` 写穿托管结构体 → `MS_Perf` 崩（异常被定时器吞） | 改 native 结构体后同时 `touch` C# 源并核对 `MoonlightWinUI.dll` 时间戳 |
| 28 | 改了 native 代码但 dll 不更新 | `build-native.bat` 被 edit 改成 LF 行尾，cmd 解析失败（`'/MD' is not recognized`），`mlsession.cpp` 从未编译 | `.bat` 必须 CRLF；改完 `file` / `cat -A` 确认 |
| 29 | 性能浮窗“改了没反应” | `StartPerfCard` 组装 `lines` 后调 `PerfUpdate(Array.Empty<string>(), true)`，内容被丢弃，原生卡片从未显示 | 删除整条死路径（`perfcard.cpp` + `PERF_*` + 定时器） |
| 30 | 安装版串流报 `Access to the path ...cursor-diag.log is denied`、进不了串流（开发机正常） | `StreamWindow` 构造函数里调试日志直接写 `AppContext.BaseDirectory`（Program Files 普通权限不可写），而且 **catch 分支里又写一次** → 异常从构造函数逃出，被 `OpenStreamWindow` 的 catch 显示成「打开串流窗口失败」 | 日志一律走 `DiagLog.Write` / `AppDataStore`（`%LOCALAPPDATA%` → TEMP → 程序目录）；native 走 `native/logpath.h` 的同序候选；catch 里禁止再写盘。删文件没用——失败的是目录权限 |

---

## 5. 已知问题 / 限制

1. **无手柄支持**：只实现键鼠与触控。
2. **无 mDNS 自动发现**：主机需手动添加；电脑页的「刷新」只做 TCP 端口探测。
3. **HDR 已支持**（HEVC Main10 / P010 上屏、HDR10/HLG）；全屏白闪已于 1.1.73 修复（§10.3）。
4. **换 IP 判定依赖 hostname**：hostname 也改了就匹配不到，仍需重配；
   多地址（1.1.74）只在「hostname 相同 + 端口相同」时合并，端口不同一律当另一台机器（FRP 场景）。
5. **多地址没有清理 UI**：换 IP 后旧地址会一直留在 `AltAddresses`，目前只能手改 `hosts.json` 删除；
   连接取「并行探测里最先应答」的地址，不保证优先局域网（谁先回谁先用）。
6. **串流中断不会切备选地址**：自动重连固定用进入串流时的地址；该地址失效要退出重进（点卡片会重新解析）。
7. **日志位置（1.1.75 起）**：全部写 `%LOCALAPPDATA%\MoonlightForPC`；
   安装目录里 1.1.74 及以前留下的 `decoder.log` / `cursor-diag.log` 不会再更新，可手动删。
8. **卡片悬停倍数与 slot 挂钩**：`FluentCard.HoverScale` 被 `AppEntry.SlotWidth/SlotHeight` 和
   `UpdateAppCardSize`（`ItemWidth = ceil(封面宽×HoverScale)`）共同引用；不要再把槽位尺寸写成卡片尺寸，
   否则悬停放大又会被裁。
9. **演示模式**需要自备 `test-1080p60.mp4`（未入库）。

---

## 6. 待办（按建议优先级）

> 状态基准：v1.1.75（v1.1.73 已发布；1.1.74 / 1.1.75 为本地迭代）

**已完成（v1.1.68 → v1.1.75）**
- HDR 串流（HDR10 / HLG）：10-bit 交换链 + BT.2020/PQ、P010 上屏、SDR→PQ 回退
- 主机证书 pinning（native `pairtls` + C# HTTPS 请求），未 pin 一律拒绝，仅配对阶段放行
- 非标准端口全链路（RTSP / 视频 / 控制 / 音频 / HTTPS-5）
- 多主机按「地址 + 端口」区分
- 进入串流卡死 / 重进黑屏：D3D 设备丢失检测 + 交换链格式与 HDR 标志不同步重建
- PyroWave + HDR 颜色契约（PQ / HLG / BT.2020+SDR），主机不满足时降级 SDR 并提示
- 降级提示系统：`Notify` → `ML_PollNotice` → HUD 胶囊（32 位 alpha、圆角、半透明、16ms 定时器驱动）
- **HDR 全屏/切换白闪**（1.1.73 解决）：固定交换链尺寸 + 强制 DWM 合成 + HLG 不塞 HDR10 元数据，见 §10.3 / §10.6
- **主窗口打开体验**（1.1.72.19–20）：首次显示前定几何并居中 + 94%→100% 展开；卡片/设置控件延后到首帧后
- **「恢复串流」卡死**（1.1.72.21）：不在 `SUI_Create` 的调用栈里同步 ResizeBuffers/Present；`OpenStreamWindow` 加异常保护
- **同一台电脑多地址**（1.1.74）：换 IP / 新增域名不替换原地址，`AltAddresses` 并存，任一可达即可连
- **日志统一**（1.1.75）：C# `DiagLog` + native `logpath.h`，全部落 `%LOCALAPPDATA%\MoonlightForPC`

**P0（体验缺口）**
- 手柄输入（SDL3 或 XInput 热插拔已做基础版，见 §9）
- 主机「换名」（hostname 也变）后的自动重绑 UI（换 IP 已由多地址解决；现在依赖配对对话框里的隐式判定）
- 真机验证 PyroWave + HDR 端到端（需要主机 HDR 链路 + `hdrMode` 生效，1.1.72.1 已带该参数）

**P1（功能对齐）**
- 分辨率热切换的过渡帧（参考 `moonlight-vplus` 的 `ResolutionSwitchController`：请求后等新分辨率首帧，5s 超时再回退重连）
- 串流中断后自动切到同一主机的备选地址（现在重连固定用进入串流时的地址）
- mDNS 主机发现
- 剪贴板互锁提示（当前是静默同步）
- 音频：扬声器切换 / 麦克风（`/mic` 通道 + WASAPI 采集）

**P2（打磨）**
- 多地址清理 UI（右键「移除失效地址」），目前要手改 `hosts.json`
- 关于页 / 应用图标 / 暗色标题栏一致性
- 性能浮窗更多指标（解码耗时、丢帧率、FEC 重传次数）
- PyroWave 主机侧 CPU 编码占用偏高（实测 30% vs HEVC 10%）：需与主机侧确认能否走 GPU 编码；客户端只读日志无法定论
- 设备管理器禁用显卡（系统无 GPU）场景：D3D 设备建不起来 → 需要 WARP 回退才能软解出画面（**用户已决定暂不做**）

**P3（外设扩展）**
- DS5 自适应扳机 / 触觉音频 / 触摸板 / 运动传感器

---

## 7. 发布流程

1. 改代码 → 本地构建验证：**先结束正在运行的 `MoonlightWinUI.exe`**（否则 `mlrender.dll` / 主程序被占用无法覆盖），
   直接编到默认输出目录，**不要**用 `-p:OutDir=` 编到临时目录。
2. 版本号（规则见 `AGENTS.md`）：同一个问题的修复过程中主版本只 +1 一次，期间用子版本推进
   （`1.1.73` → `1.1.73.1` …）；用户确认 OK 后主版本 +1、子号归零。`VERSION` 是唯一来源，csproj 从它读版本。
3. 构建产物直接落在 `bin/x64/Debug/net8.0-windows10.0.19041.0/win-x64/`，从该目录启动确认。
4. 提交 + 推送：

```bash
git add -A
git commit -m "type: 中文摘要"
git push origin main      # 远端 https://github.com/Apkeniqo/Moonlight-WinUI
```

5. **绝不要提交**：`native/creds/`（证书私钥）、`settings.json`、`*.log`。
   `.gitignore` 里已有兜底规则；新增文件类型时先确认是否含主机信息。

6. **CI 发 Release（现在的主路径）**：

```bash
git tag v1.1.75
git push origin v1.1.75     # 推送 tag 触发 .github/workflows/build.yml
```

   - CI 顺序：`build-mlc.bat` → `build-native.bat` → `tools/package-release.ps1` → 上传 artifact →
     `softprops/action-gh-release` 直接发正式 Release；
   - 同一天发布的旧 Release 会被 workflow 最后一步自动标成 Pre-release（跨天的不动）；
   - **CI 的 Release 正文是固定模板**，发完要用 API 把正文补成本次修复项
     （`PATCH /repos/Apkeniqo/Moonlight-WinUI/releases/{id}`，token 用 git 已保存的凭据，
     `GET /releases/tags/{tag}` 拿 id；`/releases/tags/{tag}` 只能 GET，PATCH 必须用 id）；
   - 网络：先直连，失败再走本机代理 `127.0.0.1:7890`（FlClash），`git -c http.proxy= …` 是强制直连。

---

## 8. 外部依赖与参考

| 项目 | 用途 |
|---|---|
| [moonlight-common-c](https://github.com/moonlight-stream/moonlight-common-c) | 会话协议（本项目用 AlkaidLab 扩展分支） |
| [Sunshine](https://github.com/LizardByte/Sunshine) | 主机端；扩展接口需要 AlkaidLab 分支 |
| [moonlight-qt](https://github.com/moonlight-stream/moonlight-qt) | 参考实现（输入分发、渲染器结构） |
| [moonlight-vplus](https://github.com/qiin2333/moonlight-vplus) | 扩展协议与触摸/分辨率切换的参考（Android） |

协议扩展速查：`0x5506` 动态参数（分辨率/码率/HDR 白点）、`0x5507` 分辨率通知、
`0x5508` 剪贴板（`kind` 1 文本 / 2 PNG / 3 blob 引用）；
HTTP 侧 `/displays`、`/display-scale-options`、`POST /display-scale`、`/api/v1/clipboard/blob`。

---

## 9. 近期变更（摘要）

| 版本 | 内容 |
|---|---|
| 1.1.75 | 修「安装版串流报 Access to the path ...cursor-diag.log is denied、进不了串流」：调试日志不再直接写 `AppContext.BaseDirectory`，全部走 `DiagLog`（`%LOCALAPPDATA%` → TEMP → 程序目录）；`ProtectedCursor` 试验的 catch 里不再二次写盘。**native 侧一并统一**：新增 `native/logpath.h`（`ML_OpenLogFile` / `ML_LogFilePath`），`decoder.log`（mlrender/mlsession/streamwin/mlaudio/perfcard）、`hud.log`、crash dump 全部落到 `%LOCALAPPDATA%\MoonlightForPC`，写失败静默降级 |
| 1.1.74 | 同一台电脑多地址：换 IP/新增域名不再替换原地址，`HostEntry.AltAddresses` 并存；在线状态与连接都按 Address → AltAddresses 探测，任一可达即可连；配对探测前用 hostname 沿用旧证书指纹（修「换 IP 后要求重新配对」） |
| 1.1.73 | HDR 闪白收口 + 主窗口打开体验：固定交换链 / 强制合成 / 不塞 HDR10 元数据；窗口显示前定几何 + 94%→100% 展开；「恢复串流」卡死防御；崩溃日志改写到 `%LOCALAPPDATA%` |
| 1.1.72.21 | 「点恢复串流卡死闪退」防御：`ML_SetFixedSwapSize` 不再在 `SUI_Create` 调用栈里同步 ResizeBuffers/Present（窗口刚建、设备刚初始化时同步 GPU 调用会卡住 UI 线程）；`ML_Init` 用交换链实际尺寸；composed lock 只在串流窗口存在时创建；`OpenStreamWindow` 加异常保护 + 日志；C# 崩溃日志改写 `%LOCALAPPDATA%\MoonlightForPC\startup-error.txt` |
| 1.1.72.20 | 修「打开先闪一个比主窗口大的黑窗」：只调 `AppWindow.MoveAndResize` 时首次 `ShowWindow` 仍用 WinUI 缓存的默认矩形；Activate 前用 Win32 `SetWindowPos` 压 HWND（`PrepareBeforeShow`） |
| 1.1.72.19 | 主窗口打开：尺寸/位置在首次显示前就定好（居中）+ 94%→100% 展开动画；卡片/设置控件延后到首帧后，splash 不再"黑窗几百毫秒" |
| 1.1.72.16–18 | HDR 闪白（详见 §10.6）：HDR 固定交换链 + 强制 DWM 合成 + HLG 不塞 HDR10 元数据 + MakeWindowAssociation |
| 1.1.58 | 分辨率“改了不生效”：设置页下拉索引错位 + 动态切换后验证首帧 |
| 1.1.57 | 单实例：重复启动激活已有窗口（互斥量 + 命名管道） |
| 1.1.56 | 配对状态检测：已配对主机不再被要求重新配对（证书验真取代明文 PairStatus） |
| 1.1.55 | 应用卡片定稿：封面 ImageBrush（圆角正确）+ 铺满、列距 12 / 行距 ×1.2、标题区 30、单行卡片 60% 高 |
| 1.1.54.1 | 应用卡片布局结构性重做（见下节 1.1.52–1.1.54） |
| 1.1.54.x | 双行卡片：行距 = 列距 × 1.5；卡片尺寸失准/裁切/LayoutCycle 修复 |
| 1.1.53 | 电脑卡片上边距 56 → 20 |
| 1.1.52 | 设置页自绘平滑滚动（见下节） |
| 1.1.55 | 安装器静默安装沿用注册表里的已安装路径 |
| 1.0.50 | 换 IP 判定改用本地 hostname（`PairStatus` 不可靠） |
| 1.0.49 | 换 IP 不再强制重新配对（首版，判据有误） |
| 1.0.48 | 应用卡片悬停放大不再被裁切 |
| 1.0.47 | 本机分辨率不再被 DPI 重复放大 |
| 1.0.46 | 接入主机显示缩放（DPI 三个接口） |
| 1.0.45 | 多点触控、触摸反馈关闭、单双击去重 |
| 1.0.44–1.0.31 | 断线重连、性能浮窗层级、控制面板跟随、刷新按钮等 |

### 1.1.75 —— 日志统一 + 安装版串流打不开（本地迭代）

- **现象**：M9RGVD3（装在 `C:\Program Files\Moonlight For PC`）点串流就报
  「打开串流窗口失败：Access to the path ...cursor-diag.log is denied」，进不了串流；开发机（`bin/` 目录）正常；
  删掉该日志文件后照样报。
- **根因**：`StreamWindow` 构造函数里 2026-11-20 加的 `ProtectedCursor` 试验代码，三处直接
  `File.AppendAllText(AppContext.BaseDirectory\cursor-diag.log)`。Program Files 普通权限不可写 →
  第一处抛 `UnauthorizedAccessException` → 进 catch → **catch 里又写同一个文件** → 二次抛出、
  从构造函数逃出，被 `OpenStreamWindow` 的 catch 显示成提示。文件曾经存在是因为某次以管理员身份跑过。
- **修法**：C# 全改 `DiagLog.Write`（`AppDataStore` 三级降级，不抛）；native 新增
  [`native/logpath.h`](../native/logpath.h)（`ML_OpenLogFile` / `ML_LogFilePath`），
  `decoder.log`（mlrender / mlsession / streamwin / mlaudio / perfcard）、`hud.log`、crash dump 全部改落
  `%LOCALAPPDATA%\MoonlightForPC`；**catch 分支里禁止再写盘**。
- **验证**：本地跑一次真实串流，`decoder.log` 只出现在 `%LOCALAPPDATA%\MoonlightForPC`，exe 目录不再生成。

### 1.1.74 —— 同一台电脑多地址（本地迭代）

- **需求**（用户原话）：换 IP 后不直接替换原来的 IP / 域名，而是添加到列表，其中任何一个地址可用时都能连。
- **实现**：
  - `HostEntry.AltAddresses` 存备选地址；`AddOrUpdate` 按 hostname + 端口认到同一台时**追加别名，不替换 `Address`**；
  - `HostStore.FindByAddress` 让主地址 / 任一别名都能取到同一台的证书指纹；
  - `ProbeHostEntryAsync` 并行探测所有地址、谁先应答用谁；卡片状态显示实际地址（`在线 · 127.0.0.1`）；
  - `ShowHostPageAsync` 用可达地址进详情 / 开串流；
  - 换 IP 第一次配对探测会被 pinning 挡掉（误判未配对）→ 新增 `AdoptPinnedCertAsync`：明文 `/serverinfo`
    取 hostname，找同端口同名旧条目，用 `HostStore.SetPinOverride` 挂旧指纹再探，配对结束清除。
- **验证**：把主地址改成不可达的 `10.255.255.1`、备选 `127.0.0.1`，卡片显示「在线 · 127.0.0.1」。
- **限制**：没有清理失效地址的 UI；hostname 也改了就匹配不到（仍要重配）；串流中不切备选地址（§5）。

### 1.1.73 —— HDR 闪白收口 / 主窗口打开 / 恢复串流防御（已发布）

- **HDR 闪白**：详见 §10.3（结论）与 §10.6（四条规避）。
- **主窗口打开**：
  - 窗口尺寸/位置从 `RootGrid.Loaded` 提前到构造函数（`AppWindow` + Win32 `SetWindowPos` 双写，`PrepareBeforeShow`），
    修「先闪一个比主窗口大的黑窗」——只调 `AppWindow.MoveAndResize` 时首次 `ShowWindow` 仍用 WinUI 缓存的默认矩形；
  - Loaded 后做 94%→100% 展开（200ms ease-out），卡片 / 设置控件延后到首帧之后的低优先级队列；
- **「恢复串流」卡死**：`ML_SetFixedSwapSize` 原先在 `SUI_Create` 调用栈里同步 `ResizeBuffers`/`Present`
  （窗口刚建、D3D 刚初始化）会卡 UI 线程；改为只登记、下一帧由 `ML_Frame` 执行；`ML_Init` 改用交换链实际尺寸；
  composed lock 只在串流窗口存在时创建；`OpenStreamWindow` 全程 try/catch + 日志。

### 1.1.52 —— 设置页自绘平滑滚动（已定稿）

**需求**：滚轮要跟手、连续、有惯性，同时不能破坏点击和滚动条。

**为什么不能用 `ScrollViewer`**：框架内部是 `ScrollPresenter` 在滚轮，且它以
`handledEventsToo` 订阅 —— 在内容元素上 `e.Handled = true` **拦不住**。结果是框架按行滚一次、
我们逐帧 `ChangeView` 又滚一次，方向/距离不一致 → **反向抽搐**。
改成 `VerticalScrollMode="Disabled"` 让框架不动也不行：此时 `ChangeView` 失效，
只能用 Composition `Translation`，而 `Translation` **不参与命中测试**（设置项点不到）。

**最终结构**（`MainWindow.xaml` + `MainWindow.xaml.cs`）：

```
SettingsHost(Grid)
├─ SettingsViewport(Grid, Background=Transparent, PointerWheelChanged=…)
│   └─ SettingsPage(StackPanel, RenderTransform=TranslateTransform)
└─ SettingsScrollBar(ScrollBar, ValueChanged=…)
```

- 唯一状态：`_settingsTarget` ↔ `ScrollBar.Value` ↔ `Translate.Y`；
- 滚轮只改目标值；动画用 `Storyboard + DoubleAnimation`（CubicEase EaseOut，160–300ms），
  内容平移和滚动条**同一个 Storyboard 两条动画**，避免滚动条滞后；
- 停滚 45ms 后按最后速度追加惯性（最多 320px）；
- `RefreshSettingsScrollRange()` 有防重入标志：它会改 `ScrollBar.Maximum/Visibility`，
  否则又会触发 `SizeChanged` 形成刷新循环（曾导致每 8ms 一次 `apply offset`）。

**踩的坑**：
1. 滚轮处理挂在 `SettingsPage` 上 → 它是被 `TranslateTransform` 平移的元素，滚动后命中区域跟着移走，
   指针位置不再属于它 → **只能滚一次**。必须挂在不移动的 `SettingsViewport`。
2. `SettingsViewport` 是 `Grid` 且无 `Background` → **不参与命中测试**，滚轮收不到。
   必须 `Background="Transparent"`。

### 1.1.68 —— 性能浮窗加帧延迟 + 删除闲置的原生性能卡片

**帧延迟（端到端）**：
- 原来只在 `ML_Frame` 的 `decoded == true` 分支统计单帧耗时，但 **PyroWave 不走 FFmpeg 解码循环**（帧由 `DrSubmitPyrowave` 独立解码、`ML_PushYuvFrame` 上屏），那个变量永远不更新 → 显示 0
- 改成 `PresentFrame()` 内部计时上屏耗时（`lastPresentMs`），`MS_Perf` 的 `out[6]` = **主机编码 + 网络单程 + 客户端解码 + 上屏**
- `PerfStats` 加 `FrameLatencyMs`（第 7 个 float）；HUD 与 WinUI 浮窗都显示
- `MS_Perf` 保留每 30 秒一行 `perf: enc= net= dec= render= e2e=` 日志，便于定位是哪一段异常

**删除原生性能卡片**：
- `perfcard.cpp`（约 700 行）+ `PERF_*` 导出 + `StartPerfCard` 的 250ms 定时器全部删除，`build-native.bat` 编译列表同步
- 它实际上从未显示过内容：`PerfUpdate(Array.Empty<string>(), true)` 一直传空数组，前面组装好的 `lines` 直接丢弃
- 性能显示只剩两处：WinUI `PerfOverlay`（`_useChildVideo` 时隐藏）和 HUD（`SetHudText`）

**两个耗时很久的坑**：
1. **改了 C# 结构体但没重编 C#**：`PerfStats` 从 6 个 float 变成 7 个，旧 `MoonlightWinUI.dll` 还是 6 个 → native 写 `out[6]` 写穿托管结构体 → `MS_Perf` 崩溃（异常被定时器吞掉）→ 既没有日志、帧延迟也永远不动。**改 native 侧结构体/接口后，必须同时 `touch` 对应 C# 源并核对 dll 时间戳**
2. **`build-native.bat` 被 edit 改成了 LF 行尾**：cmd 解析批处理时接连报 `'ders+libs' is not recognized`、`'/MD' is not recognized`，`mlsession.cpp` 根本没被编译（obj 停在几小时前），dll 一直是旧的。**`.bat` 必须保持 CRLF**，改完用 `file` 或 `cat -A` 确认

### 1.1.67 —— 构建链补 pairtls + PyroWave 默认走 GPU

- **`build-native.bat` 末尾调用 `build-pairtls.bat`**：CI 之前只编主 dll，安装包里缺 `pairtls.dll`，配对走到 stage5 直接报「pairtls.dll 缺失」
- **PyroWave GPU 默认启用**：`ML_PYROWAVE_GPU` 语义反转（缺省=GPU，`=0` 才强制 CPU），任一步失败仍自动回退 CPU readback
- **构建依赖收进项目 `deps/`**：`D:\Projects\_pyrowave` → `deps/pyrowave`，`_granite_cache` → `deps/granite-cache`，`.gitignore` 忽略；`build-native.bat` 默认 `PYROWAVE_ROOT=..\deps\pyrowave`，CI 解压到 `$GITHUB_WORKSPACE\deps\pyrowave`
- **csproj 排除 `deps/**`**：Granite 的 SPIR-V 头里带 `.cs` 生成文件，会被 SDK 默认 `**/*.cs` 通配扫进来编译（报「Spv 命名空间已包含 Specification 定义」）

**发布自动化**：打 tag → CI 自动构建 + 创建 Release + 上传安装包 + 同日旧版标 Pre-release（`softprops/action-gh-release` + `gh release edit --prerelease`），本地不再中转上传。

### 1.1.66 —— 配对流程重做 + 配置文件存储统一

**配对流程**：
- 对话框改成两阶段（同一个 Content，Grid 叠放）：
  - 输入屏：IP / 端口 + 连接 / 取消
  - 点连接后**滑入** PIN 大字屏（56px，可选中复制），连接按钮变「等待配对…」并禁用，取消始终可用
  - 宽度固定 420；高度在输入屏首次加载时量一次并固定（`MinHeight = inputSection.ActualHeight`），切屏不跳
- **取消配对**：`pairingCts.Cancel()` 中断 HTTP 请求 + `ClearPairingUid()` 作废本次 uid（**证书保留**，不影响其他主机）+ 关闭对话框
- **删除电脑**：`ClearClientCertificate()` 作废证书 + uid，让主机重新要求 PIN
- **新证书自动配新 uid**（`Pairing.PairAsync` 内统一生成）：主机认证书，证书换了 uid 不换会被当成已配对、直接放行
- **不再盲目换 uid 重试**：409/403/429 如实提示「主机端还有未完成的配对请求，等 1 分钟或重启 Sunshine」。之前自动换 uid 会导致 PIN 与主机挂起会话对不上 → 403 rejected

**两个真正的根因（排查了很久）**：
1. **`MoonlightWinUI.csproj` 构建时复制 `native/creds/client.crt`** → 删除电脑后一构建旧证书就复活 → 永远跳过 PIN。已移除复制项并删掉预置证书
2. **`native/pairtls.cpp` 的 SSL_CTX 按「证书路径」缓存** → 重建同名证书后复用旧上下文 → 配对 stage5 HTTPS 带旧证书 → `401 Certificate verification failed`。缓存键已加入证书/私钥的修改时间

**配置存储**：
- 新增 `src/Net/AppDataStore.cs`：原子写（tmp + Move）+ `%LOCALAPPDATA%` → `%TEMP%` → 程序目录三级降级 + 失败写 `storage-error.log`
- `HostStore`（hosts.json）/ `StreamSettings`（settings.json）/ `DiagLog` 全部改走它
- `FindExisting` 取**修改时间最新**的那份（主目录可能有旧文件，新数据落在 TEMP/程序目录）
- `BuildDeviceCards` **不再重新 Load**：之前它用 `_hosts = HostStore.Load()` 覆盖内存，保存失败时会把刚删掉的电脑读回来（「删除电脑闪一下又出现」）

**CS 侧清理**：删掉无效的 `HostApi.UnpairAsync`（Sunshine 的 `/unpair` 实测 404，qt 的清理代码在这个 fork 上也是空操作）

### 1.1.65 —— 设置持久化兜底 + GitHub Actions 构建流水线

**已完成**：
- **设置保存多级兜底**：`%LOCALAPPDATA%\MoonlightForPC` → `%TEMP%\MoonlightForPC` → exe 目录。
  本机上应用写 `%LOCALAPPDATA%` 会被拒（`UnauthorizedAccessException`，PowerShell 同路径可写），
  逐级回退保证设置能留下来；成功路径在进程内缓存，避免每次保存都去试探被拒路径（否则改设置会卡顿）
- 原子写入：写 `settings.json.tmp` → `File.Move(overwrite)`。**不要 delete-then-move**（中间崩溃会丢原文件），
  `File.Replace` 要求目标已存在，目标可能不存在时用 Move
- 刷新率显示修复：自定义刷新率（如 165）不在内置 `RefreshRates` 数组，`Array.IndexOf` 返回 -1 会回退 60；
  改为按 ComboBoxItem.Tag 查找
- 码率保存修复：NumberBox 只在 Enter/失焦提交，改完直接切页就丢。
  NumberBox **没有 TextChanged 事件**，用 `RegisterPropertyChangedCallback(NumberBox.TextProperty, ...)` 即时落盘
- **GitHub Actions 流水线**（`.github/workflows/build.yml`）：checkout → .NET 8 → 下载 PyroWave 依赖 →
  `build-mlc.bat` → `build-native.bat` → `package-release.ps1` → 上传 artifact。首次跑通产物 43 MB ✓
- **PyroWave 依赖包**：`tools/bundle-pyrowave-deps.ps1` 生成 `pyrowave-deps.zip`（头文件 + 6 个静态库），
  挂在 release tag `pyrowave-deps-v1` 上供 CI 下载（仓库不含 PyroWave 源码/Granite 子模块）
- `package-release.ps1` 路径自适应：`$root = Split-Path -Parent $PSScriptRoot`，
  MSBuild 用 `vswhere` 探测（CI 是 VS 2022，本地是 VS 18）

**CI 化留下的坑**：
1. `Get-ChildItem -Include` **单独用不生效**，必须配 `-Path` 通配或 `-Recurse`（依赖包第一次少了根级头文件）
2. 远端 `main`（= app-push）原本**不含 `tools/installer`**，CI 打包时找不到 → 已把 `tools/` 纳入 app-push
3. 仓库根出现 `CON` 文件（Windows 设备名，误创建）→ git 报 `unable to stat 'CON'`，
   用 `\\?\` 前缀删除并加进 `.gitignore`
4. PowerShell 5.1 读 UTF-8 无 BOM 的中文脚本会解析失败 → 用 `pwsh` 跑，CI 里统一 `shell: pwsh`

**已知限制**：
- CI 每次全量构建（native + C# + installer）约 5–10 分钟，未加缓存
- PyroWave 依赖包需在本地重新生成并替换 release asset（改了 PyroWave 版本时）

### 1.1.64 —— PyroWave GPU 零拷贝跑通 + 码率上限 1Gbps

**完成**：
- **PyroWave GPU 零拷贝跑通（三平面方案）**：Y / Cb / Cr 各一张 `R8_UNORM` 共享纹理
  （Y 全尺寸、Cb/Cr 半尺寸），Vulkan 分别导入为单平面 `VK_FORMAT_R8_UNORM` 图像，
  PyroWave `planes[0..2]` 各指向一张 → 解码结果直接落显存，D3D11 侧三个 SRV 直接采样上屏，
  不再经过 CPU 回读与 NV12 跨 API 拷贝
- 新增 PyroWave 专用 pixel shader（`kShaderPyro`：`texY`/`texU`/`texV` 三张 R8 采样 + BT.601 转换）
- 修复**第二次串流绿屏**：`ML_PyroDestroyPlanes()` 释放三平面纹理句柄，
  `ML_PyroDestroyShared()` 释放全部 SRV 并复位 `pyroSrv3Ready`（此前旧 SRV 指向已销毁纹理）
- 码率上限 200 Mbps → **1000 Mbps**（`MainWindow.xaml` NumberBox、`MainWindow.xaml.cs` 加载 clamp、
  `StreamSettings.Validate` 三处同步）

**排查过程留下的坑（重要，勿重犯）**：
1. 整张 NV12 跨 API 导入在 NVIDIA 上平面布局不一致（FFmpeg PR #24316：*two plane texture cannot be
   be imported whole*）→ 必须拆单平面
2. `VK_IMAGE_USAGE_STORAGE_BIT` + NV12/NV12 平面视图会被驱动拒（`Format ... not supported for usage flags`）
   → 一律用 `SAMPLED_BIT`
3. `pyrowave_sync_object_create` 在 `external_handle=0` 时必须给
   `VK_SEMAPHORE_IMPORT_TEMPORARY_BIT`，否则 `INVALID_ARGUMENT`
4. **D3D11 不允许往 NV12 的 subresource 1 拷**（`CopySubresourceRegion` 静默无效 → 全绿）
5. `VkComponentSwizzle` 没有 `G`，一张 R8G8 无法分离 Cb/Cr（两者互相覆盖，UV 恒为 R=G）→ 必须三张
6. 双 GPU 机器必须用 LUID 选与上屏 D3D11 相同的物理设备（`ML_GetAdapterLuid`）
7. 资源重建必须清 SRV 标志，否则第二次串流采到悬空纹理 → 绿屏

**已知限制**：
- PyroWave 帧内编码在 250 Mbps 下明显偏糊（帧内编码无时间冗余，1080p90 每帧仅 ~350KB），
  提高码率到 800–900 Mbps 后可用；千兆链路建议 ≤900 Mbps 防峰值丢包
- GPU 路径仍需 `ML_PYROWAVE_GPU=1` 环境变量开启（默认走 CPU readback，更稳）

### 1.1.63 —— PyroWave 串流接入（实验性帧内编码）

**GPU 零拷贝进展（方案 B，最小验证已跑通）**：
- 根因链：整张 NV12 跨 API 导入在 NVIDIA 上平面布局不一致（搜到 FFmpeg PR #24316 明确说
  "a two plane texture cannot be imported whole"）→ 改成两张单平面共享纹理（R8 的 Y + R8G8 的 UV）
- 已打通：`image_create` → 平面视图（usage 必须 SAMPLED，STORAGE 会被驱动拒）→
  timeline semaphore 创建（`external_handle=0` 时必须给 `VK_SEMAPHORE_IMPORT_TEMPORARY_BIT`）→
  PyroWave `decode_gpu_buffer` 写显存 → 上屏
- 上屏关键坑：**D3D11 不允许往 NV12 的 subresource 1 拷**（`CopySubresourceRegion` 静默无效，
  表现全绿）→ 改为把两张平面纹理各自建 SRV（R8 / R8G8）直接给上屏着色器采样
- 已修：色度 **U/V 顺序**（PyroWave 写 `(V,U)`，NV12 是 `(U,V)`）—— 着色器加 `swapUV` 常量缓冲，
  `ML_SetPyrowaveMode(2)`（GPU 双平面）时置 1
- **剩余问题**：PyroWave 的 `planes[1]`/`planes[2]` 传的是**同一个 R8G8 视图**，Cb/Cr 互相覆盖
  （诊断：UV 中心像素恒为 R=G，如 `(149,149)`）→ 画面仍偏色。
  下一步必须拆成**两张独立 R8 纹理**（Cb、Cr 各一张），着色器改成 `texY`/`texU`/`texV` 三张采样
  （`VkComponentSwizzle` 只有 IDENTITY/R/ZERO/ONE/B/A，**没有 G**，单张 R8G8 无法分离 Cb/Cr）
- 开关：`ML_PYROWAVE_GPU=1` 环境变量启用 GPU 路径（默认 CPU readback，可靠）

**已完成**：
- 设置页「编码」新增 PyroWave（Codec=4）；`MS_SetVideoCodec` 0–4；`offered |= VIDEO_FORMAT_PYROWAVE` + `CAPABILITY_PYROWAVE`
- 主机协商：foundation-sunshine 的 DESCRIBE 带 `x-ss-pyrowave.*`（proto/bitstream/payload=2/2/3）
- 解码：`native/mlsession.cpp` 的 `DrSetupPyrowave` 创建 libpyrowave 设备+解码器（CPU readback：`decode_cpu_buffer_synchronous` → YUV420P 平面）
- 上屏：`ML_PushYuvFrame`（mlrender）→ sws_scale NV12 → 现有 D3D11 纹理
- 统计：解码耗时 `ML_ReportDecodeMs`、编码耗时用 common-c 解析的 `frameHostProcessingLatency`
- HUD/性能浮层：`PyroWave (GPU/CPU)` 标注（`ML_SetPyrowaveMode`：0 关 / 1 CPU / 2 GPU）
- 热切换：`MS_SetPyrowaveTargetSize` + DrSubmitPyrowave 按目标尺寸重建解码器（实测 1280x720 → 2560x1600 成功，无需重连）

**GPU 零拷贝（实验，`ML_PYROWAVE_GPU=1` 才启用，默认关闭）**：
- 已打通的链路：D3D11 NV12 `SHARED_NTHANDLE` 纹理 → `pyrowave_image_create` 导入（**usage 只能是 `VK_IMAGE_USAGE_SAMPLED_BIT`**，带 STORAGE 会被驱动判"format not supported"）→ 平面视图（plane0/plane1 的 usage 也必须传 SAMPLED，传 STORAGE 时 plane1 直接 INVALID_ARGUMENT）→ `pyrowave_sync_object_create`（`external_handle=0` 时必须给 `import_flags=VK_SEMAPHORE_IMPORT_TEMPORARY_BIT`）→ `decode_gpu_buffer` + 时间线信号量等待 → `ML_PyroPresentShared` 上屏
- 双 GPU 机器（本机 RTX 5060 + AMD 610M）必须用 `pyrowave_create_device_by_compat(..., &luid)` 让 Vulkan 和上屏 D3D11 选同一块卡（`ML_GetAdapterLuid`）
- **未解决**：`ML_PyroPresentShared` 用 `CopySubresourceRegion` 拷 plane0+plane1 后画面颜色错乱、有重影；改用 staging 读回时 **`Map(staging, 1)` 对 NV12 的 UV 平面失败**（视频流起不来）。怀疑 Vulkan 写入的平面 offset/rowPitch 与 D3D11 读的布局不一致（`vkGetImageSubresourceLayout` 诊断代码已加，但日志里没打出来，待确认取 VkDevice 的方式）
- 下一步建议：先确认 Vulkan 侧 plane1 的 `offset/rowPitch`，与 D3D11 期望（offset=W×H、pitch=W）对比；若布局不兼容，换 **Y/U/V 三张 R8 纹理**（D3D11 可 UAF、Vulkan 好导入）+ 三平面上屏着色器

**构建依赖**：
- libpyrowave（AlkaidLab fork，`D:\Projects\_pyrowave`）：CMake 构建 `pyrowave-c-api-static`（VS18 generator，`-DPYROWAVE_BUILD_STATIC_C_API=ON`）
- `build-native.bat` 里 PyroWave 头/库路径可配（当前指向 `D:\Projects\_pyrowave`）；缺失时编译会失败，需要先构建

### 1.1.62 —— 串流首次触摸被当成鼠标（拖动带出光标）

- **现象**：刚进串流时第一次触摸被当作模拟鼠标，拖动会带出远程光标；点一次桌面后才进入纯触控。
- **原因**：系统对触摸的第一次接触总会先合成一次鼠标消息再派发 `WM_TOUCH`；
  之前的兜底逻辑（近期没收到 `WM_TOUCH` 就用鼠标合成触摸）把这次合成鼠标也发了出去。
- **修法**（`native/mlrender.cpp`）：进入串流时记 `g_touchPrewarmTick`，3 秒预热窗口内把触摸模拟的鼠标
  直接丢弃（不转发、不合成），首个触摸只走 `WM_TOUCH`/`WM_POINTER`；第一次点击后解除预热。
  日志：`prewarm: drop synthetic mouse`。

### 1.1.61 —— 关于页检查更新（应用内下载）

- **新增**：关于页「检查更新」按钮 → 取 GitHub `releases/latest` 比对版本：
  - 有更新 → 「发现新版本」对话框（更新说明 + **下载并安装** / 打开 GitHub / 取消）；
  - 无更新 → 「已是最新版本」。
- **应用内下载**：流式下载安装包 + 百分比进度；下载完自动启动安装程序。
  - 目录候选：`exe 目录\update` → `%LOCALAPPDATA%\MoonlightForPC\update` → `%TEMP%\MoonlightForPC-update`
    （实测本机只有 **exe 目录**可写，`%LOCALAPPDATA%` 和 Temp 下建目录会被拒）。
  - 校验 `Content-Length`：下完字节不足则删掉并提示「下载不完整」
    （实测经代理下载会被截断到 6.8MB，不校验就会去跑一个坏安装包）。
- **坑**：`ContentDialog.MaxWidth` 会让 WinUI 3 对话框定位偏左，别设。

### 1.1.60 —— 串流触控“完全没反应”

- **现象**：串流画面里手指点按/拖动完全没反应。
- **日志证据**：12-01 17:24–17:33 触摸正常（`WM_TOUCH count=1` + `touch type=1 … norm=…`）；
  之后每次串流只剩 `RegisterTouchWindow=1`，再没有 `WM_TOUCH`。
- **根因**：两条路都断了 ——
  1. 主机支持触摸时，代码无条件丢弃“触摸模拟的鼠标消息”（防单击两次）；
  2. 但部分 WinUI 3 进程触摸只走 `WM_POINTER*`，`WM_TOUCH` 一次都不来。
  于是触摸没发到主机、模拟鼠标又被丢 → 画面完全没反应。
- **修法**（`native/mlrender.cpp`）：
  - 新增 `WM_POINTERDOWN/UPDATE/UP` 处理：`GetPointerInfo` 取触摸/笔，归一化后 `MS_SendTouch`；
    鼠标类型仍走原鼠标路径（`break` 交给 DefWindowProc）。
  - 丢弃模拟鼠标前检查 `g_lastWmTouchTick`：500ms 内收到过 `WM_TOUCH` 才丢；
    否则用模拟鼠标消息合成触摸（`synth touch from mouse`），杜绝“两边都没有”。
  - 日志补 `WM_POINTER …` / `synth touch from mouse …`，一眼看出走哪条路径。
- **验证**：用户实测串流触控正常（点按/拖动）。

### 1.1.59 —— 设置页滚动/触屏 + 卡片视觉微调

- **窗口缩放不实时**：卡片尺寸更新原来推到 `DispatcherQueue` 的 Low 优先级，拖窗口边框时
  系统压低会话循环，回调拖到松手才跑。改用 `CompositionTarget.Rendering` 每帧节流（脏标记 +
  帧回调），拖动中卡片跟手缩放（仍在布局递归之外，不会 LayoutCycle）。
- **标题与封面没对齐**：封面在槽位里水平居中（左右各留 `封面宽×0.025`），标题却贴槽位左边。
  `AppEntry.TitleMargin` 补上这段左边距，未悬停时与封面左边缘齐平。
- **设置页触屏不能滚**：自绘滚动只接了滚轮和滚动条。补 `SettingsViewport` 的
  `PointerPressed/Moved/Released`（仅 Touch/Pen，8px 阈值防误触），跟手拖动 + 松手惯性滑行。
- **滚轮太快**：单格 132→102px；惯性速度上限 ±1.5→±1.0、滑行距离 220→130（上限 ±200）。
- **平滑滚动改用「Storyboard 不设 From」**：
  - 现象：滚轮快速反向时页面突然跳到上面/下面。
  - 根因：依赖属性动画不把中间值写回属性，`From = SettingsTranslate.Y` 读到的是上一段
    动画的终点（本地值）→ 新动画从旧位置起步。
  - 修法：`DoubleAnimation` 去掉 `From`、只留 `To`，由动画系统从当前值接续（滚动条同理）。
  - 否决过的方案：帧驱动插值（`CompositionTarget.Rendering`）能精确控制，但属“依赖动画”，
    官方文档明确会强制 UI 线程每帧跑，已回退。
- **目录整理**：C# 源码归到 `src/Windows|Net|Streaming|Ui|Interop`（命名空间不变）、
  文档到 `docs/`、截图到 `docs/screenshots/`；`AGENTS.md` 与 `App.xaml(.cs)` 留在项目根。
- **验证**：拖窗口边框卡片连续缩放；触屏拖动设置页跟手且有惯性；快速正反滚动不跳。

### 1.1.58 —— 分辨率有时“改了不生效”

- **现象**：设置页改分辨率，有时看起来没生效；无稳定复现路径。
- **根因（两个叠加）**：
  1. `InitSettingsControls` 把 `StreamSettings.Resolutions` 的数组索引直接当 `ResolutionBox.SelectedIndex`，
     但下拉第 0 项是「本机分辨率」→ 显示始终错位一格（保存 1920×1080 显示 1600×900）；
     不在列表里的分辨率（如 2560×1600）直接显示成默认 1920×1080。
  2. 动态切换只看 `LiSendDynamicResolution` 返回值：返回 0 只代表包发出去了，
     主机没真的切（显示器不支持 / 主机拒绝 / 切换较慢）时，客户端没有任何反馈。
- **修法**：
  - 下拉索引改为 `数组索引 + 1`；自定义/本机分辨率按 Tag 查找；不在列表里的真实值临时补一项并选中。
  - 动态切换后最多等 5 秒看新尺寸首帧（`StreamWidth/Height` 变成目标才算生效）；
    超时记 `resolution: NOT applied` 并在控制面板提示“主机没有切到该分辨率”。
  - 日志补全：`resolution: apply want=… actual=… changed=…`、`applied … after Nms`。
- **验证**：settings.json 里 `2560×1600`（不在常用列表）→ 设置页正确显示 `2560 × 1600`（修复前显示 1920×1080）。

### 1.1.57 —— 单实例（重复启动激活已有窗口）

- **需求**：程序只允许一个实例；重复启动时把已运行实例的窗口叫到前台，而不是再开一个。
- **实现**（`App.xaml.cs`）：
  - `Local\MoonlightForPC.SingleInstance` 命名互斥量判定；判定在 `InitializeComponent` 之前，
    重复启动不会初始化 XAML（不闪窗），直接 `Environment.Exit(0)`。
  - 已有实例在后台线程监听命名管道 `MoonlightForPC.Activate`；第二个实例连上管道发一行 `activate`，
    收到后在 UI 线程 `SetForegroundWindow`，必要时 `ShowWindow(SW_RESTORE)` 还原最小化窗口。
  - 管道不可用时退化为按进程找 `MainWindowHandle` 前置。
- **验证**：第二个实例 167ms 退出、进程数保持 1、已有窗口到前台；窗口最小化时启动第二实例会自动还原。

### 1.1.56 —— 配对状态检测修复（已配对主机被要求重新配对）

- **现象**：已配对的主机在「配对电脑」里重新添加，提示“这台电脑在列表里但未配对（可能主机端取消过配对）”并弹 PIN。
- **根因**：判据用了明文 HTTP `/serverinfo?uniqueid=…` 的 `<PairStatus>`。实测同一台主机同一时刻：
  客户端证书 HTTPS 请求返回 `pairStatus=1`、明文请求返回 `PairStatus=0`（Sunshine 按 uniqueid 查不到就报 0）。
  另外 `GetAppList(host, port)` 把用户填的 HTTP 端口（47989）当成了 HTTPS 端口传进去，验真必然失败。
- **修法**：只以“客户端证书能访问 `/applist`”作为已配对判据（HTTPS 端口 = 填的端口 − 5）；
  明文 `PairStatus` 不再参与判定，`HostApi.IsPairedAsync` 注释标明不可作为判据。
- **验证**：配对对话框点「连接」→ `pair: 证书验真 success=True https=47984 msg=8 个应用` → 直接更新地址、不弹 PIN。

### 1.1.55 —— 应用卡片视觉定稿（1.1.54.x 收口）

**需求**：封面铺满卡片且四角圆角完整；行距/列距太松显空；单行卡片太大。

**改动**：
- 封面从 `<Image Stretch="UniformToFill">` 改成 **`<ImageBrush>` 作卡片 Border 的背景**：
  `Border.CornerRadius` 只裁 Background、不裁子元素——直接放 Image 时图片直角盖掉四角，
  这才是“卡片四角被裁”的真因（之前误判成图片比例问题，改成 `Uniform` 发现图片不铺满了）。
- 封面统一 `UniformToFill`：竖图铺满（少量裁边可接受），横图（桌面壁纸）取中间部分。
- 密度：列距 20→12、行距 = 列距×1.2、标题区 48→30（标题行 26 + 间距 2 + 内边距 2）、
  列表上下内边距 16→10 → 双行卡片 79×112 → 91×128。
- 单行：卡片高度取可用高度的 60%（`coverH = floor((slotH - chrome) * 0.6 / 1.05)`），
  不再一张卡占满整屏，一屏约 3.7 张。
- `HorizontalGridPanel.MeasureOverride` 宽度改为**内容实际所需列数**（原来按视口算）：
  内容比视口多时面板宽不够，ScrollViewer 的 extent 停在视口宽 → 后面的卡片滚不到（“滚动消失”）。
  仍然从左排列，**不居中**（用户明确不要居中）。
- 槽位尺寸纳入悬停余量：`panel.ItemWidth = ceil(封面宽×HoverScale)`、`ItemHeight = 封面高×1.05 + 标题区`，
  `AppEntry.SlotWidth/SlotHeight` 同步，悬停放大正好填满槽位。

**踩的坑**：
1. 封面“被裁”第一反应是 `UniformToFill` 裁图，主因其实是 Border 圆角不裁子元素；换 ImageBrush 后
   `UniformToFill` 才是对的选择。
2. `Math.Abs(NaN - x) > 0.5` 恒为 false——DP 默认 `NaN` 时“变化了才写”的判断永远不成立，
   要么先判 `double.IsNaN`，要么别拿 NaN 当默认值。
3. 编辑工具保留文件时间戳 → 增量构建空转（见 §4 #21）。

### 1.1.54 —— 应用卡片布局结构性重做

**症状链**：卡片过大/过小 → 第二行被裁 → 调数值反反复复 → 切单行直接闪退。

**根因（三个叠加）**：

1. `AppScroll` 是 `Grid.RowSpan="3"` + `VerticalAlignment="Center"`
   → 高度 = 内容 `DesiredSize`，**会随卡片尺寸变化**。用它当输入算卡片尺寸 = 依赖环，
   进而 `Microsoft.UI.Xaml.LayoutCycleException`（日志 `startup-error.txt` 可见）。
2. 面板从 `children[i].DesiredSize` 反推槽位尺寸：`DesiredSize` **含 Margin**、
   首帧还是 0、标题文本高度会抖 → 公式永远对不上。
3. 卡片模板 `StackPanel` 高度由内容决定（标题换行/字体不同就变），与"固定行高"假设冲突。

**最终实现**：

- `HorizontalGridPanel`：槽位尺寸全部改 **DP 注入**
  （`ItemWidth` / `ItemHeight` / `ColumnSpacing` / `RowSpacingRatio` / `ViewportWidth`）。
  `MeasureOverride` 用 `ItemWidth/ItemHeight` measure 子元素，
  列数 = `floor((ViewportWidth + cs + 0.5) / (iw + cs))`（横滚时 `availableSize.Width` 是 Infinity，必须外部注入），
  高度 = `rows*ItemHeight + (rows-1)*RowSpacing`，**列数只影响宽度**（不形成垂直反馈）。
- 卡片模板改固定高度 `Grid`：`Height = SlotHeight = CardHeight + 48`，
  两行 `<RowDefinition Height="*"/>`（封面）+ `Height="40"`（标题），无上下 `Margin`。
- `AppScroll` 改 `VerticalAlignment="Stretch"`，垂直居中交给内部 `ItemsControl`。
- 公式（`UpdateAppCardSize`）：
  ```
  availH = AppScroll.ActualHeight - 32(ItemsControl Padding) - 1
  rowSpacing = columnSpacing * 1.5
  slotH  = (availH - (rows-1)*rowSpacing) / rows
  coverH = floor(slotH - 48)          // 向下取整，宁可小 1px
  coverW = round(coverH * 170/240)
  校验：rows*slotH + (rows-1)*rowSpacing <= availH，否则保持上次尺寸
  ```
- 防循环四件套：请求合并（`_cardUpdateQueued`）+ `DispatcherQueuePriority.Low` 异步 +
  1epx 死区（`_lastCardAvailable`）+ 重入保护。

**验证日志**（`%LOCALAPPDATA%\MoonlightForPC\app.log`）：
```
app cards: availH=333 rowGap=30 rows=2 coverH=103 coverW=73 slotH=151 panelH=332
```
`panelH(332) ≤ availH(333)`、只重排 2 次 → 无循环、无裁切。

**遗留**：视觉确认（两行是否完整、行距是否明显大于列距）仍需人工看一眼。

### 1.1.54 —— 游戏鼠标支持（相对捕获）

- **现象**：进入 3D 游戏后光标不隐藏、视角不随鼠标转动。
- **原因**：`TryEnterPointerLock()` 在 `AbsoluteMouse == true`（默认）时直接 `return false`，
  永不进入相对捕获；而 `SendPointerDeltaHost()` 在绝对模式下只发 `LiSendMousePositionEvent`，
  游戏需要的相对增量（`LiSendMouseMoveEvent`）从未发过。
- **修法**（`StreamWindow.xaml.cs`）：
  - 取消"绝对模式不允许锁定"，点画面即可锁定（游戏需要时）；
  - `SendPointerDeltaHost()` 增加**锁定优先**分支：`_pointerLocked` 时走 `SendMouseMove(dx, dy)`，未锁定才按 `AbsoluteMouse` 走绝对；
  - `ApplyRemoteCursorMode()` 的 `wantLocal` 增加 `_pointerLocked`，锁定期间要求主机别画光标，本地也隐藏；
  - 进入/退出锁定时把 `_cursorModeApplied` 置 false 并重新应用，切换即时生效。
- 退出锁定（Esc / Ctrl+Alt+Shift+Q）恢复绝对模式与主机光标。

### 1.0.52 —— 游戏鼠标：Raw Input + 原生置空光标

- **现象（1.0.51 后）**：进入游戏视角只有"轻微变化"，光标仍显示。
- **原因**：锁定后的增量仍来自 WinUI `PointerMoved` + 系统光标位置差 —— 指针被 `SetCursorPos` 归中后
  位置不再变化，事件稀疏且增量被窗口边界吃掉；`ShowCursor(false)` 对 WinUI 输入线程持有的光标无效
  （HANDOFF §3 早已记录该限制）。
- **修法**：
  - native `mlrender.cpp`：子窗口创建时 `RegisterRawInputDevices`（`RIDEV_INPUTSINK`）；
    `WM_INPUT` 里读 `RAWMOUSE.lLastX/lLastY`，锁定期间直接 `MS_SendMouseMove(dx, dy)` 并吞掉消息；
  - `WM_SETCURSOR` 在锁定期间 `SetCursor(nullptr); return TRUE`（原生窗口才能真正隐藏光标）；
  - 新导出 `ML_SetPointerLock(int)`：锁定/解锁时切状态并立刻置空/恢复光标；
  - C#：`VideoSurface.SetPointerLock` 封装；`TryEnterPointerLock` / `ExitPointerLock` 调用它；
    锁定期间停用 C# 侧 `SendPointerDeltaPhysical`（否则与 Raw Input 双发、速度翻倍）。
- 未锁定仍走绝对坐标（桌面操作不变）。

### 1.0.53 —— 游戏鼠标：夹住指针 + 定时压制光标

- **现象（1.0.52 后）**：视角速度正常，但光标仍显示；窗口化时鼠标移出画面后视角就不动了。
- **原因**：`SetCursor(nullptr)` 只在 `WM_SETCURSOR` 触发时生效，鼠标不动就不再调用，WinUI 输入线程会把光标显示回来；
  指针没有被限制在画面内，一旦移出子窗口就收不到后续移动。
- **修法**（`native/mlrender.cpp`，`ML_SetPointerLock`）：
  - 锁定：`ClipCursor(子窗口屏幕矩形)` + `SetCursorPos(中心)` + `SetCursor(nullptr)` + `ShowCursor(false)` 压到负值；
    并 `SetTimer(child, 7, 20)`。
  - `WM_TIMER wp==7`：每 20ms 重新 `SetCursor(nullptr)` + 钉回中心（ClipCursor 保证不越界）。
  - 解锁：`KillTimer` + `ClipCursor(nullptr)` + 恢复 `ShowCursor(true)` + 恢复箭头光标。

### 1.0.54 —— 游戏鼠标：透明光标 + 重连后重建锁定

- **现象（1.0.53 后）**：光标仍显示；断开重连后视角又几乎不动。
- **原因**：
  1. `SetCursor(nullptr)` / `ShowCursor(false)` 都压不住 WinUI 输入线程的光标（它会把箭头画回来）；
  2. 重连会**重建视频子窗口**，Raw Input 的 `hwndTarget` 与定时器还挂在旧窗口上，等于锁定失效。
- **修法**（`native/mlrender.cpp`）：
  - 新增 `InvisibleCursor()`：`CreateIconIndirect` 出一个 32×32 全透明的 `HCURSOR`；
    锁定期间一律 `SetCursor(InvisibleCursor())`（WM_SETCURSOR / WM_TIMER 两处），视觉上等同隐藏且不会被覆盖；
  - `ML_HostChildWin32` 创建子窗口后：若 `g_pointerLock` 仍为真，**重新注册 Raw Input**、重新 `ClipCursor`、重挂 20ms 定时器；
  - 解锁仍 `ClipCursor(nullptr)` + `ShowCursor(true)` + 恢复箭头。

### 1.0.55 —— 游戏鼠标：点击由原生触发 + 主机光标同步

- **关键发现**：视频区是原生子窗口，**WinUI 的 `VideoPanel` 收不到点击**，所以 C# 的
  `TryEnterPointerLock()` 从来没被触发过 —— 前几版"点了没反应"根因在此。
- **修法**：
  - `native/mlrender.cpp`：`WM_LBUTTONDOWN` 里直接 `ApplyPointerLockState(true)`（点画面即锁定）；
    键盘钩子里 `VK_ESCAPE` 且已锁定时解锁；新增导出 `ML_GetPointerLock()`。
  - `ApplyPointerLockState()` 合并了 ClipCursor / 20ms 定时器 / 透明光标 / ShowCursor 计数，
    重连重建子窗口时自动重新挂载。
  - C# `StreamWindow`：性能定时器（0.5s）轮询 `_video.GetPointerLock()`，
    与 `_pointerLocked` 不同步时更新并 `ApplyRemoteCursorMode()` —— **主机端的光标模式跟着切**，
    否则主机会继续在画面里画光标（这才是"没隐藏"的真正来源）。

### 1.0.56 —— 解锁快捷键从 Esc 改为 Ctrl+Alt+Shift+Q

- **现象**：游戏里按 Esc 打开暂停菜单，关掉菜单后光标又出现、要再点一下画面才隐藏。
- **原因**：1.0.55 把 Esc 当成"解锁快捷键"，而 Esc 在游戏里是暂停菜单 —— 按下即解锁，
  菜单关闭后自然就回到未锁定状态。
- **修法**：`native/mlrender.cpp` 的键盘钩子里删除 Esc 解锁，改为
  `Ctrl+Alt+Shift+Q`（与 C# 侧 `VideoPanel_KeyDown` 的约定一致），并吞掉该组合不发给主机。
  其余按键（含 Esc）照常转发，游戏暂停菜单行为不受影响。

### 1.0.57 —— 游戏内 UI（暂停菜单）自动放开光标

- **现象**：游戏中按 Esc 打开暂停菜单，光标仍是隐藏的，菜单点不了。
- **原因**：锁定是"无条件"的 —— 不区分"游戏在转视角"和"游戏在显示 UI"。游戏显示 UI 时会自己把主机光标
  设成可见，我们却仍在 `ClipCursor` + 归中 + 透明光标。
- **修法**（`native/mlrender.cpp` 的 20ms 定时器）：
  - 每拍用 `MS_CursorInfo()` 看主机光标是否可见（`visible && id >= 0`）；
  - 可见 → 进入**软暂停**：`ClipCursor(nullptr)`、恢复箭头光标；`ML_GetPointerLock()` 此时返回 0，
    C# 的状态同步会把主机光标模式切回"主机画光标"，菜单可用鼠标点；
  - 主机光标再次隐藏 → 自动恢复锁定（重新 `ClipCursor` + 透明光标 + 归中）；
  - `WM_INPUT` 在软暂停时不再发相对位移，改走绝对坐标（菜单点击正确）。
- `ApplyPointerLockState(false)` 会复位软暂停标志。

### 1.0.58 —— 游戏 UI 软暂停时显示可见光标

- 现象：暂停菜单里鼠标能点但看不到光标（盲控）。
- 原因：WM_SETCURSOR 的锁定分支只判断 g_pointerLock，没判断软暂停，鼠标一动又被设回透明光标。
- 修法：WM_SETCURSOR 改为 g_pointerLock && !g_lockSuspended；20ms 定时器的软暂停分支每拍 SetCursor(IDC_ARROW)。

### 1.0.60 —— 锁定状态语义修正（暂停菜单光标）

- 现象：暂停菜单仍看不到光标（盲控）。
- 根因：`ML_GetPointerLock()` 在软暂停时返回 0，C# 状态同步判定"没锁定"，于是从未把主机光标模式切到可见（日志证据：只有 `wantLocal=True locked=False`，没有锁定时的切换）。
- 修法：`ML_GetPointerLock()` 返回真实锁定状态（含软暂停）；C# 在 `_pointerLocked=True` 时 `wantLocal=False` → `SetCursorMode(0)`，由主机/游戏决定是否画光标。
- 验证日志：`cursorMode wantLocal=False rc=0 locked=True` + `lockdbg: vis=1 id=1 susp=1`。
- 调试日志：原生每 5s 输出 `lockdbg: vis/id/susp`（保留，便于后续排查）。

### 1.0.61 —— 去掉"软暂停"：锁定始终有效

- 现象：退出暂停菜单后视角又几乎不动；菜单里出现"远程光标"（主机画的，符合预期但延迟）。
- 原因：软暂停依据主机光标可见性，菜单关闭后主机仍报 `visible=1`，`g_lockSuspended` 卡在 true → `WM_INPUT` 不再发相对位移。
- 修法：删除软暂停逻辑。锁定期间恒定为：本地透明光标 + `ClipCursor` + 20ms 归中；
  光标可见性完全交给主机（`SetCursorMode(0)`，游戏 UI 会自己画）。这样退出菜单视角立刻恢复。

### 1.0.62 —— 修复 ClipCursor 把系统鼠标锁死

- 事故：锁定后点开始菜单，鼠标被钉在屏幕中间、全系统无法操作。
- 原因：`ClipCursor` 是**全局**的；`ApplyPointerLockState(false)` 开头有 `if (!g_host.child) return;`，
  子窗口已销毁时直接返回，永远不解夹；C# 的 `ExitPointerLock` 在 `_pointerLocked == false` 时也提前返回。
- 修法：
  1. 解锁分支提到最前面，**无条件** `ClipCursor(nullptr)` + 恢复 `ShowCursor` 计数（不依赖子窗口）；
  2. `WM_KILLFOCUS/WM_CAPTURECHANGED` 时若在锁定则自动解锁（点开始菜单/切窗口立即解放鼠标）；
  3. C# `ExitPointerLock` 在未锁定分支也调用一次 `SetPointerLock(false)`（幂等）。
- 应急手段：另起进程 `ClipCursor(NULL)` 即可解锁（本次事故就是这么恢复的）。

### 1.0.63 —— 不再用 ClipCursor（系统级锁定事故的根治）

- 事故：锁定后鼠标被钉死，连开始菜单都点不到（ClipCursor 是全局裁剪，窗口化时指针出不了画面区域）。
- 修法：锁定改用 `SetCapture(子窗口)` + 透明光标 + Raw Input；**完全不用 ClipCursor**，也不再每 20ms `SetCursorPos` 归中。
  - 指针随物理鼠标自由移动（能移到任务栏），但点击被 capture 转发给主机；
  - 失去 capture / 失焦时自动解锁；快捷键 `Ctrl+Alt+Shift+Q` 解锁。
- 教训：**任何全局状态的 API（ClipCursor / 全局钩子）都必须有"无论窗口是否还在都能解除"的路径**。

### 1.0.65 —— 锁定期间把指针夹在串流窗口内（但留逃生通道）

- 需求：窗口化时鼠标不应移出串流画面。
- 做法：20ms 定时器用 `SetCursorPos` 把指针夹回窗口内（**不用全局 ClipCursor**，解锁/退出即刻恢复自由）；
  同时键盘钩子在锁定期间**放行 Win 键** —— 按 Win 打开开始菜单 → 失焦 → 自动解锁，避免再次出现"鼠标出不来"。
- 未锁定/解锁后指针完全自由。

### 1.0.66 —— Win 键仍发给主机（打开远程开始菜单）

- 澄清：用户说的"点开始菜单"是**远程桌面**的开始菜单（主机上的），不是本地的。
- 修正 1.0.65 的错误：删除"锁定期间放行 Win 键"的分支，Win 键恢复为发给主机并被本地吞掉。
- 保留 1.0.65 的指针夹取（SetCursorPos 到窗口内，非全局 ClipCursor）；
  退出锁定仍用 `Ctrl+Alt+Shift+Q` 或失焦（点别的本地窗口/Alt+Tab 到本地程序）。

### 1.0.67 —— 退出游戏自动解锁

- 需求：游戏中鼠标固定在窗口内；**退出游戏后自动解锁**。
- 判据：20ms 定时器里 `MS_CursorInfo()`，若主机光标**持续可见 ≥2s**（100 拍）→ `ApplyPointerLockState(false)`。
  游戏内 UI（暂停菜单）通常短暂显示光标，不会触发；回到主机桌面后光标一直可见 → 2 秒后自动解锁。
- 同时保留：指针夹在窗口内（`SetCursorPos`）、`Ctrl+Alt+Shift+Q` 手动解锁、失焦解锁。

### 1.0.68 —— 用主机应用状态判断"退出游戏"（暂停菜单不再误解锁）

- 需求修正：暂停菜单里**不能**解锁（游戏仍在运行），只有真的退出游戏才解锁。
- 移除 1.0.67 的"主机光标可见 ≥2s 自动解锁"（暂停菜单停留久了会被误判）。
- 改为 C# 每 3s 查 `HostApi.GetCurrentGame()`：返回 0（无应用）或与启动时的 `_appId` 不同 → `ExitPointerLock("app exited")`。
- 保留：游戏中指针夹在窗口内、`Ctrl+Alt+Shift+Q` 手动解锁、失焦解锁、暂停菜单由主机画光标。

### 1.0.69 —— 解锁键改回 Esc

- 按用户要求：锁定中按 **Esc** 解锁（Esc 仍同时发给主机，游戏菜单正常）。
- `Ctrl+Alt+Shift+Q` 保留为备选（该组合不发给主机）。
- 其余保持 1.0.68：指针夹在窗口内、锁定用远程光标、主机应用结束 3s 内自动解锁。

### 1.0.70 —— Parsec 式指针锁定（ClipCursor 到画面 + 四重解锁保障）

- 需求：指针必须锁在画面内、绝不飘出去。
- 做法：锁定期间 `ClipCursor(子窗口矩形)`，并在 20ms 定时器里**每拍重设**（防止被其他程序重置）。
- 解锁保障（关键，避免重演 1.0.62 的锁死事故）：
  1. Esc（锁定中，同时仍发给主机）；
  2. 窗口失焦 / WM_CAPTURECHANGED；
  3. 主机应用结束（C# 每 3s 查 currentgame）；
  4. 进程退出（Windows 自动重置 clip）。
- 保留 SetCapture 与透明光标；本地指针不可见。

### 1.0.71 —— 补 Ctrl+Alt+Shift+Z 解除捕获 + Raw Input 兜底

- A：新增 `Ctrl+Alt+Shift+Z` 解除输入捕获（Moonlight 约定，比 Esc 安全、不碰游戏菜单），该组合不发给主机。
- B：`RegisterRawInputDevices` 失败时（`g_rawMouse == false`），20ms 定时器退回 SDL 的 warp 模式：
  `GetCursorPos` → 与窗口中心差值 → `MS_SendMouseMove` → `SetCursorPos(中心)`。
- 参考：moonlight-qt `setCaptureActive()`（SDL_SetRelativeMouseMode）+ rustdesk PR #13928（ClipCursor + 光标控制）。

### 回退 1.0.71（2026-11-26）

- 按用户要求回到 1.0.70：移除 `Ctrl+Alt+Shift+Z` 解除捕获与 Raw Input 的 warp 兜底，
  保留 Esc / Ctrl+Alt+Shift+Q / 失焦 / 应用结束四条解锁路径与 ClipCursor 锁定。
- VERSION 现为 1.0.70。

### 1.0.72 —— 游戏内 UI 自动切"本地光标 + 绝对坐标"（跟手）

- 需求：游戏内各种界面（抽卡页、菜单、Alt 解锁）会显示光标，远程光标不跟手；且不能靠 Esc 切换。
- 方案（业界做法，见 moonlight-qt #1016 / Parsec "Always Relative"）：双模式自动切换。
  - 主机光标隐藏（游戏中）→ 相对模式 + Raw Input（视角）；
  - 主机光标可见（UI）→ `SetCursorMode(1)` 由客户端画光标 + C# 发绝对坐标（零延迟跟手）。
- 实现：原生 `MS_CursorInfo` 每 20ms 判定，`ML_GetGameUiMode()` 导出；UI 模式时 `WM_INPUT` 不发相对；
  定时器用 `BuildCursorFromHost()` 画主机形状光标。C# 轮询该状态切 `wantLocal` 并在 UI 模式走 `SyncAbsoluteToSystemCursor()`。
- 手动覆盖：`Ctrl+Alt+Shift+C` 切换 UI 模式（`g_manualUiModeSet`）。
- 注：切换瞬间主机会把光标吸到本地指针位置（已知代价）。

### 1.0.73 —— UI 模式在 WM_SETCURSOR 里也画本地光标

- 1.0.72 只在 20ms 定时器里画，鼠标一动 `WM_SETCURSOR` 又设回透明光标 → 看不到。
- 修：`WM_SETCURSOR` 的锁定分支按 `g_gameUiMode` 分流 —— UI 模式 `BuildCursorFromHost()`（主机形状）或箭头，游戏模式透明。
- 日志验证：`uiMode=True` + `cursorMode wantLocal=True locked=True`（主机不画、本地画）。

### 1.0.74 —— 修复 UI 模式光标"画不出来"的真因：ShowCursor 计数

- 根因：锁定进入时 `ShowCursor(FALSE)` 循环把显示计数压成**负数**；此后即使 `SetCursor(IDC_ARROW)` 也不会显示。
- 修法：新增 `EnsureCursorVisible(bool)`：UI 模式把计数恢复到非负，游戏模式压回负数；
  两处（WM_SETCURSOR / 20ms 定时器）统一调用，UI 模式直接画系统箭头（不再依赖主机形状位图，避免空形状）。
- 已验证模式切换日志：uiMode=True / cursorMode wantLocal=True locked=True。

### 1.0.57 —— 手柄支持 P1+P2（XInput 输入 + 震动）

- 本地 `native/third_party/moonlight-common-c` 已含 DS5 扩展（`ConnListenerSetAdaptiveTriggers`、
  `LI_DS5_HAPTICS_PCM_FRAME`、`Ds5HapticsStream.c`），本版先做基础手柄。
- native（`mlsession.cpp`）：注册 `g_connCb.rumble` / `rumbleTriggers` 保存到原子变量；
  新增导出 `MS_SendController(index, mask, buttons, lt, rt, lx, ly, rx, ry)` → `LiSendMultiControllerEvent`，
  `MS_GetRumble(low, high)` 供 C# 读取。
- C#（新增 `GamepadInput.cs`）：`xinput1_4.dll` 16ms 轮询手柄 0；按键位与 Moonlight 一致可直传；
  摇杆 Y 轴取反；状态变化才发送；到达/断开发 mask 事件；主机震动 → `XInputSetState`。
- 接线：`StreamWindow` 在串流窗口创建后 `new GamepadInput(_video).Start()`，关窗时 Dispose（顺带停震）。
- 待办（P3）：DS5 自适应扳机 / 触觉音频 / 触摸板 / 运动传感器。

---

## 10. HDR 专项（1.1.72.x–1.1.73，已收口）

### 10.1 拓扑（重要，容易搞反）

- **当前测试方向是「M9RGVD3 串本机」**：本机（192.168.3.3）是**主机**，跑 Foundation Sunshine；
  M9RGVD3 是**客户端**，装的是本项目的安装包。
- 客户端日志（1.1.75 起）：`%LOCALAPPDATA%\MoonlightForPC\`（`decoder.log` / `app.log` / `childdiag.log` /
  `hud.log` / `cursor-diag.log` / `startup-error.txt`）；M9RGVD3 的 `C$` 默认不可访问，要它把文件拷到
  `\\DESKTOP-M9RGVD3\Moonlight For PC\` 共享里才能从这边读。
  1.1.74 及以前的版本日志在 `\\DESKTOP-M9RGVD3\Moonlight For PC\`（安装目录），装新版后那边不再更新。
- 主机日志：`C:\Program Files\Sunshine\config\sunshine.log`
- M9RGVD3 的共享对我方**只读**，装包要它自己取：
  `\\192.168.3.3\Programs & Files\Projects\Moonlight WinUI3\dist\MoonlightForPC-Setup-<ver>.exe`

### 10.2 本轮已经打通的 HDR 链路（都在 1.1.72.x 里）

1. **`hdrMode` 上报**：`/launch` `/resume` 查询串带 `&hdrMode=%d`。Sunshine 只按这个参数决定把
   （虚拟）显示器切到 HDR（`nvhttp.cpp: enable_hdr = args["hdrMode"]`），不传就永远是 SDR，
   进而 PyroWave 颜色契约被降级成 `BT.2020/SDR` 并报 `cannot satisfy the negotiated signal`。
2. **HDR 亮度校准上报**：`&maxBrightness=&minBrightness=&maxAverageBrightness=`，值来自
   `ML_GetMonitorHdrNits()`（`IDXGIOutput6::GetDesc1` 的 Max/Min/MaxFullFrameLuminance）。
   不传主机退回 `safe_defaults`(1000/0.001/1000 nits)，画面会偏灰/偏暗。M9RGVD3 实测 max=408 nits。
3. **内容格式判定**：由 `pyrowave_decoder_get_color_metadata()` 的 primaries/transfer 决定
   （PQ→1 直出 / HLG→2 / BT.2020+SDR→3 / BT.709→0）。两个坑：
   - 缓存（`g_pyroLastTransfer/Primaries`）**必须每次会话复位**，否则第二次进串流跳过更新，
     停在 `DrSetupPyrowave` 的初值 3 → PQ 内容被当 SDR（发灰）；
   - 解码器在拿到真元数据前返回全 0（BT.709/SDR），HDR 会话下必须**忽略这个未就绪值**。
4. **PyroWave 平面 16-bit**：HDR 会话下 Y/Cb/Cr 共享平面用 `DXGI_FORMAT_R16_UNORM` +
   `VK_FORMAT_R16_UNORM`（`pyrowave.h`：HDR10 基本要求 16-bit，R8 会加 dithering → 纯色块杂色）。
   ⚠️ 换格式时 **SRV 格式必须跟随纹理实际格式**（曾写死 R8 → SRV 创建失败 → 绿幕）。
5. **交换链**：`BufferCount=5`（AMD 上 2 会 buffer starvation）、SDR 格式 `R8G8B8A8_UNORM`、
   `ResizeBuffers(0,w,h,DXGI_FORMAT_UNKNOWN,0)` + `Flush()` + 重建 RTV + **resize 后重设 HDR 色彩空间**
   （`ApplyHostHdrColorSpace()`），resize 有 150ms 防抖（否则窗口动画期间每帧 ResizeBuffers → 黑屏）。
6. **`SwapEffect` 必须是 `FLIP_SEQUENTIAL`**：改 `FLIP_DISCARD`（对齐 Qt）后，无边框全屏走 DWM
   DirectFlip，Discard 语义下 Present 过的内容已被丢弃 → 全屏偶发白帧。Qt 能用 Discard 是因为它独占全屏。

### 10.3 HDR 下闪白（1.1.73 已解决，保留现场记录）

**结论（2026-12-07 用户确认「不闪了」）**：根因是 DWM 的两条 HDR 呈现路径不一致 ——
交换链被提升为独立翻转/MPO 时是「PQ 直通 → 显示器按自身 tone map」，降级回合成时是
「DWM 转 scRGB → 按实测 408 nits 校准」；叠加我们给 HLG 内容硬塞的 HDR10 静态元数据
（MaxCLL=1000），两条路径亮度对不上，切换/偶发提升的那一帧就整屏过白。SDR 下两条路径
都是 sRGB，所以 SDR 不闪。

**最终修法（1.1.72.16 ~ 1.1.73，详见 §10.6）**：
1. HDR 固定交换链尺寸（全屏/最大化/还原不再 `ResizeBuffers`）；
2. 1×1 alpha=1/255 置顶穿透窗口强制 DWM 合成（破坏独立翻转/MPO 提升条件）；
3. HLG / 10-bit SDR 内容不再调 `SetHDRMetaData`（只在 PQ 内容时设），对齐 moonlight-qt；
4. `MakeWindowAssociation(DXGI_MWA_NO_WINDOW_CHANGES)`，不让 DXGI 自己动窗口模式。

以下是当初的排查记录（保留，别再重走）：

**现象**（1.1.72.15）
- 全屏串流**过程中**不定时闪一下白
- **切换全屏 / 窗口 / 最大化**时也会闪一下（重启串流、退出串流时同样有）
- 窗口模式下不闪

**已排除**
- Present 失败/重试：日志里 `present 失败` 很少，且 `FLIP_DISCARD`+OCCLUDED 重放问题已修（§10.2-6）
- 交换链 resize 频繁：已加 150ms 防抖，日志里 resize 只在尺寸稳定后出现一次
- 颜色契约抖动：HDR 会话中 `ML_SetHdrContent` 只在真实切换时出现（一次会话 2~4 次）
- 窗口底色：三个窗口类已改 `BLACK_BRUSH` 且 `WM_ERASEBKGND` 真填黑，`WM_SIZE` 不再主动擦（避免黑闪）
- DWM 过渡动画：已对串流窗口设 `DWMWA_TRANSITIONS_FORCEDISABLED=TRUE`（只影响本窗口）

**剩余怀疑（按可能性排序）**
1. **DWM 在 HDR 下的合成/动画路径**：社区报告「HDR 主屏 + SDR 副屏时，最大化的窗口最小化会闪一帧白屏，
   关掉最小化/最大化动画（`MinAnimate=0`）后白帧消失，HDR 颜色管线不重建」——即白帧来自 DWM 侧，
   应用层只能绕，不能修。
2. **全屏优化 / DirectFlip**：无边框全屏会触发 FSO，DWM 直接翻我们的 HDR 表面，切换瞬间可能取到空帧。
3. **独占全屏才能根治**：moonlight-qt 在 Windows 上用的是 `SDL_WINDOW_FULLSCREEN`（真独占全屏），
   天然绕开 DWM 直翻，所以它不闪。

**下一步两个方案（任选其一，不要同时做）**
- **方案 A（对齐 Qt，根治但改动大）**：全屏时把视频窗口从子窗口提升为顶层窗口 + 交换链 `SetFullscreenState(TRUE)`。
  阻塞点：当前交换链绑在 `MoonlightChildVideo*` 子窗口上（`SetFullscreenState` 要求顶层窗口），
  且键鼠/触控输入走 C# 的 WinUI `SwapChainPanel` 事件，窗口提升会盖住面板导致输入失效
  → 必须同时把输入改成原生窗口消息转发。Alt+Tab 会黑屏，需实测。
- **方案 B（低成本规避，10 行）**：保持无边框全屏，加一个 1×1 透明置顶辅助窗口，让 DWM 认为屏幕未被独占，
  从而不走 DirectFlip。视觉无损，不动输入，不改系统设置。

**绝对不要再用「改背景色」这类手段**：用户明确否定过——那是把白闪换成黑闪，不是修问题。

### 10.6 1.1.72.16–1.1.73 的四条规避（已真机验证）

已确认的现场特征（2026-12-06 用户确认）：**只有 HDR 串流闪**，SDR 不闪；闪是**整屏过白一帧**
（不是黑、不是撕裂）；**最大化状态下串流过程中也会偶发**（不只切换那一刻）。

据此判断根因在 DWM 的两条 HDR 呈现路径：应用交换链被提升为独立翻转/MPO 时是
「PQ 直通 -> 显示器自己 tone map」，降级回合成时是「DWM 转 scRGB -> tone map」，
两条路径对同一张 10-bit PQ 表面给出不同结果，提升/降级的那一帧就过白。SDR 下两条
路径都是 sRGB，所以 SDR 不闪。

本轮改了两处（都在 native，不改系统设置）：

1. **HDR 固定交换链尺寸**（`ML_SetFixedSwapSize` + `TargetSwapSize`）：
   串流窗口把「按流比例 fit 显示器」的尺寸下发给 mlrender，HDR 会话的交换链钉在这个尺寸；
   `ML_Resize` 在 HDR 下只记日志、不再 `ResizeBuffers`。于是全屏/最大化/还原/拖动
   都不再有「新 surface 未绘制 + 色彩空间要重设」的那一帧。
   代价：窗口模式下由 DWM 缩放（清晰度略降），全屏仍是 1:1。
   **`g_host.w/h` 在纯 Win32 串流窗口路径下不会更新**（视频区是 streamwin 的 `ResizeVideo`
   直接 `SetWindowPos` 摆的，不经过 `ML_MoveChild`，只有老 WinUI 子窗口路径才调它）。
   鼠标/触控归一化必须用 `GetClientRect(视频子窗口)`，不能用交换链尺寸 `g.w/h`
   （固定交换链后它是全屏尺寸），也不能用 `g_host.w/h`（停在建窗尺寸，全屏时鼠标整体错位）。

2. **强制 DWM 合成**（`SUI_SetComposedLock` / `EnsureComposedLock`）：
   HDR 会话时放一个 1x1、`alpha=1/255`、`WS_EX_TOPMOST|TOOLWINDOW|TRANSPARENT|LAYERED`
   的置顶穿透窗口，DWM 每帧都必须合成它，串流窗口就不再被提升为独立平面/MPO。
   这是社区做法（ForceComposedFlip）的应用内版本；alpha 不能是 0（会被 DWM 优化掉），
   每 500ms 重断言 topmost，串流窗口失焦时隐藏（不干扰别的全屏应用）。
   **代价：约 +1 帧延迟。** 关掉的办法：放 `%LOCALAPPDATA%\MoonlightForPC\no-force-composed`
   或设 `MOONLIGHT_FORCE_COMPOSED=0`，然后重启应用。

3. **1.1.72.18：HLG/10-bit SDR 内容不再塞 HDR10 静态元数据**：
   `SetHDRMetaData(HDR10, MaxCLL=1000/MaxFALL=400)` 只在 `hdrFormat == 1`（内容确实是 PQ）时调，
   HLG 与 10-bit SDR 内容一律不设。理由：这两类内容里没有 PQ 元数据，硬塞 1000 nits 会让显示器在
   独立翻转直通时按 1000 nits 母版 tone map，而 DWM 合成时按显示器实测 408 nits 校准 —— 两条路径
   亮度不一致，正是「整屏过白一帧」。对齐 moonlight-qt：它只调 `SetColorSpace1`，全仓 0 处
   `SetHDRMetaData`。
4. **1.1.72.18：`MakeWindowAssociation(DXGI_MWA_NO_WINDOW_CHANGES | NO_ALT_ENTER)`**：
   不让 DXGI 自己动窗口模式（Alt+Enter / 自动全屏会绕过上层状态机，把 DWM 合成和 HDR 管线掀翻）。
   对齐 moonlight-qt `d3d11va.cpp` 的同样调用。

若这两条仍不能消除「过程中偶发白闪」，下一步的候选（按优先级）：
- 用 PresentMon 确认当前 presentation mode（`Composed: Flip` vs `Hardware Composed: Independent Flip`），
  验证 composed lock 是否真的生效；
- `CreateSwapChainForComposition` + FP16 scRGB（不调 SetColorSpace1，DWM 全程在合成空间，
  两条路径一致的另一种做法；代价是带宽翻倍 + shader 要改成线性输出 + 亮度要重新校准）；
- 系统级禁用 MPO（`HKLM\SOFTWARE\Microsoft\Windows\Dwm\OverlayTestMode=5`，需管理员+重启 DWM）——
  能根治但影响所有应用，只能作为用户知情后的最后手段。

**moonlight-qt 的对照结论（2026-12-06 源码考古，commit 141ac1a2）**：
- 它的 Windows「真全屏」是 `SDL_WINDOW_FULLSCREEN` → `ChangeDisplaySettingsEx(CDS_FULLSCREEN)` +
  `WS_POPUP` 窗口，**DXGI 层永远是窗口化 flip 交换链**，全仓 0 处 `SetFullscreenState`；
- 切换全屏**不 ResizeBuffers，而是销毁 decoder/renderer 再重建交换链**（新链用新窗口尺寸），
  再用伪造的 `SDL_RENDER_DEVICE_RESET` + `flushWindowEvents()` 屏障防抖动；
- 交换链 `FLIP_DISCARD`、`BufferCount=5`、`STRETCH`、`UNSPECIFIED`、`MakeWindowAssociation(NO_WINDOW_CHANGES)`；
- HDR 只 `SetColorSpace1`，不设元数据；每帧先 `ClearRenderTargetView` 黑；
- 真全屏时切 Pacer + 真实 VBlank 等待，窗口/无边框模式让 DWM 丢帧。
  → 它的「不闪」来自结构选择（永不做 DXGI 独占 + 重建而非 resize + 事件屏障），不是某个抗闪魔法。


### 10.4 另外两个已查明的 PyroWave 特性（不是 bug）

- **低码率卡顿**：PyroWave 的分组 XOR FEC 是「每 16 个数据块 1 个校验块」
  （`LI_PYROWAVE_FEC_DATA_PER_GROUP = 16`），每组只能恢复 1 个丢包。码率低 → 每帧块数少 → 组少 →
  随机丢 2 个包就整帧作废。缓解：降帧率（同码率下每帧块数变多）、提码率，或改 HEVC/AV1。
- **pps 过高导致周期性卡顿**：视频包大小曾固定 1024，PyroWave 600 Mbps@100fps ≈ 79k pps，
  Realtek 千兆网卡的驱动/中断扛不住。已改成 `sc.packetSize = 1392`（16 的倍数、不分片，pps 降约 32%）。
  另外确认过两件事不在代码里：网卡节能（EEE / Green Ethernet / Power Saving / 中断调整）要关；
  客户端 RX5700XT 那台也建议关。

### 10.5 本轮踩过的回归（教训）

| 回归 | 引入 | 教训 |
|---|---|---|
| 状态遮罩跑到窗口外 / 转圈乱码 | 把遮罩改成顶层 popup（为了 toast） | 顶层弹窗要自己算屏幕坐标 + DPI；PUA 字形不能走 GDI+ |
| 无法串流（黑屏） | resize 修格式时忘了防抖 | 交换链 resize 必须等尺寸稳定 |
| 全屏发灰 | `ML_Resize` 写死 `B8G8R8A8`（HDR 是 R10G10B10A2） | resize 用 `DXGI_FORMAT_UNKNOWN` 或读实际格式 |
| 绿幕 | 平面换 R16 但 SRV 仍按 R8 建 | 换纹理格式要连 SRV/导入格式一起改 |
| 全屏闪白 | `SwapEffect` 改 `FLIP_DISCARD` | 无边框全屏不能用 Discard |
| 码率老变 200 | 控制面板滑块上限 200 + `bitrateChanged` 恒真 | 码率上限三处必须一致（现统一 1000），程序化赋值不能写回设置 |

**工作方式**：涉及 GPU/交换链的改动，先在本地用测试窗口（`SUI_Create` + `HudDraw` 的 PowerShell harness）
自测再打包；「对齐某个外部实现」要逐项单独验证，不要一口气替换一批参数。

### 9.x 1.1.76.x（2026-12-11，未发版）

- **客户端证书目录迁出安装目录**：`CredStore`（`%LOCALAPPDATA%\MoonlightForPC\creds`）。
  原因：`Program Files` 普通用户不可写，开发/绿色运行时 `bin\...\creds` 也不存在，
  结果报 `load client certificate: ... No such file or directory`、扫码即失败。
  首次访问会把 exe 目录（安装版）里的旧证书自动迁移过来，已配对用户无需重新配对。
- **MAC 全零兜底**：Sunshine 在有虚拟/隧道网卡时 `/serverinfo` 返回 `00:00:00:00:00:00`
  （本机实测确认）。新增 `HostApi.IsValidMac`（拒绝全 0/全 FF/非 6 段）+
  `GetMacViaArpAsync`（`SendARP` 从 ARP 表取真实 MAC）；`HostStore.Load` 会清掉历史里的全零 MAC，
  避免永远显示全 0 且不再触发查询。WOL 同样按可达地址 + 有效性校验。
- **电脑详情弹窗不再阻塞**：先 `ShowAsync` 再后台查 MAC，查到后原位刷新文本（之前要等
  `GetMacAsync` 最多 2.5s 才弹窗）。
- **电脑详情支持逐行管理地址**：每个地址一行（主地址标注）、单独「移除」；
  移除主地址时第一个备选自动提升；只剩一个时按钮禁用；保存后连接/探测立即不再使用该地址。
- **码率上限统一 1000 Mbps**：串流内控制面板（200）、HUD（100）、设置页（1000）三处不一致，
  且 `bitrateChanged` 恒真 → 应用任何参数都会把码率截断写回设置（表现为"码率老变回 200"）。
  现在三处统一 1000，且只在值真的变化时才写回。
- **行尾教训**：用脚本批量改 C# 时 `io.open(...).read()` 会把 CRLF 折叠成 LF，
  必须按二进制读写或事后统一还原（本次已修复并单独提交）。

### 9.y 1.1.77.x 文件传输（虚拟剪贴板，1.1.77.20）

**方向**：主机复制文件 → 客户端粘贴（已通）；客户端复制 → 主机粘贴（kind 4/5 + chunk POST，已实现，主机构建需带 Panel）。

**最终方案**（多轮试错后的结论）：

- 剪贴板用**虚拟文件**（`CFSTR_FILEDESCRIPTORW` + `CFSTR_FILECONTENTS` 延迟渲染），**不预先下载**；
  粘贴时 Explorer 读我们的 `IStream` 才开始从主机拉数据（`GET /api/v1/file-transfer/<id>/<index>`，走 `PT_DownloadOpen/Read`）。
- 实现文件：`src/Interop/WindowsVirtualClipboard.cs`（**移植自 Osmium，MIT**）、`src/Streaming/HostDownloadStream.cs`、`src/Interop/IDataObjectAsyncCapability.cs`。
- 关键坑（都已修，按出现顺序）：
  1. `FILEDESCRIPTORW` 必须包含 **POINTL**（漏了 8 字节 → 后续字段整体错位）
  2. **`FD_UNICODE = 0x80000000`**（不是 `0x80`），否则文件名按 ANSI 解释 → 粘贴无反应
  3. `EnumFormatEtc` 必须用系统 **`SHCreateStdEnumFmtEtc`**（托管枚举器跨进程封送不可靠 → Shell 只看得到 DropEffect）
  4. **每个文件一条 `FileContents`**（只列一条时 Shell 只复制第一个文件）
  5. `IStream::Stat` 必须返回真实 `cbSize`，否则报“磁盘空间不足”
  6. 放完剪贴板用 **`OleIsCurrentClipboard`** 校验（Shell 会缓存旧对象，对应 GameViewer 的 `clipboard_object_mismatch`）
  7. `RemoteFileStream` 从**网络流**读会阻塞 Shell；`Stat`/`Seek` 要支持 `STREAM_SEEK_END` 探测
- **不要再用 `OpenClipboard + SetClipboardData(CF_HDROP)`**：那条路 `IsClipboardFormatAvailable=True` 但 Explorer 粘贴无反应（本案实测），说明裸 HDROP 写入在本机不可靠。虚拟文件失败时才回退。
- **目录**：描述符里目录条目 `flags=0x80000004`、`fileAttributes=0x10`，`cFileName` 写反斜杠相对路径；虚拟剪贴板本身可表达目录树。

**逆向参考（只取结构事实，不复用代码）**：网易 GameViewer（C++/Qt5）用 `CliprdrDataObject : IDataObject` + `fmt_filedesc`/`fmt_filecontents`/`fmt_hdrop` 三格式 + 分段确认（`desc_segment`/`segment_id`）+ `clear_broken_clipboard_object`；无 `IFileOperation`，其“系统复制窗口”就是 Explorer 自己的复制对话框。

**死代码清理**：删除 `VirtualFileDataObject.cs`、`StreamToIStream.cs`、`FileDropClipboard.cs`、`TaskbarProgress.cs`、`ClipboardHdropObject.cs`、`NetworkIStream.cs`，以及 `FileTransfer` 里的预下载方法；`pairtls` 的 `PT_DownloadToFile` 暂留（未调用，作为备用底层能力）。

**未做**：下载阶段的“传输面板 + Esc 取消 + `.part` 续传”；客户端→主机的多文件/目录还原验证（协议已发相对路径与目录条目，主机 Panel 会建目录）。
