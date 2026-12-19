# GamepadTests — 虚拟手柄回归测试

独立、可重复、**不需要任何真实手柄**的回归测试：用仓库自带的 SDL3 虚拟摇杆注入输入，直接驱动
`src/Streaming` 下的真实生产 `GamepadInput.cs` / `SdlGamepad.cs` / `GamepadRouter.cs`，断言发给主机
（`GamepadBridge` 桩）的到达/状态/触摸/反馈调用以及写回虚拟设备的震动。

- 目标框架：`net8.0`，平台 `x64`，控制台程序，无 NuGet 依赖、无反射、无跳过生产的开关。
- 只在 `tools/GamepadTests/` 下新增文件；生产代码零修改。主项目 `MoonlightWinUI.csproj` 的
  `<Compile Remove="tools\**" />` 自动排除本目录。
- `GamepadTests.csproj` 通过 `Exists(...)` 条件**链接**生产三文件（不复制、不改写）：

  | 链接源 | 作用 |
  | --- | --- |
  | `src/Streaming/GamepadInput.cs` | 生产入口：`Prepare/Tick/Suspend/Dispose`、SDL 生命周期 |
  | `src/Streaming/SdlGamepad.cs` | 生产 SDL 采集：按钮位/轴/扳机/能力/触摸/震动/`Sdl3` P/Invoke |
  | `src/Streaming/GamepadRouter.cs` | 生产路由：槽位、Arrival/Send/Touch、失焦中立、重连重报、反馈 |

  三者只依赖 `System.*` 与 `MoonlightWinUI.GamepadBridge`。本工程同名命名空间提供测试桩
  `GamepadBridgeStub.cs`（`internal static class GamepadBridge`），因此不加载 `mlrender.dll`、不联网、
  不连接串流主机。

## 运行

环境：Windows x64、.NET 8 运行时（SDK 可选，测试项目仅需 `dotnet`）、仓库根目录的 `SDL3.dll`。

```powershell
cd "tools\GamepadTests"
dotnet run -c Debug
```

或在仓库根目录：

```powershell
dotnet run --project "tools\GamepadTests\GamepadTests.csproj" -c Debug
```

可选参数（放在 `--` 之后）：

```powershell
dotnet run --project tools\GamepadTests\GamepadTests.csproj -c Debug -- --list
dotnet run --project tools\GamepadTests\GamepadTests.csproj -c Debug -- 触摸板
dotnet run --project tools\GamepadTests\GamepadTests.csproj -c Debug -- --verbose
```

