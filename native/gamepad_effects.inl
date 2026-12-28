// gamepad_effects.inl —— 手柄高级反馈桥（自适应扳机 / RGB LED / 体感请求与上报 / 电池上报）。
//
// 由 native/mlsession.cpp 在文件末尾 include（放在其 extern "C" 导出区闭合之后、全局作用域）。
// 本文件自带 4 槽有界状态与独立互斥锁，不复用/不修改 mlsession.cpp 的 PadFeedbackSlot、震动通道；
// 依赖 mlsession.cpp 已定义的 g_mlLock / g_mlReady / g_connected / g_stop / kPadSlots / PadInputReady()。
//
// ABI（均为 extern "C" __declspec(dllexport)，cdecl；导出到 mlrender.dll）：
//   int MS_GamepadTryTakeAdaptiveTriggers(int slot, uint8_t* eventFlags, uint8_t* typeLeft, uint8_t* typeRight,
//                                         uint8_t* left10, uint8_t* right10);
//       1 = 取到一次状态变化，0 = 无事件/槽位非法。eventFlags 是自上次取走后发生变化的侧位
//       （DS_EFFECT_LEFT_TRIGGER=0x08 / DS_EFFECT_RIGHT_TRIGGER=0x04，可同时置位）。
//       typeLeft/typeRight 与两组 10 字节 payload 始终写出按 flags 合并后的当前完整状态；
//       某侧以 type=0 及全零 payload 关闭时同样带该侧位投递，另一侧不受影响。
//   int MS_GamepadTryTakeControllerLED(int slot, uint8_t* r, uint8_t* g, uint8_t* b);
//       1 = 有更新（按槽最新 RGB，取走清 pending），0 = 无。
//   int MS_GamepadTryTakeMotionRequest(int slot, uint8_t* motionType, uint16_t* reportRateHz);
//       1 = 取走一整条运动请求（motionType：1=LI_MOTION_TYPE_ACCEL，2=LI_MOTION_TYPE_GYRO；
//       reportRateHz=0 表示停止该传感器）；每次只返回一条，可能有 accel/gyro 两条待取，须循环取到 0。
//   int MS_GamepadSendMotion(int slot, int motionType, float x, float y, float z);
//   int MS_GamepadSendBattery(int slot, int batteryState, int percent);
//       上行：0 成功；-1 未连接/正在停止；-2 参数非法；其它非 0 为 MLC 原始返回码。
//
// 回调来自 MLC 异步线程：只加本文件互斥锁并复制到固定槽状态（无分配、无日志、无 MLC 调用）。
// 每槽是“最新状态 + pending 标记”，天然有界；同侧连续变化合并为最新值，两侧变化按 flags 独立合并，不丢单侧/关闭。
// mlsession.cpp 的 ClearAllPadFeedback→GamepadEffectsResetAll 与 UpdatePadActiveMask→GamepadEffectsSyncActiveMask
// 负责重连/停流/拔出清理：位变化即清空该槽全部当前值与 pending，之后该槽迟到回调被丢弃。
// 本文件不涉及 PCM，也不宣称 LI_CCAP_DS5_HAPTICS_PCM 能力；能力位由上层按真实设备决定并随 Arrival 上报。
#pragma once
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>

