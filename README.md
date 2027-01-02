<div align="center">

# Moonlight for Windows

**Windows 上的 Moonlight / Sunshine 串流客户端**
WinUI 3 界面 + 原生 Win32 渲染窗口

![version](https://img.shields.io/badge/version-2027.01.02.0002-blue)
![platform](https://img.shields.io/badge/platform-Windows%20x64-lightgrey)
![runtime](https://img.shields.io/badge/runtime-.NET%208%20%2F%20WinUI%203-purple)
![license](https://img.shields.io/badge/license-GPLv3-green)
[![CI build](https://github.com/Apkeniqo/Moonlight-WinUI/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/Apkeniqo/Moonlight-WinUI/actions/workflows/build.yml)

[下载安装包](https://github.com/Apkeniqo/Moonlight-WinUI/releases/latest) · [问题反馈](https://github.com/Apkeniqo/Moonlight-WinUI/issues) · [更新日志](https://github.com/Apkeniqo/Moonlight-WinUI/releases)

**简体中文** | [English](README.en.md)

</div>

---

## 目录

- [简介](#简介)
- [最近更新](#最近更新)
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

Moonlight for Windows 是面向 Windows 的 Moonlight 客户端实现，用于连接运行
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

## 最近更新

### 2027.01.02.0002（正式版）

本版汇总上一正式版 **1.1.87** 以来的更新，重点改进虚拟剪贴板的文件传输与界面语言。

- **虚拟剪贴板文件**：支持多个文件和文件夹，保留名称、目录结构与长度；按请求偏移定位回读，读满声明长度后释放底层流，后续回读按需重新打开或跳读。清单不完整、同名冲突、源文件不可读或已不存在、发送失败时整批拒绝并提示，不再静默漏发其中一部分。
- **传输校验**：客户端回传分块时，若源文件大小或修改时间已变化、读取不足或偏移越界，明确返回错误；下载响应支持分块（chunked）跨包增量解析，截断、格式错误或长度不符不再当作成功。
- **轮询与处理**：发出文件清单后短期加快剪贴板轮询，观察到分块请求或分块仍在处理时保持快速，请求在有界队列中后台处理，空闲后恢复保守间隔；不承诺传输速度或断点续传。收到主机文件清单后不再固定忽略本地剪贴板 4 秒，改为按剪贴板序号只跳过本程序自身写入的回声。
- **界面语言**：设置页可选跟随系统、简体中文、繁體中文、English、日本語；默认跟随系统显示语言，其他语言回退英文。
- **版本与名称**：版本号采用北京时间 `yyyy.MM.dd.xxxx`，本版为 `2027.01.02.0002`；应用、安装器及系统快捷方式统一更名为 **Moonlight for Windows**，安装包文件名保持 `MoonlightForPC-Setup-<version>.exe`。

### 2026.12.31.0001（本地构建）

版本号改为北京时间 `yyyy.MM.dd.xxxx`，每天从 `0001` 开始。打包自动编号，普通编译不变。

### 1.1.88（本地开发版）

应用、安装器及系统快捷方式统一更名为 **Moonlight for Windows**。

### 1.1.87（正式版）

- **鼠标设置**：修复「交换鼠标左右键」和「反转滚轮方向」在原生串流窗口中不生效的问题。全局默认会话可实时调整；使用命名预设时，以预设中的选项为准。
- **光标捕获**：支持自动、强制和禁止捕获。原生窗口使用 Raw Input 读取相对位移，切出窗口时释放光标，减少从游戏菜单恢复时的视角跳动。按 `Ctrl+Alt+Shift` 加 `Q` 释放并暂停捕获、`L` 强制捕获、`A` 恢复自动，仅影响本次串流。
- **卡片**：已配对电脑可跨行拖动排序，松手后保存。应用列表可滚动的一侧改为透明渐隐，取消高斯模糊。

### 1.1.83（正式版）

本次正式版汇总上一正式版 **1.1.80** 以来的全部更新：

- **命名串流预设**：设置页可把当前串流参数保存为命名预设并管理；电脑应用页可为每台电脑选择「全局默认」或已有预设，下次开始新串流生效。串流中的临时调整只影响当前会话，不覆写预设或全局默认；端口、证书、日志、主题与卡片布局不存入预设。
- **设置与界面**：设置页新增分类短横线导航，随滚动高亮当前分类并可点击跳转，滚轮与触控滚动带惯性；应用页横向滚动时，卡片边缘按实际可滚余量渐隐与高斯模糊；最大化（非全屏）时视频与状态遮罩避开标题栏按钮。
- **只恢复原应用**：仅明确的网络中断才自动重连，且只恢复仍在运行的原应用，不重启或切换应用；主机通知退出、主机或应用错误、明确拒绝及服务停止不重连。
- **HDR / SDR 与 Main10**：修正 BT.2020/PQ 与 BT.709/SDR 的 YCbCr 范围、色度中心及色彩矩阵，补齐 HLG 的 BT.2100 OOTF，修复 PyroWave 三平面未更新 HDR 参数和 SDR→PQ 色域转换；按帧同步 HDR 状态并移除伪造的静态元数据。HEVC Main10 软解按 P010 上屏并与 HDR 输出共用管线；修复多屏目标显示器、交换链失败、软解 10-bit 与持久设置隔离。目标显示器未开 HDR 或编码不支持时，本次会话降级 SDR，不改持久设置。
- **统一手柄设置与高级反馈**：Xbox / DualSense 分项开关合并为统一「启用手柄」开关（旧配置任一开启即视为开启，下次串流生效）。灯光（LED）、体感与电量上报按真实设备能力提供；自适应扳机仅用于真实 DualSense / DualSense Edge 且 DS5 身份有效的会话，灯光转发不等于扳机已发送或生效。
- **USB 原始 PCM 触觉（实验性）**：仅真实 DualSense / DualSense Edge 经 USB 连接、四声道 48 kHz 音频端点匹配就绪且完成能力协商时可用；需游戏输出对应触觉并配合 Foundation Sunshine 原生 DualSense 组件。蓝牙无原始 PCM，仅普通马达回退；高级手柄能力不宣称已完成实机验证。

**使用方法**

1. **预设**：在设置页调好串流参数后点「保存为预设」，用「管理预设」重命名、覆盖或删除；进入电脑的应用页，在顶部「预设」下拉框选「全局默认」或已有预设，下次开始串流生效。
2. **设置与手柄**：设置页右侧的短横线可点击跳转。串流前在设置页打开「启用手柄」，按需选择虚拟手柄类型（自动识别 / Xbox 360 / DS4 / DS5）；DualSense 高级能力需主机安装对应组件，具体表现取决于设备、主机与游戏支持。
3. **HDR**：在设置页选择 HDR10（PQ）或 HLG；主机需支持 HEVC Main10，并在 Windows 中为当前显示器开启 HDR。条件不满足时本次使用 SDR，已保存的偏好不变。

### 1.1.80（已发布）

本次发布聚焦**手柄支持**：

- **最多 4 个手柄槽**：串流时自动识别并接入最多 4 个手柄，分配空闲槽位；串流中可随时插拔（热插拔），拔出即释放槽位，槽满时被忽略的新设备会在槽位空出后自动重试。
- **Xbox 与 PlayStation 手柄**：支持 Xbox / XInput 兼容手柄，以及 DualSense、DualShock 等 PlayStation 手柄。转发按键、摇杆与扳机；回传左右马达震动（设备支持时含扳机马达），带触控板的 PlayStation 手柄上报触控板（DualSense 最多双指），实际能力取决于设备与主机支持。
- **失焦只发中立**：串流窗口不在前台时，手柄输入强制中立（按键/扳机归零、摇杆居中、触摸 CANCEL、停震）；回到串流窗口后立即恢复真实输入与最新震动。
- **可靠的会话生命周期**：每次开始串流、重连或按新参数重启前都会重新枚举手柄并把启动位图交给主机（用于 `/launch` 与 `/resume`）；停止或退出前先挂起并清空状态、停止震动，旧会话的输入与震动不会残留到下一轮。演示流不启用手柄。
- **设置开关**：设置页新增「Xbox 手柄」「DualSense 手柄」开关，默认开启，下次开始串流生效（DualSense 开关同时覆盖 DualShock 等 PlayStation 手柄）。
- **不影响串流**：串流中未接手柄可随时热插拔接入；只有 SDL 初始化失败才禁用手柄输入，视频与键鼠照常。

> 未提供：自适应扳机 / 触觉反馈、陀螺仪与 DualSense PCM 音频触觉。

### 1.1.79.57（旧版）

相较上一正式版 **1.1.78.1**（并包含上次推送 **1.1.79.10** 之后的修复），该版本主要更新如下：

- **局域网设备发现**：电脑页主动查询 mDNS（`_nvstream._tcp` / `_moonlight._tcp`），排除本机地址并列出待配对设备；点击设备带入地址和端口，继续走显式 PIN 配对。
- **共享配对身份保护**：删除电脑或取消配对不再删除共享证书、私钥或设备 ID；凭据只有一个权威目录，旧版凭据整组校验后安全迁移，禁止证书、私钥与设备 ID 跨世代混用。
- **证书校验与故障分类**：TLS 主机指纹按请求和线程隔离，按实际目标端口精确查找；网络/TLS 异常、缺少指纹、指纹不匹配与真正的主机 `401` 分开处理，不再把网络故障当作未配对。修复多主机并发串用指纹、自动启动/同名域名选错端口的问题，并移除硬编码设备 ID 和日志中的明文 PIN。
- **串流与重连稳定性**：新增原生专用渲染线程，解除高帧率下 UI 泵帧限制，帧率上限提高到 500 fps；完善关键帧门控、解码器刷新、交换链与 PyroWave 共享纹理生命周期，减少重连后绿幕、绿条、全屏模糊、fps 归零和停流卡死。断网、恢复与遮罩状态分离，连续恢复判定更可靠，重连达 5 次上限后立即结束并提示。
- **分辨率与码率热切换**：分辨率仅通过控制流热切换，需确认新尺寸已收到有效帧才保存；失败保持当前串流，不再回退到重连。切换期间暂停停滞判定，修复切换时误重连和停流卡死；码率请求串行合并，以主机回执显示成功或失败，不再把未确认的请求写成成功。
- **窗口与交互**：串流窗口在材质和黑帧就绪后才首次显示，减少启动白闪；修复电脑卡片悬浮时被滚动区域裁切，控制面板待应用状态与失败提示保持一致。

## 功能特性

### 串流

| 能力 | 说明 |
|---|---|
| 视频解码 | H.264 / HEVC / AV1，D3D11VA 硬件解码 + 软件回退 |
| HDR | HDR10（PQ）与 HLG：10-bit 交换链 + BT.2020/PQ 输出；SDR 内容自动 SDR→PQ（203 nits 参考白），HLG 走反 OETF→线性→PQ，HDR10 直出；性能浮窗显示当前 HDR 格式；**全屏 / 切换窗口 / 最大化不再闪白**（1.1.73） |
| PyroWave（实验） | 帧内编码实验路径，**需要 Foundation Sunshine**；解码器输出直接上屏，GPU 零拷贝（Y/Cb/Cr 三张共享纹理，Vulkan → D3D11）**默认启用**，想强制走 CPU 回读设 `ML_PYROWAVE_GPU=0`；按实际收到的传输信息选择渲染路径，不因一般连接失败或超时自行重启 |
| 音频 | Opus 解码 → WASAPI 共享模式输出 |
| 分辨率 | 运行时动态切换（`0x5506`），可单独调整码率而不重连 |
| 画面 | 保持宽高比、黑边填充窗口材质、窗口 / 全屏切换 |
| 输入 | 键盘、鼠标（绝对 / 相对两种模式、自动指针锁定、滚轮、灵敏度、左右键交换） |
| 手柄 | 最多 4 槽，支持 Xbox / PlayStation（DualShock、DualSense）：按键、摇杆、扳机、震动回传、触控板；失焦发中立、可热插拔；设置页为统一「启用手柄」开关（下次串流生效）；SDL 初始化失败才禁用输入，不影响串流。高级反馈按真实设备能力：自适应扳机（仅真实 DualSense / DualSense Edge 且 DS5 身份有效）、LED、体感、电量上报；USB 四声道 48 kHz 原始 PCM 触觉为实验性，需实体端点匹配就绪并配合游戏与 Foundation Sunshine 原生 DualSense 组件，蓝牙无原始 PCM；灯光转发不等于扳机已发送或生效，不宣称实机验证 |
| 光标 | 本地光标模式（主机推送形状）与视频内合成两种方式 |
| 剪贴板 | 文本、图片、**文件**双向同步（`0x5508`）：文件走虚拟剪贴板（`FileGroupDescriptorW` + 延迟 `FileContents`），**粘贴时才开始传输**；支持多个文件与文件夹，保留名称、目录结构与长度，按偏移回读并校验截断；清单不完整、同名冲突、源不可读或已不存在时整批拒绝并提示；单批默认上限 1 GB（可调，超限提示“文件大小超过设定值（xxxMB），将不会复制”）；成功提示可关闭 |
| 文件传输 | 主机 ⇄ 客户端双方向：主机复制的文件在客户端粘贴（延时拉取 + 系统复制窗口），客户端复制的文件在主机粘贴（kind 4 offer + kind 5 分块回传）；下载响应支持分块（chunked）跨包解析，截断或长度不符按失败处理，回传时源文件变化、偏移越界或读取不足明确返回错误；发出清单后及分块处理期间加快剪贴板轮询，请求在有界队列中后台处理；不承诺传输速度或断点续传；需要 Foundation Sunshine 与 Panel agent |
| 触控 | 多点触控：`WM_TOUCH` + `WM_POINTER*` 双路径上报（坐标按视频区归一化） |
| 非标准端口 | RTSP / 视频 / 控制 / 音频端口全部按主机返回解析，HTTPS 端口按 HTTP 端口 −5 推导；同 IP 不同端口的多个主机可共存 |
| 多地址 | 同一台电脑可同时记录多个地址（换了 IP 或又加了域名时**不覆盖原地址**）：在线探测与连接并行尝试，任意一个可达就能连；换地址不会要求重新配对（1.1.74） |
| 主机证书 pinning | 按主机地址和 HTTP 端口保存服务器证书 SHA-256；每次 HTTPS 请求独立严格校验，缺指纹或指纹不匹配一律失败关闭。PIN 验证过的服务器证书用于配对收尾，不会被任意未固定证书替代 |
| 配对身份保护 | 客户端证书、私钥与设备 ID 共用一份身份；完整校验旧版凭据后整组迁移，原子写入并保护已有身份。删除一台电脑、取消配对或网络失败都不再轮换共享身份；串流和 HTTP 请求统一使用稳定设备 ID |
| 降级提示 | 硬件解码回退软解、PyroWave GPU 回退、HDR 降级等事件显示为画面中下方胶囊提示（淡入淡出、不压暗画面） |
| 性能浮窗 | FPS / 码率 / 网络延迟 / 丢包 / 解码耗时，位置与透明度可调 |
| 帧率 | 设置值即向主机请求值（不再映射/留余量）；上限 500 fps，预设含 144/165/180/240/360；native 专用渲染线程按目标 fps 泵帧，不再受 UI 线程 60fps 限制 |
| 断线重连 | 收包静默 **1.5 秒**时先静默探测，不显示遮罩（不等 MLC 的 10 秒 TCP 超时）；确认重连后才显示遮罩；有网络中断证据才重连，且仅恢复仍在运行的原应用，不重启或切换应用；连接存活并连续两拍收到新包、解出新帧后恢复，最多重试 5 次；重建时做关键帧门控、解码器 flush 与交换链/PyroWave 资源重建，修复重连绿幕、绿条和停流卡死；主机侧建议配 `minimum_fps_target` 才跑满设定帧率 |

### 界面

- 四种窗口材质：Mica / Mica Alt / Acrylic / 纯色，主窗口与串流窗口保持一致；
- 系统标题栏 + 内容延伸，窗口边框跟随系统深色主题；
- 开屏过渡、页面切换动画（按 Windows 官方 Page Refresh 规范实现）；
- 电脑页与应用页统一的刷新按钮与在线状态探测；
- 局域网设备主动发现：进入电脑页自动发送 mDNS 查询（同时支持 `_nvstream._tcp` / `_moonlight._tcp`），排除本机所有网卡地址；未配对电脑并入电脑页统一列表（电脑图标上覆盖同等大小的锁），点击即带入地址与端口走现有 PIN 配对流程；已配对设备换了地址时提示更新，不自动信任或写入主机列表；
- 配对流程（PIN + 客户端证书）、应用列表与封面、远程结束运行中的应用；网络故障、指纹异常与真正的主机 `401` 分开处理，已知主机缺指纹或指纹异常时需用户显式确认后走 PIN 修复；
- 已配对主机再次添加时沿用配对身份、把新地址**追加**为备选地址，不再重复配对；
- 单实例启动：重复启动直接激活已运行窗口；
- 设置页支持鼠标滚轮、拖条与触屏拖动（带惯性）；
- 串流预设：设置页可把当前串流参数保存为命名预设并管理；应用页可为每台电脑选择「全局默认」或已有预设，下次新串流生效；串流菜单中的临时调整不覆写使用中的命名预设或全局默认；端口、证书、日志、主题与卡片布局不存入预设；
- 界面语言可选跟随系统、简体中文、繁體中文、English、日本語（默认跟随系统，其他语言回退英文）；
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

自 v2027.01.02.0002 起，应用更名为 **Moonlight for Windows**，安装包文件名保持不变。新安装默认使用新名称作为目录名，覆盖升级沿用原安装目录，保留配对、设置和预设。卸载时请使用实际安装路径。

> 安装包**未做代码签名**（Authenticode 状态为 `NotSigned`），Windows 可能提示未知发布者或显示 SmartScreen 警告。请只从本仓库 Releases 页面下载，并核对发布方给出的校验值：可用 `Get-FileHash .\MoonlightForPC-Setup-2027.01.02.0002.exe -Algorithm SHA256` 计算 SHA-256 后与发布方公布的校验值比对；来源或校验值不符时请不要运行。

静默安装与卸载：

```powershell
# 静默安装到默认路径
MoonlightForPC-Setup-2027.01.02.0002.exe /silent

# 静默安装到指定路径
MoonlightForPC-Setup-2027.01.02.0002.exe /silent /dir="D:\Apps\Moonlight for Windows"

# 卸载
& "C:\Program Files\Moonlight for Windows\Uninstall.exe" /uninstall
```

## 快速开始

> 主机端推荐 [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine)（见上方对比表）。

1. 在**主机**上安装并启动 Sunshine，添加需要串流的应用；
2. 打开 Moonlight for Windows → 电脑页的统一列表会显示已配对电脑和同一局域网内发现的电脑；未配对电脑的图标上覆盖着同等大小的锁，点击它即可进入配对，也可以点「配对电脑」手动输入主机 IP；
3. 客户端会显示 4 位 PIN，请在主机端的 Sunshine 网页界面输入该 PIN 完成配对；
4. 在电脑页确认主机在线 → 进入主机详情页 → 选择应用开始串流；
5. 串流中把鼠标移到画面右上角唤出齿轮菜单，或使用性能浮窗观察指标。

## 系统要求

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 1809+ / Windows 11（x64） |
| 显卡 | 支持 D3D11VA 硬解的 GPU（HEVC / AV1 需硬件支持）；PyroWave 需要 Vulkan 1.1+ 的设备 |
| 磁盘 | 约 200 MB |
| 网络 | 局域网千兆有线优先；无线建议 5GHz / Wi-Fi 6 |
| 手柄（可选） | Xbox / XInput 兼容手柄，或 PlayStation 手柄（DualShock / DualSense），最多 4 个 |

客户端为自包含发布，**无需**安装 .NET 运行时或 Windows App SDK 运行时。

## 从源码构建

### 环境

- Visual Studio 2022+（.NET 桌面开发 + 使用 C++ 的桌面开发 + Windows SDK）
- .NET 8 SDK
- CMake（编译 `moonlight-common-c` 时使用，VS 安装目录自带）
- PyroWave（构建原生层所需，实验性帧内编码）：源码树默认位于本仓库的 `deps\pyrowave`，可从 CI 使用的依赖包解压，也可以用 `PYROWAVE_ROOT` 指向已有源码树；缺少源码树时 `build-native.bat` 会失败并停止

### 1. 编译原生层

```bat
cd native
build-mlc.bat         :: moonlight-common-c + enet → native/mlc-build
build-native.bat      :: mlrender.dll（必须在上一步之后执行，最后自动调用 build-pairtls.bat）
build-pairtls.bat     :: pairtls.dll（可单独重建；OpenSSL HTTPS 客户端）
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

推送到 `main`、推送版本标签 `v*`，或手动触发 `build` workflow 即可在云端完整构建：

```text
.github/workflows/build.yml
  checkout → .NET 8 → 下载 PyroWave 依赖 → build-mlc.bat
  → build-native.bat → package-release.ps1 → 上传安装包 artifact
```

- **`main` 或手动触发**：编译原生层、WinUI 应用和安装器，上传 `MoonlightForPC-Setup` Artifact（不自动创建 Release）；
- **`v*` 版本标签**：执行同一套构建并上传 Artifact，随后用 `docs/RELEASE_NOTES.md` 作为正文发布或更新对应的 GitHub Release；
- 构建状态以上方 CI 徽章和 [Actions 运行记录](https://github.com/Apkeniqo/Moonlight-WinUI/actions/workflows/build.yml) 为准；Artifact 由 GitHub 保留，到期后需重新构建。

PyroWave 的源码与 Granite 子模块体积很大，不纳入版本控制。CI 从 release tag
`pyrowave-deps-v1` 下载 `pyrowave-deps.zip`（头文件 + 预编译静态库），解压到仓库内的
`deps\pyrowave` 目录后构建。改了 PyroWave 版本时用脚本重新生成依赖包：

```powershell
pwsh -File tools\bundle-pyrowave-deps.ps1   # 产物：dist\pyrowave-deps.zip
```

再把新包替换到 `pyrowave-deps-v1` 这个 release 的 asset 上。

### 5. 自动化手柄回归（可选）

无需真实手柄，使用 SDL3 虚拟摇杆驱动生产输入路由和震动回传，隔离运行 38 个用例：

```powershell
dotnet run --project tools\GamepadTests\GamepadTests.csproj -c Release
```

该测试独立于应用构建；详细的隔离方式、覆盖范围和断言说明见 [`tools/GamepadTests/README.md`](tools/GamepadTests/README.md)。

## 项目结构

```
MoonlightWinUI (C# / WinUI 3)
├── App.xaml(.cs)          应用入口、单实例互斥、Splash 与窗口启动
├── .github/workflows/     GitHub Actions 构建流水线
├── src/
│   ├── Windows/           主窗口、串流窗口、控制面板
│   ├── Net/               主机 HTTP 与配对（HostApi / Pairing / NativeTls / HostStore / WakeOnLan）
│   ├── Streaming/         串流封装与设置（VideoSurface / StreamSettings / GamepadInput / SdlGamepad / GamepadRouter / GamepadBridge / ScreenInfo）
│   ├── Ui/                应用卡片与布局面板（FluentCard / HorizontalGridPanel / AdaptiveWrapPanel）
│   └── Interop/           Win32 输入与窗口子类化
├── tools/
│   ├── installer/         安装器（单文件 exe，内嵌应用包）
│   ├── GamepadTests/       虚拟 Xbox / DualSense 手柄回归（不接触真实设备）
│   ├── GamepadBridgeTests/ 原生手柄桥接的离线导出与边界检查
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
| `0x5508` | 剪贴板同步（文本 / PNG / blob 引用 / 文件 offer 与分块请求） |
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
- **手柄**：普通震动回传与 DualSense 触控板取决于主机是否支持。自适应扳机（仅真实 DualSense / DualSense Edge 且 DS5 身份有效）、LED、体感与电量上报按真实设备能力提供；USB 四声道 48 kHz 原始 PCM 触觉仅为实验性，须确认实体端点匹配且就绪，并依赖游戏输出及 Foundation Sunshine 原生 DualSense 组件与配套传输配合；蓝牙连接不提供原始 PCM，仅普通马达回退。灯光转发不代表自适应扳机已发送或生效，相关高级能力不宣称已完成实机验证。未接手柄仍可随时热插拔；SDL3 初始化失败才禁用手柄输入，串流照常（设置页的统一「启用手柄」开关可关闭手柄）；
- **局域网发现仅支持常规 IPv4 网络**（不含 `169.254/16` 链路本地地址）；路由器隔离 mDNS 或防火墙拦截 UDP 5353 时发现不到，仍可手动输入地址配对；
- **麦克风**尚未支持（扬声器输出已支持）；
- **PyroWave GPU 零拷贝默认启用**：想强制走 CPU 回读设环境变量 `ML_PYROWAVE_GPU=0`；
- **系统无 GPU 时不支持**：设备管理器禁用显卡后 D3D 设备无法建立，软件解码即使解出帧也无法上屏；
- **安装包未做代码签名**（Authenticode 状态为 `NotSigned`）：Windows 可能提示「未知发布者」或显示 SmartScreen 警告。请只从本仓库 Releases 页面下载并核对发布方给出的校验值，不要忽略来源或校验值不符的警告（正在申请 SignPath / Azure Trusted Signing）；
- **日志在 `%LOCALAPPDATA%\MoonlightForPC`**：安装目录（Program Files）普通权限不可写，从 1.1.75 起不再往那里写日志；
- **多地址**：换 IP 后旧地址会保留为备选，可在「电脑详情」里逐条删除；串流中途断线不会自动切到备选地址（退出重进即可）。
- **文件传输**：需主机为 Foundation Sunshine（含 `file_transfer`）且 `clipboard_sync` 开启、Panel agent 在运行；单批默认上限 1 GB（设置里可改，0 = 不限制）；客户端侧目录结构完整保留，主机端目录取决于 Panel 实现；尚未提供传输面板/取消（粘贴后可点系统复制窗口的取消，或等 Explorer 取消）；传输速度取决于主机、网络与磁盘，不承诺断点续传。
- **设置保存在三个候选位置**：`%LOCALAPPDATA%\MoonlightForPC` → `%TEMP%\MoonlightForPC` → 程序目录，取第一个可写的。

## 路线图

| 功能 | 状态 |
|---|---|
| 代码签名（SignPath / Azure Trusted Signing） | 准备中 |
| 手柄支持（Xbox / PlayStation） | **已完成**（1.1.83）：最多 4 槽，按键 / 摇杆 / 扳机 / 震动回传，DualSense 触控板；统一「启用手柄」开关，按设备真实能力提供自适应扳机 / LED / 体感 / 电量，USB 四声道 48 kHz 原始 PCM 触觉（实验性，不宣称实机验证） |
| HDR 支持（HDR10 / HLG） | **已完成**（1.1.72.1）；HDR 全屏闪白修复（1.1.73） |
| 主机多地址（换 IP / 域名） | **已完成**（1.1.74） |
| 主机证书 pinning | **已完成**（1.1.72.1） |
| mDNS 主机发现 | **已完成**：主动查询 `_nvstream._tcp` / `_moonlight._tcp`，自动列出局域网设备 |
| 麦克风支持 | 规划中 |

## 许可证

本项目遵循 **GNU General Public License v3.0**，详见 [LICENSE](LICENSE)。

内置的 `moonlight-common-c`、FFmpeg、OpenSSL 等组件分别遵循其原有许可证。

## 致谢

- [moonlight-common-c](https://github.com/moonlight-stream/moonlight-common-c) — 会话协议库
- [Sunshine](https://github.com/LizardByte/Sunshine) — 主机端实现
- [moonlight-qt](https://github.com/moonlight-stream/moonlight-qt) — 桌面客户端参考
- [moonlight-vplus](https://github.com/qiin2333/moonlight-vplus) — 协议扩展与触摸实现参考