- 位置参数按**用例名/分类子串**过滤；`--verbose` 额外打印每个通过用例收集到的生产日志。
- `dotnet build` 会把仓库根的 `SDL3.dll` 复制到输出目录（`bin\<Config>\net8.0\win-x64\`）。
- 退出码：`0` 全部通过；`1` 有失败用例；`2` 环境前提失败（DLL 缺失/过旧）或无匹配用例。
- 本机实测：38 个用例全部通过，约 4.4 s（含两处真实等待：震动续期 ~2.4 s、热插拔枚举节流 240 ms ×若干）。

## 隔离保证（不触碰用户真实设备）

1. `Program.Main` 第一行（加载 SDL 前）调用 `SdlSession.InstallEnvironment()` 写环境变量：
   - `SDL_JOYSTICK_DIRECTINPUT`、`SDL_JOYSTICK_WGI`、`SDL_JOYSTICK_RAWINPUT`、`SDL_JOYSTICK_HIDAPI`、
     `SDL_JOYSTICK_GAMEINPUT`、`SDL_XINPUT_ENABLED`、HIDAPI 各设备开关等全部 `=0`；视频/音频驱动 `dummy`。
   - `SDL_HIDAPI_IGNORE_DEVICES=0x054c/0x0000,0x045e/0x0000,…`（忽略各手柄厂商 HID 设备）+
     `SDL_HIDAPI_ENUMERATE_ONLY_CONTROLLERS=1`：SDL 的 HIDAPI 驱动总初始化不看 `SDL_JOYSTICK_HIDAPI`，
     而生产 `Sdl3.Initialize` 会把 `SDL_JOYSTICK_ENHANCED_REPORTS=1`（为真实蓝牙 DualSense）；这层忽略列表
     保证即使接着真实 PS5/Xbox 也不会被 HIDAPI 枚举/打开。生产不覆盖该 hint。
2. `SdlSession.EnsureInitialized()` 在每个用例开头用 **`SDL_SetHintWithPriority(..., SDL_HINT_OVERRIDE)`**
   再把上述隔离 hint 固化为 `0`（普通优先级 `SDL_SetHint` 在生产写过 OVERRIDE hint 后会被 SDL 拒绝）。
   生产 `Sdl3.Initialize` 仍会把 `SDL_JOYSTICK_ENHANCED_REPORTS` 与 `SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS`
   设为 `1`——这两个不影响真实设备隔离；用例只断言注入/路由行为，不断言它们恒为 0。
3. 每次枚举都调用 `SDL_IsJoystickVirtual(id)`：**只要 SDL 列表里出现任何非虚拟摇杆，立即抛隔离失败并中止**，
   不会读取、震动或写入真实手柄。每个用例结束时断言可见摇杆数为 0（虚拟设备无泄漏）。
4. 只调用 `SDL_AttachVirtualJoystick` / `SDL_DetachVirtualJoystick` / `SDL_SetJoystickVirtual*` 与查询/回调 API，
   不调用任何 `SDL_Rumble*` 去驱动真实设备；`SDL_RumbleJoystick*` 仅用于自检对“测试自己附加的虚拟设备”触发回调。

> 说明：生产 `Sdl3.Initialize` 不再覆盖 `SDL_JOYSTICK_HIDAPI_PS5` / `SDL_JOYSTICK_RAWINPUT_CORRELATE_XINPUT`
> （早期草稿曾覆盖，最终实现已按 lead 要求只保留 ENHANCED_REPORTS / ALLOW_BACKGROUND_EVENTS）。
> 本测试的隔离配置在两种情况下都安全。

## 测试替身

### 1. `Sdl.cs` — 最小 SDL3 P/Invoke
- 只调用 SDL 3.2.0 起就存在的导出（虚拟摇杆、Gamepad 查询、`SDL_GetGamepadTouchpadFinger`、Rumble 等）。
  头文件参考仓库 `deps/pyrowave/third_party/Granite/third_party/sdl3/include/SDL3`（3.5.0 快照），
  但**不锁死 DLL 小版本**：`SdlSession.CheckDllVersion()` 以文件元数据（`FileVersionInfo`）为准，只要求
  SDL3 ≥ 3.2（当前仓库 DLL 文件版本 **3.4.18**），以后升级可直接运行。
- ABI 细节（已在实机核对）：
  - 调用约定 `cdecl`；C 的 `bool` 是 1 字节，全部以 `byte` 接收，避免 .NET 默认 `bool`=4 字节 BOOL。
  - `SDL_JoystickID` 为 `Uint32`；`SDL_VirtualJoystickDesc` 在 x64 为 **136 字节**（`version = sizeof(desc)`）。
  - `SDL_IsJoystickGamepad` 在 3.4.18 **不导出**，不使用。
  - 当前 DLL 的 `SDL_GetVersion` 导出存在但实测写回 `0.0.0`（异常症状已上报 lead）；版本以文件元数据断言，
    不依赖 `SDL_GetVersion`。
  - `SDL_OpenGamepad` 会把扳机输入轴的零点重置为 `-32768`（`SDL_gamepad.c` "Set the zero point for triggers"）。
    因此 `VirtualGamepad` 缓存一个读取用 gamepad 句柄；生产 `SdlGamepad` 也实现为只开一次、严禁每 Tick 重开。

### 2. `VirtualGamepad.cs` — 虚拟 Xbox / PS5
| | 名称 | VID/PID | 触摸板 | SDL 识别 |
| --- | --- | --- | --- | --- |
| Xbox | `Xbox Wireless Controller` | `0x045E/0x0B12` | 0 指 | `SDL_GAMEPAD_TYPE_XBOXONE (3)` |
| PS5 | `DualSense Wireless Controller` | `0x054C/0x0CE6` | 1 个触摸板 / 2 指 | `SDL_GAMEPAD_TYPE_PS5 (6)` |

均为 `SDL_JOYSTICK_TYPE_GAMEPAD`、6 轴（`axis_mask=0x3F`）、26 按钮（`button_mask=(1<<26)-1`，SDL 索引与
`SDL_GAMEPAD_BUTTON_*` 一致，内建映射直接命中）。虚拟设备描述符带 `Rumble` / `RumbleTriggers` 回调：
生产代码 `SDL_RumbleJoystick(js, low, high, 1000)` 会回调到测试设备对象，这是“实际停震/续期/写入值”的唯一观察点。
自检用例先证明注入层自身可信（按钮 0..25、轴极值、扳机映射、双指触摸读回、震动回调）。

几点 SDL 行为已固化在测试模型里：
- **扳机**：`SDL_SetJoystickVirtualAxis(axis4/5, raw)` 是原始 `short`；`SDL_GetGamepadAxis(4/5)` 是映射后的
  `0..32767`（raw `-32768`→`0`，raw `32767`→`32767`，raw `0`→`16383`）。`VirtualGamepad.ReleaseAll()` 把摇杆轴居中为
  `0`、把扳机原始轴设回中立 `-32768`。
- **震动回调**：SDL 对**相同强度**（包括 0→0）只延长到期时间，不再次调用驱动回调，所以测试不数回调次数来证明
  续期/同值刷新；持续震动用“约 1.25 s、每 50 ms 驱动一次生产 Tick，超过 1 s 到期点时设备仍未归零”来断言。
  `Rumble` 与 `RumbleTriggers` 到期由 SDL 自动触发 `(0,0)` 回调。
- **触摸**：`SDL_GetGamepadTouchpadFinger` 读回 down/x/y/pressure；抬起时坐标/压力取 SDL 返回值（测试用读回值对账）。

### 3. `GamepadBridgeStub.cs` — 同名 `MoonlightWinUI.GamepadBridge` 主机桩
签名与真实桥一致：`bool IsConnected`、`int Arrival(...)`、`int Send(...)`、`int Touch(...)`、
`bool TakeFeedback(slot, out low, out high, out left, out right)`、`void SetLaunchMask(int)`。返回 `0` 成功。
- 记录全部 `Arrivals()/Sends()/Touches()`（`TouchRecord` 带桩返回码 `Rc`），测试按全局/槽/时间点切片断言。
- 可注入 `ArrivalResult / SendResult / TouchResult`（属性与方法操作同一组私有字段，`-5501` 用于模拟主机不支持触摸）。
- 反馈模型贴近真实桥语义：每槽保存“最新值 + 自上次读取是否有更新”。`EnqueueFeedback(slot,low,high,left,right)`
  覆盖最新值并置更新位；`TakeFeedback` 无论返回 true/false 都写出最新值，只有更新位为 true 才返回 true；
  `ClearFeedback(slot)` 模拟 native 拔出/重连清槽（最新值归零并置更新位）。
- `IsConnected=false` 时生产不调用发送/触摸/消费反馈；测试通过 `IsConnected` 切换模拟断流与重连。
- 不使用真实 `GamepadBridge.cs`（其依赖 `mlrender.dll` 原生导出）。

### 4. `Rig`、`Runner`、`TestLog`
`Rig` = 隔离 SDL 环境 + 生产 `new GamepadInput(TestLog.Add, xboxEnabled, dualSenseEnabled)` + 虚拟设备列表。
`Runner` 负责逐用例 reset 桩、捕获断言/异常、打印 PASS/FAIL 与失败时的生产日志，并做用例结束后的设备泄漏检查。
没有反射、没有环境变量开关去跳过生产输入：任何用例编译运行都执行真实 `GamepadInput.Tick` 链路。

## 行为约定（与当前 `src/Streaming` 实现对齐）

| 项目 | 约定 |
| --- | --- |
| 构造 | `new GamepadInput(Action<string> log, bool xboxEnabled = true, bool dualSenseEnabled = true)`；`log==null` 抛 `ArgumentNullException`；日志委托抛异常被吞掉，不影响输入/震动 |
| 类型 | Xbox：SDL type 2/3 或 vendor `0x045E`；PS：SDL type 4/5/6 或 vendor `0x054C`；其余忽略。上报 `type`：Xbox=`1`，PS=`2` |
| 能力 | `ANALOG_TRIGGERS=0x01`、`RUMBLE=0x02`、`TRIGGER_RUMBLE=0x04`（SDL 属性）、`TOUCHPAD=0x08`（触摸板数>0且手指槽>0） |
| Arrival | `Arrival(slot, hostMask\|bit, type, supportedButtons, caps)`；`supportedButtons` 是按钮能力位图，不是按下状态 |
| 按钮位 | A `0x1000`、B `0x2000`、X `0x4000`、Y `0x8000`；上/下/左/右 `1/2/4/8`；PLAY `0x10`、BACK `0x20`、LS `0x40`、RS `0x80`；LB `0x100`、RB `0x200`；SPECIAL `0x400`；PADDLE1..4 `0x10000/0x20000/0x40000/0x80000`；TOUCHPAD `0x100000`；MISC `0x200000`。PS 的 TOUCHPAD 由 `SDL_GamepadHasButton(20)` 决定；Xbox 不映射触摸板键 |
| 摇杆 | `lx/rx = raw`；`ly/ry = clamp(-raw, -32768, 32767)`（Bridge 约定 **Y 正朝上**；SDL raw 上推为负，取反） |
| 扳机 | 读 SDL Gamepad API `0..32767`；`lt/rt = round(clamp(raw,0,32767)*255/32767)`（满值 255；Bridge 侧 0..255） |
| Send 去重 | 仅按键/轴/扳机/`SentMask` 变化或本会话首次发送；同帧多键变化合并；按住不重发 |
| 失焦 | 不撤 Arrival；每已注册槽 `Send(slot, 当前 mask, 全 0)`；持续失焦不重发；对“主机已确认按下”的手指发 `CANCEL(4)`（confirmed 坐标、pressure=0）；立即停震；仍消费 `TakeFeedback` 更新目标但不施加；插入/拔出照常维护 mask |
| 重聚焦 | 不重复 Arrival；立即 `Send` 当前真实状态；按缓存的**最新**目标恢复震动 |
| 触摸 | `kind=1/2/3/4`（DOWN/UP/MOVE/CANCEL）、`finger=0/1`，x/y/pressure 归一化并 clamp 0..1；每指 “confirmed（主机最后确认）vs 当前样本”，无变化不重发；发送失败不推进 confirmed，下拍按最新样本重试（无事件队列）；`-5501` → 本会话不再调 Touch，重连/Suspend/Prepare/重新分配复位 |
| 反馈 | `TakeFeedback` 有更新（true）立即应用（同值也发，force）；无新更新时若目标非零且距上次 ≥500ms 续期调用一次（same value 只延长 SDL 到期时间）；值 clamp 0..65535；仅 `RUMBLE/TRIGGER_RUMBLE` 能力为真的通道调用对应 `SDL_RumbleJoystick/Triggers(…,1000)`；目标归零/失焦/断开/挂起/Dispose 立即以 0 停震 |
| 断开 | `SDL_GamepadConnected` 失联当拍处理：停震→CloseGamepad→`Send(slot, hostMask & ~(1<<slot), 0×7)`；移除通知失败下拍重试且该槽不分配，成功才释放槽 |
| 重连/未就绪 | `IsConnected=false`：不发送/不触摸，停震、清本地注册、`_hostMask=0`；重新 `true`：全部活动槽重新 `Arrival`（mask 从低位重新累积）→ 全量重报当前真实状态 → 应用待处理反馈；触摸重新 `DOWN` |
| 热插拔 | 拔出即时；运行中新设备枚举节流约 200 ms（`Prepare()` 立即枚举；测试 `WaitForHotplugScan()` 等 240 ms）；新设备按 SDL 列表顺序取最小空闲槽；拔出释放后优先复用最小槽，不重排其他槽 |
| 槽满 | 最多 4 槽；第 5 个及以后忽略（日志限频）；空出槽后下一次枚举自动接入 |
| Suspend/Dispose | 停震（两路 0）→ 连接中就绪时逐槽 `Send(slot, hostMask 清该位, 全 0)` → 关闭句柄、清缓存。之后下次 Tick 或 Prepare 全部重新 `Arrival`/重报；Dispose 幂等，之后 Tick/Prepare/Suspend 安全无副作用 |

## 用例清单（38 个）

- **SDL 注入层自检（2）**：DLL ≥3.2 且真实设备后端禁用；虚拟 Xbox/PS5 按钮/轴/扳机/双指触摸/震动回调。
- **枚举与开关（6）**：Xbox+PS5 全流程（Prepare 位图、Arrival 类型/能力/按钮位图、首帧中立）；仅 Xbox；
  仅 PS5；关闭 Xbox 只上报 PS5；关闭 PS5 只上报 Xbox；两类都关 Prepare=0 且不发送。
- **按钮（5）**：Xbox 25 个映射按钮逐一按下/释放/再按下；PS5 全映射 + 触控板点击与四背键完整
  `buttons` 逐位精确不含 MISC；Xbox 的 SDL TOUCHPAD 占位忽略；按住不重发/组合键按位或/同帧释放合并/稳定不重发；
  MISC1..6 归并单一位的去重（释放其一仍保持、最后一位释放才归零）。
- **轴与扳机（3）**：四轴极值/中点、X 直通/Y 取反饱和；四轴独立保持不重发与回中；
  扳机未按/半程/满值/回中、多点取样与左右独立。
- **触摸板（6）**：单指 DOWN/MOVE/UP（含仅压力变化 MOVE、不重发、重按）；双指并发/交错抬起；
  越界坐标压力 clamp；失焦两指 CANCEL/持续失焦不重发/重聚焦重新 DOWN；发送失败按最新样本重试（DOWN/MOVE/UP/CANCEL，
  MOVE 失败不补发旧坐标，UP 未确认失焦发 CANCEL，CANCEL 失败重试）；`-5501` 本会话停报、重连与 Prepare 复位。
- **反馈与震动（7）**：四路反馈写入各自设备、无更新不重发、单槽更新不波及其他槽；同值反馈立即续期、
  持续非零 1.25s（每 Tick 驱动）不提前归零（不依赖回调次数）；0 值停震/越界 clamp/仅扳机非零与归零；
  失焦立即停震、期间缓存最新目标不施加、重聚焦恢复最新目标；失焦中立与重聚焦恢复真实状态（全槽 mask 不变、不重发 Arrival）；
  Suspend 停震并逐槽撤销注册、再次 Tick 全部重新 Arrival 重报当前状态；IsConnected=false 停震清注册不发送、
  重连全部重新 Arrival/重报/恢复反馈/触摸重新 DOWN。
- **热插拔与槽位（6）**：运行中接入（240 ms 后生效）与拔出即时移除通知、重连复用原槽重报；
  移除通知失败重试且槽位暂不分配、恢复后释放复用；重连复用原槽并带全量当前状态（首帧不丢按下）；
  稳定三槽 A/B/C 拔 B 不重排、新设备取最小空闲槽；槽满忽略第 5 个、空出后自动接入并带当前状态；
  槽位隔离（输入/触摸/反馈独立、一槽拔出不影响另一槽）。
- **健壮性（3）**：null 日志拒绝 + 日志委托抛异常不影响输入/震动/停震/Dispose；
  Dispose 幂等且之后 Tick/Prepare/Suspend 无副作用；Prepare 重枚举不调主机、重新 Arrival + 重报当前状态 + 触摸重新 DOWN。

## 不覆盖 / 边界

- 不验证 WinUI 窗口生命周期/定时器/焦点事件来源与 `padui` 设置接线（由应用构建与集成验收覆盖）。
- 不验证 native `mlsession.cpp` 的 MLC 事件编码、网络对端与真实主机触摸/震动兼容性（由 `tools/GamepadBridgeTests`
  与 native 构建验收覆盖）；本测试止于 `GamepadBridge` 接口参数。
- 不模拟真实硬件特异（蓝牙 DualSense 增强报告、固件差异等）；虚拟设备走 SDL 内建映射。
- 震动时长 1000ms 的到期完全由 SDL 内部计时；本测试只验证“持续 1.25s 不提前归零”“同值更新续期 1s 到期点”“归零/失焦/断开/挂起/Dispose 的 0 回调”，
  不量测真实马达物理强度，也不要求同值续期产生回调。
- 不锁死 SDL 小版本；若升级到不兼容 SDL 主/次版本（<3.2 或 ABI 变化）需同步 `Sdl.cs` 并重跑自检用例。

## 维护提示

- 按钮位/能力常量在 `TestsSupport.cs` 里作为独立断言基准（oracle）刻意重复声明，不引用生产常量；
  若 Limelight 位定义变更，请同步 `SdlGamepad.cs` 与这里。
- 若生产三文件新增依赖（`using` 类型），同步 `GamepadTests.csproj` 的链接项；当前三者只依赖 `System.*` + `GamepadBridge`。
- 新增/修改生产映射、槽位策略、失焦/重连/反馈协议时，先跑本套件；失败信息会指出期望/实际值并附该用例的生产日志。
- `bin/`、`obj/` 已被仓库根 `.gitignore` 忽略；无需提交运行产物。