namespace gamepad_effects_detail {

constexpr int kSlots = 4;
constexpr uint8_t kLeftTrigger = DS_EFFECT_LEFT_TRIGGER;
constexpr uint8_t kRightTrigger = DS_EFFECT_RIGHT_TRIGGER;
constexpr auto kPayloadSize = DS_EFFECT_PAYLOAD_SIZE;

struct SlotState
{
    // 自适应扳机：按侧合并后的当前状态 + 自上次 poll 以来发生变化的侧位。
    uint8_t triggerPending = 0;
    uint8_t typeLeft = 0;
    uint8_t typeRight = 0;
    uint8_t left[kPayloadSize] = {};
    uint8_t right[kPayloadSize] = {};
    // RGB LED：该槽最新颜色 + 是否有更新。
    bool ledPending = false;
    uint8_t ledR = 0;
    uint8_t ledG = 0;
    uint8_t ledB = 0;
    // 体感请求：bit0=加速计(accel)、bit1=陀螺仪(gyro)；每种类型保存最新请求速率（0=关闭）。
    uint8_t motionPending = 0;
    uint16_t motionRateHz[2] = { 0, 0 };
};

static_assert(kSlots == 4, "model supports exactly 4 gamepad slots");
std::mutex g_mutex;
SlotState g_slots[kSlots];
uint8_t g_activeMask = 0;   // 低 4 位：当前活动槽位图；与 mlsession 的 mask 同步

} // namespace gamepad_effects_detail

static_assert(kPadSlots == gamepad_effects_detail::kSlots,
              "gamepad_effects.inl must stay in sync with mlsession kPadSlots");

// MLC 回调实现定义在本文件后部；InstallCallbacks 需要先见到声明。
static void GamepadEffectsOnAdaptiveTriggers(uint16_t controllerNumber, uint8_t eventFlags,
                                             uint8_t typeLeft, uint8_t typeRight,
                                             uint8_t* left, uint8_t* right);
static void GamepadEffectsOnControllerLed(uint16_t controllerNumber, uint8_t r, uint8_t g, uint8_t b);
static void GamepadEffectsOnMotionEventState(uint16_t controllerNumber, uint8_t motionType, uint16_t reportRateHz);

// 由 mlsession.cpp 的 InitCallbacks() 调用：挂上 3 个新增 MLC 回调，不动已有震动回调。
static void GamepadEffectsInstallCallbacks(CONNECTION_LISTENER_CALLBACKS* cb)
{
    if (!cb) return;
    cb->setAdaptiveTriggers = GamepadEffectsOnAdaptiveTriggers;
    cb->setControllerLED = GamepadEffectsOnControllerLed;
    cb->setMotionEventState = GamepadEffectsOnMotionEventState;
}

// 由 mlsession.cpp 的 ClearAllPadFeedback() 调用：重连/停流/断线时清空 4 槽当前值和 pending。
static void GamepadEffectsResetAll()
{
    std::lock_guard<std::mutex> lock(gamepad_effects_detail::g_mutex);
    gamepad_effects_detail::g_activeMask = 0;
    for (auto& slot : gamepad_effects_detail::g_slots)
    {
        slot = gamepad_effects_detail::SlotState{};
    }
}

// 由 mlsession.cpp 的 UpdatePadActiveMask() 调用：位图变化（到达/拔出）的槽清空旧状态；未变槽保留 pending。
static void GamepadEffectsSyncActiveMask(int activeMask)
{
    const uint8_t newMask = static_cast<uint8_t>(activeMask & ((1 << gamepad_effects_detail::kSlots) - 1));
    std::lock_guard<std::mutex> lock(gamepad_effects_detail::g_mutex);
    for (int i = 0; i < gamepad_effects_detail::kSlots; ++i)
    {
        const bool was = (gamepad_effects_detail::g_activeMask & (1u << i)) != 0;
        const bool now = (newMask & (1u << i)) != 0;
        if (was != now)
        {
            gamepad_effects_detail::g_slots[i] = gamepad_effects_detail::SlotState{};
        }
    }
    gamepad_effects_detail::g_activeMask = newMask;
}

// ---------------- MLC 异步回调（仅复制/合并到有界槽状态） ----------------

