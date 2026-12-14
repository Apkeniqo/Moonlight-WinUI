<div align="center">

# Moonlight For PC

**Windows 上的 Moonlight / Sunshine 串流客户端**
WinUI 3 界面 + 原生 Win32 渲染窗口

![version](https://img.shields.io/badge/version-1.1.79-blue)
![platform](https://img.shields.io/badge/platform-Windows%20x64-lightgrey)
![runtime](https://img.shields.io/badge/runtime-.NET%208%20%2F%20WinUI%203-purple)
![license](https://img.shields.io/badge/license-GPLv3-green)

[下载安装包](https://github.com/Apkeniqo/Moonlight-WinUI/releases/latest) · [问题反馈](https://github.com/Apkeniqo/Moonlight-WinUI/issues) · [更新日志](https://github.com/Apkeniqo/Moonlight-WinUI/releases)

**简体中文** | [English](README.en.md)

</div>

---

## 目录

- [简介](#简介)
- [功能特性](#功能特性)
- [下载与安装](#下载与安装)
- [快速开始](#快速开始)
- [系统要求](#系统要求)
- [从源码构建](#从源码构建)
- [项目结构](#项目结构)
- [协议扩展](#协议扩展)
- [已知限制](#已知限制)
- [路线图](#路线图)
- [许可证](#许可证)
- [致谢](#致谢)

## 简介

Moonlight For PC 是面向 Windows 的 Moonlight 客户端实现，用于连接运行
[Sunshine](https://github.com/LizardByte/Sunshine) 的主机进行低延迟串流。

**推荐服务端**：

| 服务端 | 推荐度 | 说明 |
|---|---|---|
| [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine) | **首选** | 本项目的全部扩展能力（PyroWave、动态分辨率、剪贴板、显示缩放、性能指标）都以它为准开发；PyroWave 只有它支持 |
| [LizardByte Sunshine](https://github.com/LizardByte/Sunshine) | 可用 | 标准 Moonlight 协议，基础串流、配对、应用列表正常；PyroWave 等实验特性不可用 |
| NVIDIA GameStream | 兼容 | 老版本主机端协议，功能受限（无动态分辨率、无剪贴板同步） |

- **界面层**：WinUI 3（Windows App SDK 1.7），原生 Mica / Acrylic 材质、系统标题栏深色适配、卡片式电脑与应用列表；
- **渲染层**：独立的原生 Win32 窗口承载视频（D3D11VA 硬解 + D3D11 纹理上屏），避免 XAML 合成开销，保证延迟与稳定性；实验性的 PyroWave 路径支持 Vulkan 解码结果零拷贝进 D3D11 共享纹理；
- **会话层**：复用 [`moonlight-common-c`](https://github.com/moonlight-stream/moonlight-common-c)，支持动态分辨率、剪贴板同步等扩展能力；
- **分发形式**：自包含可执行文件，已内置 Windows App SDK 运行时，安装后无需额外依赖。

## 功能特性

### 串流

| 能力 | 说明 |
|---|---|
| 视频解码 | H.264 / HEVC / AV1，D3D11VA 硬件解码 + 软件回退 |
| HDR | HDR10（PQ）与 HLG：10-bit 交换链 + BT.2020/PQ 输出；SDR 内容自动 SDR→PQ（203 nits 参考白），HLG 走反 OETF→线性→PQ，HDR10 直出；性能浮窗显示当前 HDR 格式；**全屏 / 切换窗口 / 最大化不再闪白**（1.1.73） |
| PyroWave（实验） | 帧内编码实验路径，**需要 Foundation Sunshine**；解码器输出直接上屏，GPU 零拷贝（Y/Cb/Cr 三张共享纹理，Vulkan → D3D11）**默认启用**，想强制走 CPU 回读设 `ML_PYROWAVE_GPU=0`；主机颜色契约不满足 HDR 时自动降级 SDR 并提示 |
| 音频 | Opus 解码 → WASAPI 共享模式输出 |
| 分辨率 | 运行时动态切换（`0x5506`），可单独调整码率而不重连 |
| 画面 | 保持宽高比、黑边填充窗口材质、窗口 / 全屏切换 |
| 输入 | 键盘、鼠标（绝对 / 相对两种模式、自动指针锁定、滚轮、灵敏度、左右键交换） |
| 光标 | 本地光标模式（主机推送形状）与视频内合成两种方式 |
| 剪贴板 | 文本、图片、**文件**双向同步（`0x5508`）：文件走虚拟剪贴板（`FileGroupDescriptorW` + 延迟 `FileContents`），**粘贴时才开始传输**；保留目录结构；单批默认上限 1 GB（可调，超限提示“文件大小超过设定值（xxxMB），将不会复制”）；成功提示可关闭 |
| 文件传输 | 主机 ⇄ 客户端双方向：主机复制的文件在客户端粘贴（延时拉取 + 系统复制窗口），客户端复制的文件在主机粘贴（kind 4 offer + kind 5 分块回传）；需要 Foundation Sunshine 与 Panel agent |

| 触控 | 多点触控：`WM_TOUCH` + `WM_POINTER*` 双路径上报（坐标按视频区归一化） |
| 非标准端口 | RTSP / 视频 / 控制 / 音频端口全部按主机返回解析，HTTPS 端口按 HTTP 端口 −5 推导；同 IP 不同端口的多个主机可共存 |
| 多地址 | 同一台电脑可同时记录多个地址（换了 IP 或又加了域名时**不覆盖原地址**）：在线探测与连接并行尝试，任意一个可达就能连；换地址不会要求重新配对（1.1.74） |
| 主机证书 pinning | 配对时记录主机证书 SHA-256，之后每个请求校验证书，未 pin 一律拒绝（仅配对阶段放行），防止连到同域名下未配对的另一台机器 |
| 降级提示 | 硬件解码回退软解、PyroWave GPU 回退、HDR 降级等事件显示为画面中下方胶囊提示（淡入淡出、不压暗画面） |
| 性能浮窗 | FPS / 码率 / 网络延迟 / 丢包 / 解码耗时，位置与透明度可调 |
| 帧率 | 设置值即向主机请求值（不再映射/留余量）；上限 500 fps，预设含 144/165/180/240/360；native 专用渲染线程按目标 fps 泵帧，不再受 UI 线程 60fps 限制 |
| 断线重连 | 拔网线后 **1.5 秒**内判定断线并弹遮罩（不等 MLC 的 10 秒 TCP 超时）；网络恢复后画面一到即收遮罩；重连**不再定格绿帧**（关键帧门控 + 解码器 flush + SRV 重建）；主机侧建议配 `minimum_fps_target` 才跑满设定帧率 |

### 界面

- 四种窗口材质：Mica / Mica Alt / Acrylic / 纯色，主窗口与串流窗口保持一致；
- 系统标题栏 + 内容延伸，窗口边框跟随系统深色主题；
- 开屏过渡、页面切换动画（按 Windows 官方 Page Refresh 规范实现）；
- 电脑页与应用页统一的刷新按钮与在线状态探测；
- 配对流程（PIN + 客户端证书）、应用列表与封面、远程结束运行中的应用；
- 已配对主机再次添加时沿用配对身份、把新地址**追加**为备选地址，不再重复配对；
- 单实例启动：重复启动直接激活已运行窗口；
- 设置页支持鼠标滚轮、拖条与触屏拖动（带惯性）；
- Wake-on-LAN 远程唤醒。

### 安装与维护

- 自研深色分栏安装器：可自定义安装路径、已安装时自动带出原路径；
- 检测到程序运行中时提示是否关闭后继续；
- 分阶段安装进度（解压 / 注册表 / 快捷方式 / 卸载信息）；
- 完成后按钮切换为「打开 / 关闭」，无多余弹窗；
- 日志统一写 `%LOCALAPPDATA%\MoonlightForPC`（`app.log` / `decoder.log` / `childdiag.log` 等），
  安装目录（Program Files）不再产生日志文件；
- 支持静默安装与命令行卸载（见下）。

## 下载与安装

前往 [Releases](https://github.com/Apkeniqo/Moonlight-WinUI/releases/latest) 下载
`MoonlightForPC-Setup-<version>.exe`，双击安装。

> 安装包为自签名证书，Windows SmartScreen 可能提示，选择「仍要运行」即可。

静默安装与卸载：

```powershell
# 静默安装到默认路径
MoonlightForPC-Setup-1.1.79.exe /silent

# 静默安装到指定路径
MoonlightForPC-Setup-1.1.79.exe /silent /dir="D:\Apps\Moonlight For PC"

# 卸载
& "C:\Program Files\Moonlight For PC\Uninstall.exe" /uninstall
```

## 快速开始

> 主机端推荐 [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine)（见上方对比表）。

1. 在**主机**上安装并启动 Sunshine，添加需要串流的应用；
2. 打开 Moonlight For PC → 点击「配对电脑」→ 输入主机 IP；
3. 主机端 Sunshine 面板会显示 4 位 PIN，填入客户端完成配对；
4. 在电脑页确认主机在线 → 进入主机详情页 → 选择应用开始串流；
5. 串流中把鼠标移到画面右上角唤出齿轮菜单，或使用性能浮窗观察指标。

## 系统要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 1809+ / Windows 11（x64） |
| 显卡 | 支持 D3D11VA 硬解的 GPU（HEVC / AV1 需硬件支持）；PyroWave 需要 Vulkan 1.1+ 的设备 |
| 磁盘 | 约 200 MB |
| 网络 | 局域网千兆有线优先；无线建议 5GHz / Wi-Fi 6 |

客户端为自包含发布，**无需**安装 .NET 运行时或 Windows App SDK 运行时。

## 从源码构建

### 环境

- Visual Studio 2022+（.NET 桌面开发 + 使用 C++ 的桌面开发 + Windows SDK）
- .NET 8 SDK
- CMake（编译 `moonlight-common-c` 时使用，VS 安装目录自带）
- PyroWave（可选，实验性帧内编码）：源码树放到仓库同级的 `_pyrowave`，或从 CI 依赖包解压；不装也能构建（`build-native.bat` 需要它，见下方 CI 说明）

### 1. 编译原生层

```bat
cd native
build-mlc.bat         :: moonlight-common-c + enet → native/mlc-build
build-native.bat      :: mlrender.dll（必须在上一步之后执行）
build-pairtls.bat     :: pairtls.dll（OpenSSL HTTPS 客户端）
```

### 2. 编译主程序

也可以直接跑仓库根的 `build.bat`（自动查找 VS 的 MSBuild，`-restore` 全量编译）。

> 必须使用 Visual Studio 自带的 MSBuild；`dotnet build` 缺少 PriGen 任务，会报 `MSB4062`。

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    -restore MoonlightWinUI.csproj /p:Configuration=Debug /p:Platform=x64
```

### 3. 生成安装包

```powershell
# 全量清理 → 编译 → 打包（自动读取 VERSION 文件）
powershell -ExecutionPolicy Bypass -File tools\package-release.ps1
```

产物输出到 `dist\MoonlightForPC-Setup-<version>.exe`。

### 4. GitHub Actions（CI）

推送到 `main` 或手动触发 `build` workflow 即可在云端完整构建：

```text
.github/workflows/build.yml
  checkout → .NET 8 → 下载 PyroWave 依赖 → build-mlc.bat
  → build-native.bat → package-release.ps1 → 上传安装包 artifact
```

PyroWave 的源码与 Granite 子模块体积很大，不放进仓库。CI 从 release tag
`pyrowave-deps-v1` 下载 `pyrowave-deps.zip`（头文件 + 预编译静态库），解压到仓库同级的
`_pyrowave` 目录后构建。改了 PyroWave 版本时用脚本重新生成依赖包：

```powershell
pwsh -File tools\bundle-pyrowave-deps.ps1   # 产物：dist\pyrowave-deps.zip
```

再把新包替换到 `pyrowave-deps-v1` 这个 release 的 asset 上。

## 项目结构

```
MoonlightWinUI (C# / WinUI 3)
├── App.xaml(.cs)          应用入口、单实例互斥、Splash 与窗口启动
├── .github/workflows/     GitHub Actions 构建流水线
├── src/
│   ├── Windows/           主窗口、串流窗口、控制面板
│   ├── Net/               主机 HTTP 与配对（HostApi / Pairing / NativeTls / HostStore / WakeOnLan）
│   ├── Streaming/         串流封装与设置（VideoSurface / StreamSettings / GamepadInput / ScreenInfo）
│   ├── Ui/                应用卡片与布局面板（FluentCard / HorizontalGridPanel / AdaptiveWrapPanel）
│   └── Interop/           Win32 输入与窗口子类化
├── tools/
│   ├── installer/         安装器（单文件 exe，内嵌应用包）
│   ├── package-release.ps1        全量清理 + 编译 + 打包
│   └── bundle-pyrowave-deps.ps1   生成 CI 用的 PyroWave 依赖包
├── docs/                  开发文档（HANDOFF / CARD-LAYOUT / PROGRESS）与截图
└── native/
    ├── mlrender.cpp       D3D11 解码、纹理上屏、子窗口与输入（含触控/鼠标转发）
    ├── mlsession.cpp      moonlight-common-c 会话封装、扩展消息
    ├── mlaudio.cpp        Opus 解码 + WASAPI 播放
    ├── streamwin.cpp      Win32 串流窗口（标题栏、全屏、比例、材质、重连遮罩）
    ├── hud.cpp            性能浮层
    ├── perfcard.cpp       性能卡片浮窗
    ├── pairtls.cpp        OpenSSL HTTPS 请求（配对 / 剪贴板）
    └── third_party/       第三方依赖（moonlight-common-c、FFmpeg 头文件等）
```

## 协议扩展

| 消息 | 用途 |
|---|---|
| `0x5506` | 动态参数（分辨率、码率、HDR 白点） |
| `0x5507` | 分辨率变更通知（主机 → 客户端，触发解码器重建） |
| `0x5508` | 剪贴板同步（文本 / PNG / blob 引用） |
| `VIDEO_FORMAT_PYROWAVE`（`0x00010000`） | 实验性 PyroWave 帧内编码，SDP 用 `x-ss-pyrowave.*` 属性协商（协议版本 / 码流版本 / 载荷版本 / 能力位 / 最大包长） |

HTTP 侧接口：

| 接口 | 用途 |
|---|---|
| `GET /serverinfo`（47989） | 主机信息、配对状态 |
| `GET /applist`（47984，需客户端证书） | 应用列表与封面 |
| `POST /api/v1/clipboard/blob` | 剪贴板上传图片 |
| `GET /api/v1/clipboard/blob/<id>` | 剪贴板下载图片 |
| `POST /display-scale` | 主机显示缩放调整 |
| `GET /file-transfer/<id>/<index>`（47984，需客户端证书） | 拉取主机复制的文件（支持 `Range` 续传） |
| `POST /file-transfer/chunk/<ticket>`（47984） | 回传客户端复制的文件分块 |

## 已知限制

- **仅支持 Windows x64**；
- **无手柄输入**（XInput / DInput 尚未实现）；
- **无 mDNS 自动发现**，主机需手动添加；
- **麦克风**尚未支持（扬声器输出已支持）；
- **PyroWave GPU 零拷贝默认启用**：想强制走 CPU 回读设环境变量 `ML_PYROWAVE_GPU=0`；
- **系统无 GPU 时不支持**：设备管理器禁用显卡后 D3D 设备无法建立，软件解码即使解出帧也无法上屏；
- **安装包未做代码签名**：SmartScreen 会提示「未知发布者」，选择「仍要运行」即可（正在申请 SignPath / Azure Trusted Signing）；
- **日志在 `%LOCALAPPDATA%\MoonlightForPC`**：安装目录（Program Files）普通权限不可写，从 1.1.75 起不再往那里写日志；
- **多地址**：换 IP 后旧地址会保留为备选，可在「电脑详情」里逐条删除；串流中途断线不会自动切到备选地址（退出重进即可）。
- **文件传输**：需主机为 Foundation Sunshine（含 `file_transfer`）且 `clipboard_sync` 开启、Panel agent 在运行；单批默认上限 1 GB（设置里可改，0 = 不限制）；客户端侧目录结构完整保留，主机端目录取决于 Panel 实现；尚未提供传输面板/取消（粘贴后可点系统复制窗口的取消，或等 Explorer 取消）。
- **设置保存在三个候选位置**：`%LOCALAPPDATA%\MoonlightForPC` → `%TEMP%\MoonlightForPC` → 程序目录，取第一个可写的。

## 路线图

| 功能 | 状态 |
|---|---|
| 代码签名（SignPath / Azure Trusted Signing） | 准备中 |
| 手柄支持（XInput / DInput） | 规划中 |
| HDR 支持（HDR10 / HLG） | **已完成**（1.1.72.1）；HDR 全屏闪白修复（1.1.73） |
| 主机多地址（换 IP / 域名） | **已完成**（1.1.74） |
| 主机证书 pinning | **已完成**（1.1.72.1） |
| mDNS 主机发现 | 规划中 |
| 麦克风支持 | 规划中 |

## 许可证

本项目遵循 **GNU General Public License v3.0**，详见 [LICENSE](LICENSE)。

内置的 `moonlight-common-c`、FFmpeg、OpenSSL 等组件分别遵循其原有许可证。

## 致谢

- [moonlight-common-c](https://github.com/moonlight-stream/moonlight-common-c) — 会话协议库
- [Sunshine](https://github.com/LizardByte/Sunshine) — 主机端实现
- [moonlight-qt](https://github.com/moonlight-stream/moonlight-qt) — 桌面客户端参考
- [moonlight-vplus](https://github.com/qiin2333/moonlight-vplus) — 协议扩展与触摸实现参考