static void GamepadEffectsOnAdaptiveTriggers(uint16_t controllerNumber, uint8_t eventFlags,
                                             uint8_t typeLeft, uint8_t typeRight,
                                             uint8_t* left, uint8_t* right)
{
    using namespace gamepad_effects_detail;
    if (controllerNumber >= kSlots) return;
    const uint8_t flags = static_cast<uint8_t>(eventFlags & (kLeftTrigger | kRightTrigger));
    if (flags == 0) return;

    std::lock_guard<std::mutex> lock(g_mutex);
    if ((g_activeMask & (1u << controllerNumber)) == 0) return;   // 非活动/已拔出/已重置：丢弃迟到回调

    SlotState& slot = g_slots[controllerNumber];
    if ((flags & kLeftTrigger) != 0)
    {
        slot.typeLeft = typeLeft;
        if (left) std::memcpy(slot.left, left, kPayloadSize);
        else std::memset(slot.left, 0, kPayloadSize);
    }
    if ((flags & kRightTrigger) != 0)
    {
        slot.typeRight = typeRight;
        if (right) std::memcpy(slot.right, right, kPayloadSize);
        else std::memset(slot.right, 0, kPayloadSize);
    }
    // 只合并被 flags 点名的侧；另一侧类型/10 字节保持原值；该侧关闭（全零）同样累计 pending。
    slot.triggerPending = static_cast<uint8_t>(slot.triggerPending | flags);
}

static void GamepadEffectsOnControllerLed(uint16_t controllerNumber, uint8_t r, uint8_t g, uint8_t b)
{
    using namespace gamepad_effects_detail;
    if (controllerNumber >= kSlots) return;

    std::lock_guard<std::mutex> lock(g_mutex);
    if ((g_activeMask & (1u << controllerNumber)) == 0) return;

    SlotState& slot = g_slots[controllerNumber];
    slot.ledR = r;
    slot.ledG = g;
    slot.ledB = b;
    slot.ledPending = true;
}

static void GamepadEffectsOnMotionEventState(uint16_t controllerNumber, uint8_t motionType, uint16_t reportRateHz)
{
    using namespace gamepad_effects_detail;
    if (controllerNumber >= kSlots) return;
    if (motionType != LI_MOTION_TYPE_ACCEL && motionType != LI_MOTION_TYPE_GYRO) return;

    std::lock_guard<std::mutex> lock(g_mutex);
    if ((g_activeMask & (1u << controllerNumber)) == 0) return;

    SlotState& slot = g_slots[controllerNumber];
    const int index = (motionType == LI_MOTION_TYPE_ACCEL) ? 0 : 1;
    slot.motionRateHz[index] = reportRateHz;          // 最新速率，0 也保留为“停止该传感器”
    slot.motionPending = static_cast<uint8_t>(slot.motionPending | (1u << index));
}

// ---------------- 导出：下行事件 poll ----------------

extern "C" __declspec(dllexport) int MS_GamepadTryTakeAdaptiveTriggers(int slot,
    uint8_t* eventFlags, uint8_t* typeLeft, uint8_t* typeRight, uint8_t* left, uint8_t* right)
{
    using namespace gamepad_effects_detail;
    if (!eventFlags || !typeLeft || !typeRight || !left || !right) return 0;
    *eventFlags = 0;
    *typeLeft = 0;
    *typeRight = 0;
    std::memset(left, 0, kPayloadSize);
    std::memset(right, 0, kPayloadSize);
    if (slot < 0 || slot >= kSlots) return 0;

    std::lock_guard<std::mutex> lock(g_mutex);
    SlotState& state = g_slots[slot];
    if (state.triggerPending == 0) return 0;

    *eventFlags = state.triggerPending;
    *typeLeft = state.typeLeft;
    *typeRight = state.typeRight;
    std::memcpy(left, state.left, kPayloadSize);
    std::memcpy(right, state.right, kPayloadSize);
    state.triggerPending = 0;
    return 1;
}

extern "C" __declspec(dllexport) int MS_GamepadTryTakeControllerLED(int slot, uint8_t* r, uint8_t* g, uint8_t* b)
{
    using namespace gamepad_effects_detail;
    if (!r || !g || !b) return 0;
    *r = 0;
    *g = 0;
    *b = 0;
    if (slot < 0 || slot >= kSlots) return 0;

    std::lock_guard<std::mutex> lock(g_mutex);
    SlotState& state = g_slots[slot];
    if (!state.ledPending) return 0;

    *r = state.ledR;
    *g = state.ledG;
    *b = state.ledB;
    state.ledPending = false;
    return 1;
}

extern "C" __declspec(dllexport) int MS_GamepadTryTakeMotionRequest(int slot, uint8_t* motionType, uint16_t* reportRateHz)
{
    using namespace gamepad_effects_detail;
    if (!motionType || !reportRateHz) return 0;
    *motionType = 0;
    *reportRateHz = 0;
    if (slot < 0 || slot >= kSlots) return 0;

    std::lock_guard<std::mutex> lock(g_mutex);
    SlotState& state = g_slots[slot];
    for (int i = 0; i < 2; ++i)
    {
        const uint8_t bit = static_cast<uint8_t>(1u << i);
        if ((state.motionPending & bit) != 0)
        {
            state.motionPending = static_cast<uint8_t>(state.motionPending & ~bit);
            *motionType = static_cast<uint8_t>(i == 0 ? LI_MOTION_TYPE_ACCEL : LI_MOTION_TYPE_GYRO);
            *reportRateHz = state.motionRateHz[i];
            return 1;
        }
    }
    return 0;
}

// ---------------- 导出：上行（C#→MLC） ----------------

// 体感上报：motionType 1=accel（m/s²，含重力）、2=gyro（deg/s），x/y/z 按 SDL 轴向；float 必须有限。
// 仅在对应传感器的 host 请求有效（TryTakeMotionRequest 最近速率 > 0）时由上层调用。
// 与既有手柄发送相同：全程持 g_mlLock 做 PadInputReady 检查 + MLC 非阻塞入队，LiStopConnection 在锁外。
extern "C" __declspec(dllexport) int MS_GamepadSendMotion(int slot, int motionType, float x, float y, float z)
{
    if (slot < 0 || slot >= gamepad_effects_detail::kSlots) return -2;
    if (motionType != LI_MOTION_TYPE_ACCEL && motionType != LI_MOTION_TYPE_GYRO) return -2;
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) return -2;

    std::lock_guard<std::mutex> lock(g_mlLock);
    if (!PadInputReady()) return -1;
    return LiSendControllerMotionEvent(static_cast<uint8_t>(slot), static_cast<uint8_t>(motionType), x, y, z);
}

// 电池上报：state 为 LI_BATTERY_STATE_*（0..5）；percent 为 0..100，-1 或 0xFF 表示未知。
// 仅在真实有电池能力的 DS5/Edge 上由上层调用；主机不支持时 MLC 返回 LI_ERR_UNSUPPORTED(-5501)，由上层忽略。
extern "C" __declspec(dllexport) int MS_GamepadSendBattery(int slot, int batteryState, int batteryPercentage)
{
    if (slot < 0 || slot >= gamepad_effects_detail::kSlots) return -2;
    if (batteryState < LI_BATTERY_STATE_UNKNOWN || batteryState > LI_BATTERY_STATE_FULL) return -2;

    int percent;
    if (batteryPercentage == -1 || batteryPercentage == static_cast<int>(LI_BATTERY_PERCENTAGE_UNKNOWN))
    {
        percent = static_cast<int>(LI_BATTERY_PERCENTAGE_UNKNOWN);
    }
    else if (batteryPercentage >= 0 && batteryPercentage <= 100)
    {
        percent = batteryPercentage;
    }
    else
    {
        return -2;
    }

    std::lock_guard<std::mutex> lock(g_mlLock);
    if (!PadInputReady()) return -1;
    return LiSendControllerBatteryEvent(static_cast<uint8_t>(slot), static_cast<uint8_t>(batteryState),
                                        static_cast<uint8_t>(percent));
}
