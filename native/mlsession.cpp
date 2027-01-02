// mlsession.cpp —— 真串流会话：/serverinfo → /launch → LiStartConnection
//
// 三步走：
//   1）MS_Init   ：加载 Qt 版已配对的客户端证书/私钥，建好 SSL_CTX（OpenSSL，不用 WinHTTP）
//   2）MS_Start  ：工作线程里 /serverinfo → 生成 rikey → /launch → 拿到 rtsp:// → LiStartConnection
//   3）解码单元  ：moonlight-common-c 的 submitDecodeUnit 把 LENTRY 链拼成一个完整访问单元，
//                  交给 mlrender 的 ML_PushPacket（它只从队列取包，不关心包从哪来）
//
// 导出（extern "C"，C# P/Invoke 用）：
//   int  MS_Init(const char* certPemPath, const char* keyPemPath, const char* uniqueId);
//       返回 0 成功；-2 证书读不到；-3 私钥读不到；-4 证书/私钥不匹配；-10 网络初始化失败
//   int  MS_Status(char* stage, int stageLen);
//       把中文阶段名写进 stage；返回值 0=空闲/已停止 1=正在建立 2=串流中 -1=失败
//   int  MS_Start(const char* host, int width, int height, int fps, int bitrateKbps, int appId, int httpPort, const char* serverCertSha256);
//       立即返回（不阻塞 UI）：0 已开始；-1 已经在跑；-2 没 MS_Init；-3 host 为空；-4 参数不合法；-5 缺证书 pin
//       首连/手动改参：/launch、/resume 400 双向回退、/applist 404 重查均保持原行为
//   int  MS_StartReconnect(同 MS_Start 参数);
//       自动重连专用：立即返回；另 -6=上一轮终态不可重试/无原会话 appId。强制只对原会话 appId 做 /serverinfo+/resume，
//       绝不 /launch、/applist 重查或 400 回退；失败原因见 MS_GetEndInfo（6=NoGame 7=Refused 8=ServiceStopped 4=Network）
//   int  MS_GetEndInfo(int* kind, int* errorCode, int* hostNotified);
//       独立于 g_phase/g_stage 保留最近一次结束分类：0 None 1 Graceful 2 AppExit 3 HostError 4 Network 5 Unknown
//       6 NoGame 7 Refused 8 ServiceStopped；下一次 Start 清零；MS_Stop 不覆盖已存在的非 None 分类
//   void MS_Stop(void);                     // 停流并等工作线程收尾
//   int  MS_SendMouseMove(int dx, int dy);  // 0 成功；-1 还没连上
//   int  MS_SendKey(int vk, int down, int modifiers);      // 键盘（Win32 VK）
//   int  MS_SendMouseButton(int button, int down);         // 1 左 2 中 3 右 4 X1 5 X2
//   int  MS_SendMouseScroll(int clicks);                   // 一格 = 1，正数向上
//   int  MS_SendMouseHScroll(int clicks);                  // 横向滚轮（Sunshine 扩展）
//   void MS_Stats(long long* packets, long long* bytes, int* connected);   // 附加：UI 统计
//   int  MS_GamepadIsConnected(void);                      // 手柄输入是否可用（已连接且未开始停止）
//   void MS_GamepadSetLaunchMask(int mask);                // 只设活动手柄位图（0..3 槽），并把手柄类型偏好清回自动
//   void MS_GamepadSetLaunchOptions(int mask, int mode);   // 一次设置位图+类型偏好；mode 0自动 1Xbox360 2DS4 3DS5，非法回自动
//   int  MS_GamepadArrival(int slot, int mask, int type, int buttons, int caps);  // 控制器到达
//   int  MS_GamepadSend(int slot, int mask, int buttons, int lt, int rt, int lx, int ly, int rx, int ry);
//   int  MS_GamepadTouch(int slot, int kind, int finger, float x, float y, float pressure);
//   int  MS_GamepadTakeFeedback(int slot, int* low, int* high, int* left, int* right); // 1=有更新
//        手柄返回 0 成功；-1 未连接/正在停止；-2 参数非法。见文件末尾导出实现。
//
// 音频走 mlaudio.cpp（Opus 多流解码 + WASAPI 共享模式播放），这里只转发回调。
//
// 线程模型：MS_Start 只起线程；HTTPS 和 LiStartConnection 都在工作线程。
// UI 线程拿 MS_Status 轮询阶段。MS_Stop 置停止位、打断进行中的 HTTPS/握手，再 join。

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include "logpath.h"
#include "frameclock.h"

#include <openssl/err.h>
#include <openssl/rand.h>
#include <openssl/ssl.h>

#include "Limelight.h"
#include "pyrowave.h"
#include "pyrowave_bitstream_header.hpp"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <condition_variable>
#include <deque>
#include <string>
#include <string_view>
#include <thread>
#include <chrono>
#include <vector>

// 手柄高级反馈桥（native/gamepad_effects.inl 在文件末尾 include）：这里先声明挂接点，供 InitCallbacks/清理调用。
static void GamepadEffectsInstallCallbacks(CONNECTION_LISTENER_CALLBACKS* cb);
static void GamepadEffectsResetAll();
static void GamepadEffectsSyncActiveMask(int activeMask);

// DS5 物理 USB 触觉 PCM（native/ds5_pcm.inl 在文件末尾 include）：按已绑定端点/主机能力门控，绝不无条件声明 ML_FF_DS5_HAPTICS_PCM。
static bool Ds5PcmShouldEnable(void);
static void Ds5PcmOnMlcPcmFrame(const LI_DS5_HAPTICS_PCM_FRAME* frame);
static void Ds5PcmOnSessionStart(void);
static void Ds5PcmOnSessionStop(void);
static void Ds5PcmSetHostCapable(bool capable);

// mlrender.cpp 里的入口：把一整个访问单元推进解码队列
extern "C" void ML_PushPacket(const void* data, int len);
extern "C" void ML_PushPacketEx(const void* data, int len, int isKey);

// 同 DLL 的 mlrender 经此登记解码器 IDR 请求；由会话循环延迟投递，不导出 DLL ABI。
// mlrender.cpp：按协商结果切 H.264 / HEVC 解码器（VIDEO_FORMAT_* 值）
extern "C" int ML_SetVideoFormat(int mlcFormat);
extern "C" void ML_ResetKeyFrame(void);   // mlrender.cpp：重置"等关键帧"标志
extern "C" void ML_SetRenderPaused(int paused);   // mlrender.cpp：停流时让渲染线程空转
extern "C" void ML_ReportDecodedFrame(void);   // mlrender.cpp：PyroWave 路径也计入解码帧数
extern "C" int ML_SetHdrContent(int mode);
// mlrender.cpp：设置 PyroWave 颜色标志（bit0=fullRange, bit1=matrix2020；负值恢复默认推断）
extern "C" void ML_SetPyroColorFlags(int flags);
// mlrender.cpp：查询当前显示器（DXGI_OUTPUT_DESC1）的 HDR 亮度能力，供 launch 上报亮度校准
extern "C" int ML_GetMonitorHdrNits(float* maxNits, float* minNits, float* maxFullNits);

// mlrender.cpp：解码统计（帧数 / 上一帧解码耗时 ms）
extern "C" void ML_Stats(int* decodedFrames, double* lastDecodeMs, double* lastPresentMs);
// mlaudio.cpp：Opus 多流解码 + WASAPI 播放
extern "C" int MA_Init(int audioConfiguration, const OPUS_MULTISTREAM_CONFIGURATION* cfg);
extern "C" void MA_Start(void);
extern "C" void MA_Stop(void);
extern "C" void MA_Shutdown(void);
extern "C" void MA_Push(const void* opusData, int length);

namespace {

// ---------------------------------------------------------------- 常量

constexpr int kDefaultHttpPort = 47989;   // Sunshine 默认 HTTP 端口（HTTPS = HTTP - 5）
int g_httpsPort = 47984;                 // 本次会话实际用的 HTTPS 端口（由 MS_Start 的 httpPort 决定）
// 断网/网络刚恢复时，主机 SYN 可能还被挡：8000ms 会白等到超时，上层只能干等。
// 局域网正常 100ms 内必有响应，2.2s 足够；失败就让上层尽快重试。
constexpr int kServerInfoTimeoutMs = 2200;
constexpr int kLaunchTimeoutMs = 120000; // 主机启动应用可能要很久，照抄 Qt 的 LAUNCH_TIMEOUT_MS

// ---------------------------------------------------------------- 全局状态

enum class Phase
{
    Idle = 0,       // 空闲 / 已停止
    Starting = 1,   // 正在建立
    Streaming = 2,  // 串流中
    Failed = 3,
    Stopped = 4,
};

std::mutex g_stateLock;          // 保护 g_phase / g_stage
Phase g_phase = Phase::Idle;
std::string g_stage = "idle";

std::string g_certPath;
std::string g_keyPath;
std::string g_uniqueId;
SSL_CTX* g_tls = nullptr;
bool g_wsaStarted = false;

std::thread g_worker;
std::atomic<bool> g_busy{false};       // 工作线程活着
std::atomic<bool> g_stop{false};       // 要求停流
std::atomic<bool> g_connected{false};  // LiStartConnection 成功过

// ---- 会话结束分类 / 重连保护（独立于会被收尾覆盖的 g_phase/g_stage；保留到下一次 Start） ----
// kind = 0 None/Running；1 Graceful（本地 MS_Stop 且此前无终态）；2 AppExit（主机通知应用退出，error 0）；
//        3 HostError（-100..-104 / 主机显式非 0）；4 NetworkError（明确网络错误，可重试）；
//        5 Unknown（-1 等歧义，由上层再探测）；6 NoGame（重连时 currentgame==0 或 != 原 appId）；
//        7 Refused（/resume 或 serverinfo 明确拒绝）；8 ServiceStopped（TCP 拒绝 / 5xx / 服务不可用）。
enum EndKind : int
{
    EndNone = 0,
    EndGraceful = 1,
    EndAppExit = 2,
    EndHostError = 3,
    EndNetworkError = 4,
    EndUnknown = 5,
    EndNoGame = 6,
    EndRefused = 7,
    EndServiceStopped = 8,
};

std::mutex g_endLock;
int g_endKind = EndNone;
int g_endError = 0;
int g_endHostNotified = 0;
int g_originalAppId = 0;   // 首次/手动 MS_Start 记录的会话 appId；MS_StartReconnect 只恢复这个应用

// ---- 手柄 / MLC 生命周期同步 ----
// g_mlLock 只保护短临界区：手柄发送的“就绪检查 + MLC 入队”以及就绪标志的切换；
// LiStartConnection / LiStopConnection 都在锁外调用，不阻塞 UI。
// g_mlReady 只在建流成功返回后置 true，停止前在锁内置 false。发送全程持锁：
// 停止线程拿到锁即说明所有在途发送都已离开 MLC；置 false 放锁后新发送一律被拒，
// 随后锁外 LiStopConnection，杜绝未连接、已断开或停机并发时访问 MLC 已销毁的输入流。
// 锁顺序固定：g_mlLock → g_padLock。MLC 回调线程只取 g_padLock，绝不取 g_mlLock。
std::mutex g_mlLock;
std::atomic<bool> g_mlReady{false};    // MLC 输入流就绪（发送是否可用还要求 g_connected 且 !g_stop）

// PCM 主机能力只由会话线程发布，终止/Stop 可异步撤销。标志与 hostNegotiated 同锁更新，
// 避免终止回调撤销后又被刚返回的 LiStartConnection 覆盖；不在此锁内调用 MLC 或 DS5 启停。
std::mutex g_pcmHostLock;
void RevokeDs5HostCapability()
{
    std::lock_guard<std::mutex> lock(g_pcmHostLock);
    Ds5PcmSetHostCapable(false);
}
void PublishDs5HostCapability(bool callbackRegistered)
{
    // 能力查询在锁外；即使查询期间终止回调已撤销，下面的同锁复核仍会拒绝迟发布。
    const bool hostSupports = (LiGetHostFeatureFlags() & LI_FF_DS5_HAPTICS_PCM) != 0;
    std::lock_guard<std::mutex> lock(g_pcmHostLock);
    Ds5PcmSetHostCapable(callbackRegistered && hostSupports && g_connected.load() && !g_stop.load());
}

// ---- 会话内 IDR 请求 ----
// 回调 / UI / setup 只登记；只有 SessionThread 在输入流就绪后持 g_mlLock 调 MLC。
// g_idr.lock 从不嵌套 g_mlLock / g_pcmHostLock，调 MLC 时不持任何调度锁。发送时保留 pending 位以合并同期间的重复请求。
enum IdrRequest : unsigned
{
    IdrFirst = 1u << 0,      // ClConnectionStarted：本次连接的首帧请求，立即发
    IdrManual = 1u << 1,     // MS_RequestIdr：UI 卡顿恢复，50ms 内合并
    IdrDecoder = 1u << 2,    // 解码器切换：200ms 内合并，等待本次连接就绪
};
using IdrClock = std::chrono::steady_clock;
constexpr auto kIdrManualDelay = std::chrono::milliseconds(50);
constexpr auto kIdrDecoderDelay = std::chrono::milliseconds(200);
struct IdrSchedule
{
    std::mutex lock;
    std::condition_variable cv;
    bool active = false;
    unsigned generation = 0;   // 非 0；停机立刻作废旧代次，新会话从空闲状态开始
    unsigned pending = 0;
    IdrClock::time_point manualDue{};
    IdrClock::time_point decoderDue{};
};
IdrSchedule g_idr;
thread_local unsigned g_idrWorkerGeneration = 0;

unsigned NextIdrGenerationLocked()
{
    ++g_idr.generation;
    if (g_idr.generation == 0) ++g_idr.generation;
    return g_idr.generation;
}
void OpenIdrSession()
{
    std::lock_guard<std::mutex> lock(g_idr.lock);
    NextIdrGenerationLocked();
    g_idr.active = true;
    g_idr.pending = 0;
}
void CancelIdrSession()
{
    std::lock_guard<std::mutex> lock(g_idr.lock);
    NextIdrGenerationLocked();
    g_idr.active = false;
    g_idr.pending = 0;
    g_idr.cv.notify_all();
}
unsigned IdrWorkerToken()
{
    std::lock_guard<std::mutex> lock(g_idr.lock);
    return g_idr.active ? g_idr.generation : 0;
}
void PostFirstIdr()
{
    std::lock_guard<std::mutex> lock(g_idr.lock);
    if (!g_idr.active || g_stop.load()) return;
    g_idr.pending |= IdrFirst;
    g_idr.cv.notify_all();
}
void RequestManualIdr()
{
    std::lock_guard<std::mutex> lock(g_idr.lock);
    if (!g_idr.active || g_stop.load() || (g_idr.pending & IdrManual)) return;
    g_idr.pending |= IdrManual;
    g_idr.manualDue = IdrClock::now() + kIdrManualDelay;
    g_idr.cv.notify_all();
}
void RequestDecoderIdr()
{
    std::lock_guard<std::mutex> lock(g_idr.lock);
    if (!g_idr.active || g_stop.load() || (g_idr.pending & IdrDecoder)) return;
    g_idr.pending |= IdrDecoder;
    g_idr.decoderDue = IdrClock::now() + kIdrDecoderDelay;
    g_idr.cv.notify_all();
}
void ServiceIdrRequests(unsigned generation)
{
    while (!g_stop.load())
    {
        unsigned due = 0;
        {
            std::unique_lock<std::mutex> lock(g_idr.lock);
            if (!g_idr.active || generation == 0 || g_idr.generation != generation) return;
            const auto now = IdrClock::now();
            if (g_idr.pending & IdrFirst) due |= IdrFirst;
            if ((g_idr.pending & IdrManual) && now >= g_idr.manualDue) due |= IdrManual;
            if ((g_idr.pending & IdrDecoder) && now >= g_idr.decoderDue) due |= IdrDecoder;
            if (due == 0)
            {
                auto wake = now + std::chrono::milliseconds(20);   // g_stop 的静默兜底检查
                if ((g_idr.pending & IdrManual) && g_idr.manualDue < wake) wake = g_idr.manualDue;
                if ((g_idr.pending & IdrDecoder) && g_idr.decoderDue < wake) wake = g_idr.decoderDue;
                g_idr.cv.wait_until(lock, wake);
                continue;
            }
            if (!g_mlReady.load() || !g_connected.load())
            {
                g_idr.cv.wait_for(lock, std::chrono::milliseconds(20));
                continue;
            }
        }
        bool maySend = false;
        {
            // 用现有发送生命周期锁只做就绪态快照，取得许可后立即放锁，绝不在持锁时调 MLC。
            std::lock_guard<std::mutex> lock(g_mlLock);
            maySend = g_mlReady.load() && g_connected.load() && !g_stop.load();
        }
        // 只有本工作线程会在循环退出后 LiStopConnection；MS_Stop 只打断并 join 本线程。
        // 因而签发的这一笔调用期间控制流仍活着，停止/换代不会销毁它或落到下一轮。
        bool sent = false;
        if (maySend)
        {
            LiRequestIdrFrame();
            sent = true;
        }
        {
            std::lock_guard<std::mutex> lock(g_idr.lock);
            if (!g_idr.active || g_idr.generation != generation) return;
            if (sent) g_idr.pending &= ~due;
            else if (g_stop.load()) g_idr.pending = 0;
        }
    }
}

// 启动选项打包保存：bit0..3 = 活动手柄位图，bit4..5 = 手柄类型偏好（0 自动 / 1 Xbox360 / 2 DS4 / 3 DS5）。
// 单次原子 store / load 保证 mask 与 mode 是整体快照：MS_Start 取一次，/launch、/resume 及重试共用。
std::atomic<int> g_launchOptions{0};

// 正在用的 HTTPS socket：MS_Stop 靠 shutdown 它来打断阻塞的读
std::atomic<SOCKET> g_httpSocket{INVALID_SOCKET};

std::atomic<long long> g_packets{0};
std::atomic<long long> g_bytes{0};

// 0=自动（H264+HEVC+AV1 里挑主机支持的），1=H264，2=HEVC，3=AV1
int g_videoCodec = 0;
int g_hdrMode = 0;      // 0=SDR, 1=HDR10/PQ, 2=HLG（对齐 Qt 版 hdrMode）
std::atomic<int> g_activeVideoFormat{0};  // 当前 DrSetup 协商到的 MLC 格式
std::atomic<int> g_hdrContentMode{-1};    // 普通流当前发布的传输函数，-1=尚未收到帧

// 性能浮窗用的采样状态（只在 UI 线程的 MS_Perf 里读写）
std::atomic<int> g_hostLatencyTenthMs{0};
long long g_perfLastBytes = 0;
int g_perfLastFrames = 0;
double g_perfLastTime = 0;
float g_perfFps = 0;
float g_perfKbps = 0;

double PerfNowSeconds()
{
    using clock = std::chrono::steady_clock;
    static const auto start = clock::now();
    return std::chrono::duration<double>(clock::now() - start).count();
}

CONNECTION_LISTENER_CALLBACKS g_connCb;
void SLog(const char* fmt, ...);   // 定义在后面（261 行），这里前向声明给 PyroWave 用

extern "C" __declspec(dllexport) int ML_PushYuvFrame(const void* y, const void* u, const void* v,
                                                      int yStride, int uStride, int vStride,
                                                      int width, int height);
extern "C" __declspec(dllexport) void ML_ReportDecodeMs(double ms);
extern "C" __declspec(dllexport) void ML_SetPyrowaveMode(int active);
extern "C" __declspec(dllexport) void ML_GetAdapterLuid(unsigned char* out8);

// ---------------- PyroWave（实验性帧内编码，CPU readback 解码） ----------------
// 协议/帧重组由 moonlight-common-c 完成，这里只把 PYRF 的 codec payload 交给 libpyrowave 解码。
// 输出 YUV420P 到内存平面；上屏另接（先验证解码链路）。
static pyrowave_device g_pyroDev = nullptr;
static pyrowave_decoder g_pyroDec = nullptr;

// 本会话已提交的解码单元数：0 表示还没拿到关键帧（对齐 moonlight-qt 的 FFmpegVideoDecoder::m_FramesIn）
static std::atomic<int> g_framesIn{0};

// IDR 等待兜底的起始时间戳（MS_Start 清零）：函数内 static 会跨会话残留，
// 导致重连后立刻放宽、不等 IDR 就喂 P 帧 → 绿。
static std::atomic<long long> g_firstRejectTick{0};
static int g_pyroWidth = 0;
static int g_pyroHeight = 0;
static long long g_pyroFrames = 0;
static int g_pyroFps = 0;
static FrameCadence g_pyroClock;
static uint8_t* g_pyroPlane[3] = {};
static size_t g_pyroStride[3] = {};
// 只在收到带目标尺寸的序列头后切换；同一个原子量发布宽高。
static std::atomic<uint64_t> g_pyroTargetSize{0};

// GPU 互操作（零拷贝）：D3D11 共享 NV12 纹理 <-> Vulkan 导入
static pyrowave_image g_pyroImage = nullptr;
static pyrowave_image_view g_pyroViews[3] = {};
static pyrowave_sync_object g_pyroSync = nullptr;
static uint64_t g_pyroSyncValue = 0;
static bool g_pyroGpu = false;
static bool g_pyroGpuSyncPending = false;
static int g_pyroGpuSyncFailures = 0;
static bool g_pyroCpuFallback = false;
constexpr int kPyroGpuSyncFailureLimit = 31;
constexpr uint64_t kPyroGpuSyncTimeoutNs = 200ULL * 1000 * 1000;

// 上次用过的 PyroWave 颜色契约（primaries / transfer）。跨会话必须能复位，
// 否则第二次进串流时“元数据没变”会跳过 ML_SetHdrContent 更新，停在初值导致发灰。
static int g_pyroLastTransfer = -1;
static int g_pyroLastPrimaries = -1;

#include "pyro_handles.h"
extern "C" void PyroImported(int plane);
extern "C" __declspec(dllexport) void* ML_PyroCreateShared(int width, int height);
extern "C" __declspec(dllexport) void* ML_PyroCreateSharedY(int width, int height);
extern "C" __declspec(dllexport) void* ML_PyroCreateSharedCb(int width, int height);
extern "C" __declspec(dllexport) void* ML_PyroCreateSharedCr(int width, int height);
extern "C" __declspec(dllexport) int ML_PyroPresentShared3(void);
extern "C" __declspec(dllexport) void ML_PyroDestroyPlanes(void);

static bool SetupPyroGpuTwoPlane(int width, int height);
static pyrowave_image g_pyroImageUV2;
static pyrowave_image g_pyroImageCr;
static bool g_pyroTwoPlane = false;
extern "C" __declspec(dllexport) void ML_PyroDestroyShared(void);
extern "C" __declspec(dllexport) int ML_PyroPresentShared(void);

// 上次下发的 PyroWave 颜色标志（bit0=fullRange, bit1=matrix2020）；初值 -1 确保首次合法标志（含全 0）也会写入
static int g_pyroColorFlags = -1;

static void DrCleanupPyrowave();   // 定义在后面（DrSubmitPyrowave 重建时会用到）

static bool EnsurePyroCpuBuffers(int width, int height)
{
    if (g_pyroPlane[0])
    {
        return true;
    }

    g_pyroStride[0] = (size_t)((width + 31) & ~31);
    g_pyroStride[1] = g_pyroStride[2] = (size_t)((((width + 1) / 2) + 31) & ~31);
    g_pyroPlane[0] = (uint8_t*)malloc(g_pyroStride[0] * (size_t)height);
    g_pyroPlane[1] = (uint8_t*)malloc(g_pyroStride[1] * (size_t)((height + 1) / 2));
    g_pyroPlane[2] = (uint8_t*)malloc(g_pyroStride[2] * (size_t)((height + 1) / 2));
    if (g_pyroPlane[0] && g_pyroPlane[1] && g_pyroPlane[2])
    {
        return true;
    }

    for (auto& plane : g_pyroPlane)
    {
        free(plane);
        plane = nullptr;
    }
    SLog("PyroWave：分配解码缓冲失败（%dx%d）", width, height);
    return false;
}

static bool WaitPyroGpuOutput()
{
    const pyrowave_result result =
        pyrowave_sync_object_cpu_wait(g_pyroSync, g_pyroSyncValue, kPyroGpuSyncTimeoutNs);
    if (result == PYROWAVE_SUCCESS)
    {
        g_pyroGpuSyncPending = false;
        return true;
    }

    if (g_pyroGpuSyncFailures < kPyroGpuSyncFailureLimit)
    {
        ++g_pyroGpuSyncFailures;
        if (g_pyroGpuSyncFailures == 1 || g_pyroGpuSyncFailures == kPyroGpuSyncFailureLimit)
        {
            SLog("PyroWave：GPU 同步失败 result=%d 连续=%d timeline=%llu",
                 (int)result, g_pyroGpuSyncFailures, (unsigned long long)g_pyroSyncValue);
        }
        if (g_pyroGpuSyncFailures == kPyroGpuSyncFailureLimit)
        {
            SLog("PyroWave：GPU 连续同步失败，等待已提交工作完成后降级 CPU readback");
        }
    }
    return false;
}

static int DrSetupPyrowave(int width, int height, int redrawRate)
{
    SLog("PyroWave：协商尺寸 %dx%d @%d", width, height, redrawRate);

    g_pyroWidth = width;
    g_pyroHeight = height;
    g_pyroFrames = 0;
    g_pyroFps = redrawRate;
    g_pyroClock = {};

    // 内容格式初值：PyroWave 有独立颜色契约，不在这里报 HDR
    // 缓存必须一起复位：否则新会话沿用上次的 primaries/transfer，元数据“没变”
    // 就跳过更新，内容格式永远停在初值（PQ 内容被当 SDR → 画面发灰）。
    g_pyroLastTransfer = -1;
    g_pyroLastPrimaries = -1;

    // PyroWave 颜色标志随会话复位，避免沿用上一会话的标志
    g_pyroColorFlags = -1;

    ML_SetPyroColorFlags(-1);
    const int pyroContentMode = (g_hdrMode != 0) ? 3 : 0;
    ML_SetHdrContent(pyroContentMode);
    SLog("PyroWave：内容模式初值 = %d（待颜色契约更新）", pyroContentMode);

    // 双 GPU 机器上必须让 Vulkan 和上屏 D3D11 是同一块显卡，否则共享纹理导入会失败。
    unsigned char luidBytes[8] = {};
    ML_GetAdapterLuid(luidBytes);
    pyrowave_luid luid = {};
    memcpy(luid.luid, luidBytes, sizeof(luid.luid));
    pyrowave_result devRes = pyrowave_create_device_by_compat(
        0, 0, nullptr, nullptr, &luid, VK_QUEUE_GLOBAL_PRIORITY_MEDIUM, &g_pyroDev);
    if (devRes != PYROWAVE_SUCCESS || !g_pyroDev)
    {
        SLog("PyroWave：按 LUID 创建设备失败（%d），回退默认设备", (int)devRes);
        g_pyroDev = nullptr;
        devRes = pyrowave_create_default_device(&g_pyroDev);
    }
    if (devRes != PYROWAVE_SUCCESS || !g_pyroDev)
    {
        SLog("PyroWave：创建 Vulkan 设备失败");
        g_pyroDev = nullptr;
        return -1;
    }

    pyrowave_decoder_create_info info = {};
    info.width = (uint32_t)width;
    info.height = (uint32_t)height;
    info.chroma = PYROWAVE_CHROMA_SUBSAMPLING_420;
    info.device = g_pyroDev;
    info.fragment_path = pyrowave_decoder_device_prefers_fragment_path(g_pyroDev);

    if (pyrowave_decoder_create(&info, &g_pyroDec) != PYROWAVE_SUCCESS)
    {
        SLog("PyroWave：创建解码器失败");
        pyrowave_device_destroy(g_pyroDev);
        g_pyroDev = nullptr;
        return -1;
    }

    // 先试 GPU 零拷贝路径：D3D11 共享 NV12 纹理 → Vulkan 导入 → 解码到显存。
    // 任何一步失败都回退 CPU readback（不影响出画面）。
    // 默认就用 GPU；想强制走 CPU 设 ML_PYROWAVE_GPU=0。
    g_pyroGpu = false;
    {
        const char* gpuEnv = getenv("ML_PYROWAVE_GPU");
        const bool wantGpu = !g_pyroCpuFallback && (gpuEnv == nullptr || gpuEnv[0] != '0');
        if (wantGpu && SetupPyroGpuTwoPlane(width, height))
        {
            g_pyroGpu = true;
            SLog("PyroWave：GPU 双平面解码路径就绪（%dx%d）", width, height);
        }
        else if (wantGpu)
        {
        // 三平面初始化可能只完成了一部分，导入 NV12 前先清理未提交的资源。
        pyrowave_image* images[] = { &g_pyroImage, &g_pyroImageUV2, &g_pyroImageCr };
        for (auto* image : images)
        {
            if (*image)
            {
                pyrowave_image_destroy(*image);
                *image = nullptr;
            }
        }
        memset(g_pyroViews, 0, sizeof(g_pyroViews));
        ML_PyroDestroyPlanes();
        void* sharedHandle = ML_PyroCreateShared(width, height);
        if (sharedHandle)
        {
            VkExternalMemoryImageCreateInfo externalInfo = {};
            externalInfo.sType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO;
            externalInfo.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT;

            VkImageCreateInfo imageCreate = {};
            imageCreate.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
            imageCreate.pNext = &externalInfo;
            imageCreate.imageType = VK_IMAGE_TYPE_2D;
            imageCreate.format = VK_FORMAT_G8_B8R8_2PLANE_420_UNORM;
            imageCreate.extent.width = (uint32_t)width;
            imageCreate.extent.height = (uint32_t)height;
            imageCreate.extent.depth = 1;
            imageCreate.mipLevels = 1;
            imageCreate.arrayLayers = 1;
            imageCreate.samples = VK_SAMPLE_COUNT_1_BIT;
            imageCreate.tiling = VK_IMAGE_TILING_OPTIMAL;
            imageCreate.usage = VK_IMAGE_USAGE_SAMPLED_BIT;   // NV12 只支持 SAMPLED（STORAGE 组合驱动会拒）
            imageCreate.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
            imageCreate.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;
            imageCreate.flags = 0;

            pyrowave_image_create_info imageInfo = {};
            imageInfo.device = g_pyroDev;
            imageInfo.external_handle = (pyrowave_os_handle)sharedHandle;
            imageInfo.handle_type = VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT;
            imageInfo.image_create_info = &imageCreate;

            const pyrowave_result imageResult = pyrowave_image_create(&imageInfo, &g_pyroImage);
            bool gpuOk = imageResult == PYROWAVE_SUCCESS;
            if (gpuOk) PyroImported(PyroHandles::Packed);
            SLog("PyroWave: image_create result=%d consumed=%d", (int)imageResult, (int)gpuOk);
            if (gpuOk)
            {
                gpuOk = pyrowave_image_get_image_view(g_pyroImage, VK_IMAGE_ASPECT_PLANE_0_BIT,
                                                      VK_IMAGE_USAGE_SAMPLED_BIT, &g_pyroViews[0]) == PYROWAVE_SUCCESS;
                SLog("PyroWave: view_plane0=%d", (int)gpuOk);
                if (gpuOk)
                {
                    gpuOk = pyrowave_image_get_image_view(g_pyroImage, VK_IMAGE_ASPECT_PLANE_1_BIT,
                                                          VK_IMAGE_USAGE_SAMPLED_BIT, &g_pyroViews[1]) == PYROWAVE_SUCCESS;
                    SLog("PyroWave: view_plane1=%d", (int)gpuOk);
                }
                // NV12 两平面：Cb/Cr 共用 PLANE_1（pyrowave 内部用 swizzle 合成）
                g_pyroViews[2] = g_pyroViews[1];
            }

            if (gpuOk)
            {
                pyrowave_sync_object_create_info syncInfo = {};
                syncInfo.device = g_pyroDev;
                syncInfo.external_handle = (pyrowave_os_handle)0;
                syncInfo.import_flags = VK_SEMAPHORE_IMPORT_TEMPORARY_BIT;   // 无导入句柄时允许临时信号量
                syncInfo.handle_type = VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_WIN32_BIT;
                syncInfo.semaphore_type = VK_SEMAPHORE_TYPE_TIMELINE;
                gpuOk = pyrowave_sync_object_create(&syncInfo, &g_pyroSync) == PYROWAVE_SUCCESS;
                SLog("PyroWave: sync_object_create=%d", (int)gpuOk);
            }

            if (gpuOk)
            {
                g_pyroGpu = true;
                g_pyroSyncValue = 0;
                SLog("PyroWave：GPU 解码路径就绪（共享纹理 %dx%d，零拷贝）", width, height);

                // 诊断：Vulkan 侧平面布局（offset/rowPitch），与 D3D11 NV12 期望布局对比
                VkInstance vkInst = nullptr;
                VkPhysicalDevice vkPhys = nullptr;
                VkDevice vkDev = nullptr;
                pyrowave_device_get_vk_device_handles(g_pyroDev, &vkInst, &vkPhys, &vkDev);
                HMODULE vulkanLib = GetModuleHandleA("vulkan-1.dll");
                if (vulkanLib && vkDev && g_pyroImage)
                {
                    auto getDevProc = (PFN_vkGetDeviceProcAddr)GetProcAddress(vulkanLib, "vkGetDeviceProcAddr");
                    auto getLayout = getDevProc
                        ? (PFN_vkGetImageSubresourceLayout)getDevProc(vkDev, "vkGetImageSubresourceLayout")
                        : nullptr;
                    VkImage vkImg = pyrowave_image_get_handle(g_pyroImage);
                    if (getLayout && vkImg)
                    {
                        for (uint32_t plane = 0; plane < 2; plane++)
                        {
                            VkImageSubresource sub = {};
                            sub.aspectMask = plane == 0 ? VK_IMAGE_ASPECT_PLANE_0_BIT : VK_IMAGE_ASPECT_PLANE_1_BIT;
                            VkSubresourceLayout layoutInfo = {};
                            getLayout(vkDev, vkImg, &sub, &layoutInfo);
                            SLog("PyroWave: Vulkan plane%u offset=%llu rowPitch=%llu size=%llu",
                                 plane, (unsigned long long)layoutInfo.offset,
                                 (unsigned long long)layoutInfo.rowPitch, (unsigned long long)layoutInfo.size);
                        }
                    }
                }
            }
            else
            {
                SLog("PyroWave：GPU 互操作初始化失败，回退 CPU readback");
                if (g_pyroSync) { pyrowave_sync_object_destroy(g_pyroSync); g_pyroSync = nullptr; }
                if (g_pyroImage) { pyrowave_image_destroy(g_pyroImage); g_pyroImage = nullptr; }
                ML_PyroDestroyShared();
            }
        }
        }
    }

    if (!g_pyroGpu)
    {
        if (!EnsurePyroCpuBuffers(width, height))
        {
            DrCleanupPyrowave();
            return -1;
        }

        SLog("PyroWave：解码器就绪（CPU readback %dx%d）", width, height);
    }

    ML_SetPyrowaveMode(g_pyroGpu ? 2 : 1);   // 2=GPU 零拷贝，1=CPU readback
    return 0;
}

static bool PyroUnitHasSize(PDECODE_UNIT du, uint32_t width, uint32_t height)
{
    using namespace PyroWave;
    for (PLENTRY entry = du->bufferList; entry; entry = entry->next)
    {
        if (!entry->data || entry->length <= 0) { continue; }
        auto* data = reinterpret_cast<const uint8_t*>(entry->data);
        size_t remaining = static_cast<size_t>(entry->length);
        while (remaining >= sizeof(BitstreamHeader))
        {
            BitstreamHeader header{};
            memcpy(&header, data, sizeof(header));
            if (header.extended)
            {
                BitstreamSequenceHeader sequence{};
                memcpy(&sequence, data, sizeof(sequence));
                if ((sequence.code == BITSTREAM_EXTENDED_CODE_START_OF_FRAME ||
                     sequence.code == BITSTREAM_EXTENDED_CODE_COLOR_METADATA) &&
                    sequence.width_minus_1 + 1 == width && sequence.height_minus_1 + 1 == height)
                {
                    return true;
                }
            }

            const size_t bytes = sizeof(header) + (header.extended ? 0 : header.payload_words * sizeof(uint32_t));
            if (bytes > remaining) { break; }
            data += bytes;
            remaining -= bytes;
        }
    }
    return false;
}

// Only wait for an early frame after decoding, outside all D3D locks. Never
// delay the receive thread, a queued frame, or a discontinuity after loss.
static void PacePyrowave(uint32_t frame)
{
    thread_local FrameTimer timer;
    const auto ready = FrameTimer::Clock::now();
    const double us = std::chrono::duration<double, std::micro>(ready.time_since_epoch()).count();
    const int delay = g_pyroClock.DelayUs(us, frame, g_pyroFps, LiGetPendingVideoFrames() > 0);
    if (delay > 0 && !g_stop.load())
    {
        timer.SmoothUntil(ready + std::chrono::microseconds(delay));
    }
}

static int DrSubmitPyrowave(PDECODE_UNIT du)
{
    // 超时的输出已丢弃。等同一笔提交结束后才能重用解码器或重建共享纹理。
    if (g_pyroGpuSyncPending && !WaitPyroGpuOutput())
    {
        return DR_OK;
    }

    if (g_pyroGpu && g_pyroGpuSyncFailures == kPyroGpuSyncFailureLimit)
    {
        if (!EnsurePyroCpuBuffers(g_pyroWidth, g_pyroHeight))
        {
            return DR_OK;
        }
        g_pyroGpu = false;
        g_pyroCpuFallback = true;
        ML_SetPyrowaveMode(1);
        SLog("PyroWave：GPU 工作已完成，降级 CPU readback（%dx%d）", g_pyroWidth, g_pyroHeight);
    }

    // 请求发出后仍可能收到旧尺寸帧，主机也可能拒绝。不要提前销毁旧解码器。
    uint64_t target = g_pyroTargetSize.load();
    const int targetW = static_cast<int>(target >> 32);
    const int targetH = static_cast<int>(static_cast<uint32_t>(target));
    if (targetW > 0 && targetH > 0 && (targetW != g_pyroWidth || targetH != g_pyroHeight) &&
        PyroUnitHasSize(du, targetW, targetH) && g_pyroTargetSize.compare_exchange_strong(target, 0))
    {
        SLog("PyroWave：收到目标序列头，重建解码器 %dx%d → %dx%d", g_pyroWidth, g_pyroHeight, targetW, targetH);
        DrCleanupPyrowave();
        if (DrSetupPyrowave(targetW, targetH, g_pyroFps) != 0)
        {
            SLog("PyroWave：按目标尺寸重建失败");
            return DR_OK;
        }
    }

    // PyroWave 的 HOST_PROCESSING_LATENCY 由 common-c 的 TLV 解析填进 DECODE_UNIT（单位 0.1ms）
    if (du->frameHostProcessingLatency)
    {
        g_hostLatencyTenthMs = du->frameHostProcessingLatency;
    }

    for (PLENTRY e = du->bufferList; e; e = e->next)
    {
        if (e->data && e->length > 0)
        {
            pyrowave_decoder_push_packet(g_pyroDec, e->data, (size_t)e->length);
        }
    }

    if (!pyrowave_decoder_decode_is_ready(g_pyroDec, true))
    {
        return DR_OK;
    }

    // 按主机真正下发的 PyroWave 颜色契约判定内容格式（不靠客户端猜）：
    //   PQ              → 1 HDR10/PQ 直出
    //   HLG             → 2 HLG→PQ 转换
    //   BT.2020 + BT.709 传输 → 3 十位 SDR（主机“请求 HDR 但捕获侧没有 HDR”时的降级，
    //                            按 PQ 直出会整屏过曝）
    //   BT.709          → 0 SDR
    // 注意：缓存必须跨会话重置（DrSetupPyrowave 里复位为 -1），否则第二次进串流时
    // 颜色元数据和上次相同 → 跳过更新 → 停在 DrSetup 的初值 3 → PQ 内容被当 SDR 处理（发灰）。
    {
        pyrowave_color_metadata cm = {};
        if (pyrowave_decoder_get_color_metadata(g_pyroDec, &cm))
        {
            const int contentMode =
                cm.transfer == PYROWAVE_TRANSFER_PQ ? 1 :
                cm.transfer == PYROWAVE_TRANSFER_HLG ? 2 :
                (cm.primaries == PYROWAVE_COLOR_PRIMARIES_BT2020 ? 3 : 0);
            const bool uninitialized = contentMode == 0 && g_hdrMode != 0;
            const int colorFlags =
                (cm.range == PYROWAVE_YCBCR_FULL ? 1 : 0) |
                (cm.transform == PYROWAVE_YCBCR_BT2020 ? 2 : 0);
            if (!uninitialized && colorFlags != g_pyroColorFlags)
            {
                g_pyroColorFlags = colorFlags;
                ML_SetPyroColorFlags(colorFlags);
                SLog("PyroWave 颜色标志：flags=%d (fullRange=%d, matrix2020=%d)", colorFlags,
                     (colorFlags & 1) ? 1 : 0, (colorFlags & 2) ? 1 : 0);
            }
            if (!uninitialized && ((int)cm.transfer != g_pyroLastTransfer ||
                                   (int)cm.primaries != g_pyroLastPrimaries))
            {
                g_pyroLastTransfer = (int)cm.transfer;
                g_pyroLastPrimaries = (int)cm.primaries;
                SLog("PyroWave 颜色契约：primaries=%d transfer=%d transform=%d range=%d → 内容格式 %d",
                     (int)cm.primaries, (int)cm.transfer, (int)cm.transform, (int)cm.range, contentMode);
                ML_SetHdrContent(contentMode);
            }
        }
    }

    if (g_pyroGpu)
    {
        pyrowave_gpu_buffers gpuBuffers = {};
        gpuBuffers.planes[0] = g_pyroViews[0];
        gpuBuffers.planes[1] = g_pyroViews[1];
        gpuBuffers.planes[2] = g_pyroViews[2];

        pyrowave_sync_point syncPoint = {};
        syncPoint.semaphore = pyrowave_sync_object_get_semaphore(g_pyroSync);
        syncPoint.value = ++g_pyroSyncValue;

        pyrowave_gpu_sync_operation release = {};
        release.sync = syncPoint;

        const auto t0 = std::chrono::steady_clock::now();
        const pyrowave_result gpuResult = pyrowave_decoder_decode_gpu_buffer(g_pyroDec, nullptr, &release, &gpuBuffers);
        if (gpuResult == PYROWAVE_SUCCESS)
        {
            g_pyroGpuSyncPending = true;
            if (!WaitPyroGpuOutput())
            {
                return DR_OK;
            }
            g_pyroGpuSyncFailures = 0;
            const double gpuMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
            ML_ReportDecodeMs(gpuMs);
            PacePyrowave(du->frameNumber);
            // PyroWave 的帧率按解码单元计（Present 成败无关）；mlrender 对 pyro 不再按 Present 计数
            ML_ReportDecodedFrame();
            if (g_pyroTwoPlane)
            {
                ML_PyroPresentShared3();
            }
            else
            {
                ML_PyroPresentShared();    // 整张 NV12 路径
            }
            if (g_pyroFrames++ == 0)
            {
                SLog("PyroWave：首帧 GPU 解码成功 %dx%d", g_pyroWidth, g_pyroHeight);
            }
            return DR_OK;
        }

        SLog("PyroWave：GPU 解码提交失败 result=%d，丢弃本帧", (int)gpuResult);
        return DR_OK;
    }

    pyrowave_cpu_buffer buf = {};
    buf.data[0] = g_pyroPlane[0];
    buf.data[1] = g_pyroPlane[1];
    buf.data[2] = g_pyroPlane[2];
    buf.row_stride_in_bytes[0] = g_pyroStride[0];
    buf.row_stride_in_bytes[1] = g_pyroStride[1];
    buf.row_stride_in_bytes[2] = g_pyroStride[2];
    buf.plane_size_in_bytes[0] = g_pyroStride[0] * (size_t)g_pyroHeight;
    buf.plane_size_in_bytes[1] = g_pyroStride[1] * (size_t)((g_pyroHeight + 1) / 2);
    buf.plane_size_in_bytes[2] = g_pyroStride[2] * (size_t)((g_pyroHeight + 1) / 2);
    buf.width = (uint32_t)g_pyroWidth;
    buf.height = (uint32_t)g_pyroHeight;
    buf.format = PYROWAVE_CPU_BUFFER_FORMAT_YUV420P;

    const auto decodeStart = std::chrono::steady_clock::now();
    const pyrowave_result result = pyrowave_decoder_decode_cpu_buffer_synchronous(g_pyroDec, &buf);
    const double decodeMs = std::chrono::duration<double, std::milli>(
        std::chrono::steady_clock::now() - decodeStart).count();
    ML_ReportDecodeMs(decodeMs);
    if (result == PYROWAVE_SUCCESS)
    {
        PacePyrowave(du->frameNumber);
        ML_PushYuvFrame(g_pyroPlane[0], g_pyroPlane[1], g_pyroPlane[2],
                        (int)g_pyroStride[0], (int)g_pyroStride[1], (int)g_pyroStride[2],
                        g_pyroWidth, g_pyroHeight);
        ML_ReportDecodedFrame();   // CPU 回退路径也要计帧，否则降级后 fps 恒 0
        if (g_pyroFrames++ == 0)
        {
            SLog("PyroWave：首帧解码成功 %dx%d（Y=%u）", g_pyroWidth, g_pyroHeight,
                 (unsigned)g_pyroPlane[0][0]);
        }
    }
    else if ((g_pyroFrames % 60) == 0)
    {
        SLog("PyroWave：解码失败 result=%d", (int)result);
    }

    return DR_OK;
}

// 控制流热切换分辨率：记下目标尺寸，下一个解码单元到达时按它重建 PyroWave 解码器。
extern "C" __declspec(dllexport) void MS_SetPyrowaveTargetSize(int width, int height)
{
    const uint64_t size = width > 0 && height > 0
        ? (static_cast<uint64_t>(width) << 32) | static_cast<uint32_t>(height) : 0;
    g_pyroTargetSize.store(size);
    SLog("PyroWave：目标尺寸 %dx%d（待重建）", width, height);
}

// 方案 B 最小验证：两张单平面共享纹理（R8 = Y、R8G8 = UV）分别导入 Vulkan，
// 让 PyroWave 直接解码到这两个视图（planes[1]==planes[2] 复用 UV）。
static bool SetupPyroGpuTwoPlane(int width, int height)
{
    void* handleY = ML_PyroCreateSharedY(width, height);
    void* handleCb = ML_PyroCreateSharedCb(width, height);
    void* handleCr = ML_PyroCreateSharedCr(width, height);
    if (!handleY || !handleCb || !handleCr)
    {
        SLog("PyroWave：三平面共享纹理创建失败");
        return false;
    }

    const uint32_t chromaW = (uint32_t)((width + 1) / 2);
    const uint32_t chromaH = (uint32_t)((height + 1) / 2);

    pyrowave_image* targets[3] = { &g_pyroImage, &g_pyroImageUV2, &g_pyroImageCr };
    void* handles[3] = { handleY, handleCb, handleCr };

    for (int i = 0; i < 3; i++)
    {
        VkExternalMemoryImageCreateInfo externalInfo = {};
        externalInfo.sType = VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO;
        externalInfo.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT;

        VkImageCreateInfo imageCreate = {};
        imageCreate.sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO;
        imageCreate.pNext = &externalInfo;
        imageCreate.imageType = VK_IMAGE_TYPE_2D;
        // HDR 会话用 R16_UNORM（pyrowave.h：HDR10 基本要求 16-bit 中间平面；
        // R8 会加 dithering，纯色区出现杂色噪点）。必须和 D3D11 共享纹理格式一致。
        imageCreate.format = (g_hdrMode != 0) ? VK_FORMAT_R16_UNORM : VK_FORMAT_R8_UNORM;
        imageCreate.extent.width = (i == 0) ? (uint32_t)width : chromaW;
        imageCreate.extent.height = (i == 0) ? (uint32_t)height : chromaH;
        imageCreate.extent.depth = 1;
        imageCreate.mipLevels = 1;
        imageCreate.arrayLayers = 1;
        imageCreate.samples = VK_SAMPLE_COUNT_1_BIT;
        imageCreate.tiling = VK_IMAGE_TILING_OPTIMAL;
        imageCreate.usage = VK_IMAGE_USAGE_SAMPLED_BIT;
        imageCreate.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
        imageCreate.initialLayout = VK_IMAGE_LAYOUT_UNDEFINED;

        pyrowave_image_create_info imageInfo = {};
        imageInfo.device = g_pyroDev;
        imageInfo.external_handle = (pyrowave_os_handle)handles[i];
        imageInfo.handle_type = VK_EXTERNAL_MEMORY_HANDLE_TYPE_D3D11_TEXTURE_BIT;
        imageInfo.image_create_info = &imageCreate;

        const pyrowave_result r = pyrowave_image_create(&imageInfo, targets[i]);
        if (r == PYROWAVE_SUCCESS) PyroImported(i);
        SLog("PyroWave: three-plane image_create[%d]=%d consumed=%d", i, (int)r, int(r == PYROWAVE_SUCCESS));
        if (r != PYROWAVE_SUCCESS)
        {
            return false;
        }
    }

    for (int i = 0; i < 3; i++)
    {
        const pyrowave_result r = pyrowave_image_get_image_view(*targets[i], VK_IMAGE_ASPECT_COLOR_BIT,
                                                                VK_IMAGE_USAGE_SAMPLED_BIT, &g_pyroViews[i]);
        SLog("PyroWave: three-plane view[%d]=%d", i, (int)r);
        if (r != PYROWAVE_SUCCESS)
        {
            return false;
        }
    }

    pyrowave_sync_object_create_info syncInfo = {};
    syncInfo.device = g_pyroDev;
    syncInfo.external_handle = (pyrowave_os_handle)0;
    syncInfo.handle_type = VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_WIN32_BIT;
    syncInfo.semaphore_type = VK_SEMAPHORE_TYPE_TIMELINE;
    syncInfo.import_flags = VK_SEMAPHORE_IMPORT_TEMPORARY_BIT;

    const pyrowave_result syncRes = pyrowave_sync_object_create(&syncInfo, &g_pyroSync);
    SLog("PyroWave: three-plane sync_object_create=%d", (int)syncRes);
    if (syncRes != PYROWAVE_SUCCESS)
    {
        return false;
    }

    g_pyroTwoPlane = true;
    return true;
}

static void DrCleanupPyrowave()
{
    const auto start = GetTickCount64();
    const bool active = g_pyroDev != nullptr;
    if (active) SLog("PyroWave: cleanup begin");
    if (g_pyroDec)
    {
        // 由 libpyrowave 回收队列引用，D3D11 共享对象保留到 Vulkan 设备销毁后。
        pyrowave_decoder_destroy(g_pyroDec);
        g_pyroDec = nullptr;
    }
    if (g_pyroSync)
    {
        pyrowave_sync_object_destroy(g_pyroSync);
        g_pyroSync = nullptr;
    }
    if (g_pyroImage)
    {
        pyrowave_image_destroy(g_pyroImage);
        g_pyroImage = nullptr;
    }
    if (g_pyroImageUV2)
    {
        pyrowave_image_destroy(g_pyroImageUV2);
        g_pyroImageUV2 = nullptr;
    }
    if (g_pyroImageCr)
    {
        pyrowave_image_destroy(g_pyroImageCr);
        g_pyroImageCr = nullptr;
    }

    for (int i = 0; i < 3; i++)
    {
        free(g_pyroPlane[i]);
        g_pyroPlane[i] = nullptr;
    }
    if (g_pyroDev)
    {
        pyrowave_device_destroy(g_pyroDev);
        g_pyroDev = nullptr;
    }
    if (active) SLog("PyroWave: device released after %llu ms", GetTickCount64() - start);
    ML_PyroDestroyShared();
    ML_PyroDestroyPlanes();
    if (active) SLog("PyroWave: cleanup finished after %llu ms", GetTickCount64() - start);
    memset(g_pyroViews, 0, sizeof(g_pyroViews));
    g_pyroGpu = false;
    g_pyroTwoPlane = false;
    g_pyroGpuSyncPending = false;
    g_pyroSyncValue = 0;
    ML_SetPyrowaveMode(0);
}

DECODER_RENDERER_CALLBACKS g_videoCb;
AUDIO_RENDERER_CALLBACKS g_audioCb;
bool g_callbacksReady = false;

// 主机证书 pin：配对时记录的服务器证书 SHA256（hex 小写）。空 = 未 pin（老记录），放行。
std::string g_pinnedCertSha256;

// TLS 校验回调：对端证书的 SHA256 必须与 pin 一致，否则拒绝连接。
int VerifyPinnedCert(int preverify, X509_STORE_CTX* ctx)
{
    (void)preverify;
    if (g_pinnedCertSha256.empty())
    {
        return 1;
    }

    X509* cert = X509_STORE_CTX_get_current_cert(ctx);
    if (!cert)
    {
        return 0;
    }

    unsigned char md[EVP_MAX_MD_SIZE] = {};
    unsigned int mdLen = 0;
    if (X509_digest(cert, EVP_sha256(), md, &mdLen) != 1 || mdLen == 0)
    {
        return 0;
    }

    char hex[EVP_MAX_MD_SIZE * 2 + 1] = {};
    for (unsigned int i = 0; i < mdLen; i++)
    {
        sprintf_s(hex + i * 2, 3, "%02x", md[i]);
    }

    const bool ok = g_pinnedCertSha256 == hex;
    if (!ok)
    {
        SLog("主机证书不匹配！pin=%s 实际=%s", g_pinnedCertSha256.c_str(), hex);
    }
    return ok ? 1 : 0;
}

// ---------------------------------------------------------------- 日志

// 和 mlrender 一样写 exe 目录的 decoder.log，方便一次看到网络 + 解码两条线
void SLog(const char* fmt, ...)
{
    char line[4096];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);

    SYSTEMTIME st;
    GetLocalTime(&st);

    // 日志统一落 %LOCALAPPDATA%\MoonlightForPC（见 logpath.h），安装版才写得进去
    FILE* f = ML_OpenLogFile("decoder.log");
    if (f)
    {
        fprintf(f, "%02d:%02d:%02d.%03d [session] %s\n",
                st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, line);
        fclose(f);
    }
}

const char* PhaseName(Phase phase)
{
    switch (phase)
    {
    case Phase::Idle:      return "idle";
    case Phase::Starting:  return "starting";
    case Phase::Streaming: return "streaming";
    case Phase::Failed:    return "failed";
    case Phase::Stopped:   return "stopped";
    }
    return "?";
}

// 唯一入口：改阶段 + 写日志
void SetStage(Phase phase, const char* fmt, ...)
{
    char text[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);

    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        g_phase = phase;
        g_stage = text;
    }
    SLog("[%s] %s", PhaseName(phase), text);
}

void Fail(const char* fmt, ...)
{
    char text[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(text, sizeof(text), fmt, ap);
    va_end(ap);

    std::string stage = std::string("失败：") + text;
    SetStage(Phase::Failed, "%s", stage.c_str());
}

// ---------------------------------------------------------------- 会话结束分类 / 重连状态

// 启动前在同一临界区内完成“重连终态最终校验 + 清零”，避免与迟到的 ClConnectionTerminated 回调竞态：
// 若检查通过后回调先写入显式主机终止，不可能被随后的清零覆盖（清零只发生在本锁内且以当时状态为准）。
bool TryResetEndInfoForStart(bool resumeOnly, int& originalAppId)
{
    std::lock_guard<std::mutex> lock(g_endLock);
    if (resumeOnly)
    {
        const int prevKind = g_endKind;
        if (prevKind == EndAppExit || prevKind == EndHostError || prevKind == EndNoGame ||
            prevKind == EndRefused || prevKind == EndServiceStopped)
        {
            return false;
        }
        if (g_originalAppId <= 0)
        {
            return false;
        }
    }
    originalAppId = g_originalAppId;
    g_endKind = EndNone;
    g_endError = 0;
    g_endHostNotified = 0;
    return true;
}

void SetEndInfo(int kind, int errorCode, int hostNotified)
{
    int existingKind = EndNone;
    bool ignored = false;
    {
        std::lock_guard<std::mutex> lock(g_endLock);
        existingKind = g_endKind;
        // 显式主机终止（AppExit / 收到 Termination 包的 HostError）优先级最高：
        // 重连启动失败（如 LiStartConnection 失败的竞态）绝不能用 Unknown 等软错误覆盖它。
        const bool existingExplicit = g_endKind == EndAppExit ||
                                      (g_endKind == EndHostError && g_endHostNotified != 0);
        if (existingExplicit)
        {
            ignored = true;
        }
        else
        {
            g_endKind = kind;
            g_endError = errorCode;
            g_endHostNotified = hostNotified;
        }
    }
    if (ignored)
    {
        SLog("end info: 忽略软错误 kind=%d error=%d（已有显式主机终态 kind=%d）", kind, errorCode, existingKind);
    }
}

// Winsock 错误细分（终态与重连失败共用，绝不把整个 10000..12000 段都当网络错误）：
//   NetworkError(4)：仅明确超时/不可达/网络不可用/网络重置（可重试）；
//   ServiceStopped(8)：WSAECONNREFUSED（服务端口拒绝，直接关不重试）；
//   Unknown(5)：WSAECONNRESET/WSAECONNABORTED（对端复位或中止：可能是 Sunshine 重启也可能是网络，交给上层探测）；
//   HostError(3)：WSAEINTR/非法/权限/其它非网络错误（不重试）。
int ClassifyWinsockError(int code)
{
    switch (code)
    {
    case WSAECONNREFUSED:
        return EndServiceStopped;
    case WSAETIMEDOUT:
    case WSAENETUNREACH:
    case WSAEHOSTUNREACH:
    case WSAEHOSTDOWN:
    case WSAENETDOWN:
    case WSAENETRESET:
    case WSAHOST_NOT_FOUND:   // 名字解析失败：网络/DNS 暂不可用
    case WSATRY_AGAIN:
        return EndNetworkError;
    case WSAECONNRESET:
    case WSAECONNABORTED:
        return EndUnknown;
    default:
        return EndHostError;
    }
}

// 把 MLC 的 connectionTerminated(errorCode) 归类成独立的结束状态（不依赖日志字符串）。
// 显式 Termination 包在 MLC 里会被归一成 0（应用退出）/ -102 / -103 / -104；
// -1 是 ENet/控制流歧义，归 Unknown；-100/-101 是“视频流量/完整帧超时”，不等于断网，也归 Unknown（交上层探测）；
// 10000..12999 的 Winsock 错误按具体码细分（见 ClassifyWinsockError）；<-104 的负值是主机原始 HRESULT。
void RecordTerminationInfo(int errorCode)
{
    int kind = EndUnknown;
    int hostNotified = 0;
    if (errorCode == ML_ERROR_GRACEFUL_TERMINATION)
    {
        kind = EndAppExit;
        hostNotified = 1;
    }
    else if (errorCode == ML_ERROR_UNEXPECTED_EARLY_TERMINATION ||
             errorCode == ML_ERROR_PROTECTED_CONTENT ||
             errorCode == ML_ERROR_FRAME_CONVERSION)
    {
        kind = EndHostError;
        hostNotified = 1;
    }
    else if (errorCode == ML_ERROR_NO_VIDEO_TRAFFIC || errorCode == ML_ERROR_NO_VIDEO_FRAME)
    {
        kind = EndUnknown;   // 视频流量/完整帧超时：不等于断网，也不等于主机终止；交上层探测决定
        hostNotified = 0;
    }
    else if (errorCode == -1)
    {
        kind = EndUnknown;
    }
    else if (errorCode >= 10000 && errorCode <= 12999)
    {
        kind = ClassifyWinsockError(errorCode);
    }
    else if (errorCode > 0)
    {
        kind = EndHostError;
        hostNotified = 1;   // 主机短终止码（非 Winsock 范围）
    }
    else if (errorCode < ML_ERROR_FRAME_CONVERSION)
    {
        kind = EndHostError;
        hostNotified = 1;   // 主机原始 HRESULT（如 0x8003xxxx）
    }

    int existingKind = EndNone;
    int existingNotified = 0;
    bool recorded = false;
    {
        std::lock_guard<std::mutex> lock(g_endLock);
        existingKind = g_endKind;
        existingNotified = g_endHostNotified;

        // 优先级：显式主机终止（AppExit / hostNotified HostError）> 重连终态(6/7/8) > 回调的网络/未知分类 > 本地 Graceful 占位。
        // 1) 已有显式主机终止：保留第一次记录，任何迟到回调/软错误都不覆盖。
        // 2) 新到的是显式主机终止：覆盖任何非显式状态（含本地占位、网络/未知、软失败）。
        // 3) 新到的是非显式（Network/Unknown）：只覆盖空/本地占位/回调查找类状态，不覆盖 6/7/8 与显式终态。
        const bool existingExplicit = existingKind == EndAppExit ||
                                      (existingKind == EndHostError && existingNotified != 0);
        const bool newExplicit = kind == EndAppExit ||
                                 (kind == EndHostError && hostNotified != 0);
        bool keepExisting;
        if (existingExplicit)
        {
            keepExisting = true;
        }
        else if (newExplicit)
        {
            keepExisting = false;
        }
        else if (existingKind == EndNone || existingKind == EndGraceful ||
                 existingKind == EndNetworkError || existingKind == EndUnknown)
        {
            keepExisting = false;
        }
        else
        {
            keepExisting = true;   // 保留已有的 6/7/8 等更强终态
        }

        if (!keepExisting)
        {
            g_endKind = kind;
            g_endError = errorCode;
            g_endHostNotified = hostNotified;
            recorded = true;
        }
    }
    if (recorded)
    {
        SLog("end info: kind=%d error=%d hostNotified=%d", kind, errorCode, hostNotified);
    }
    else
    {
        SLog("end info: 忽略迟到的终止回调 error=%d（已有 kind=%d hostNotified=%d）", errorCode, existingKind, existingNotified);
    }
}

// MS_Stop：只有此前没有任何终态（kind==0）时才记本地正常终止；绝不覆盖已有的真实中断分类。
void RecordLocalStopIfNone()
{
    {
        std::lock_guard<std::mutex> lock(g_endLock);
        if (g_endKind != EndNone)
        {
            return;
        }
        g_endKind = EndGraceful;
        g_endError = 0;
        g_endHostNotified = 0;
    }
    SLog("end info: kind=%d（本地 MS_Stop）", EndGraceful);
}

// ---------------------------------------------------------------- 小工具

std::string Trim(const std::string& s)
{
    size_t b = 0;
    size_t e = s.size();
    while (b < e && (s[b] == ' ' || s[b] == '\t' || s[b] == '\r' || s[b] == '\n')) { b++; }
    while (e > b && (s[e - 1] == ' ' || s[e - 1] == '\t' || s[e - 1] == '\r' || s[e - 1] == '\n')) { e--; }
    return s.substr(b, e - b);
}

// 从 XML 里抠 <tag>value</tag>；Sunshine 的响应没有 CDATA，够用
std::string XmlTag(const std::string& xml, const char* tag)
{
    const std::string open = std::string("<") + tag;
    size_t pos = 0;

    while ((pos = xml.find(open, pos)) != std::string::npos)
    {
        size_t after = pos + open.size();
        if (after >= xml.size())
        {
            return {};
        }

        // 标签名必须到此为止，避免 <state> 命中 <statexyz>
        const char c = xml[after];
        if (c != '>' && c != '/' && c != ' ' && c != '\t' && c != '\r' && c != '\n')
        {
            pos = after;
            continue;
        }

        size_t gt = xml.find('>', after);
        if (gt == std::string::npos)
        {
            return {};
        }
        if (xml[gt - 1] == '/')
        {
            return {}; // 自闭合标签
        }

        const std::string close = std::string("</") + tag;
        size_t end = xml.find(close, gt + 1);
        if (end == std::string::npos)
        {
            return {};
        }
        return Trim(xml.substr(gt + 1, end - gt - 1));
    }
    return {};
}

// Sunshine 把真正的状态码写在 XML 根节点上（HTTP 层可能仍是 200）：
//   <root status_code="401" status_message="The client is not authorized..."/>
std::string XmlAttribute(const std::string& xml, const char* name)
{
    const std::string needle = std::string(name) + "=\"";
    const size_t pos = xml.find(needle);
    if (pos == std::string::npos)
    {
        return {};
    }
    const size_t begin = pos + needle.size();
    const size_t end = xml.find('"', begin);
    if (end == std::string::npos)
    {
        return {};
    }
    return xml.substr(begin, end - begin);
}

std::string HexLower(const char* data, int len)
{
    static const char* kHex = "0123456789abcdef";
    std::string out;
    out.reserve((size_t)len * 2);
    for (int i = 0; i < len; ++i)
    {
        const unsigned char b = (unsigned char)data[i];
        out.push_back(kHex[b >> 4]);
        out.push_back(kHex[b & 0x0F]);
    }
    return out;
}

bool FileExists(const std::string& path)
{
    if (path.empty())
    {
        return false;
    }
    const DWORD attr = GetFileAttributesA(path.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

std::string SslErrorText()
{
    const unsigned long code = ERR_get_error();
    if (code == 0)
    {
        return "socket 错误 " + std::to_string(WSAGetLastError());
    }
    char buf[256] = {};
    ERR_error_string_n(code, buf, sizeof(buf));
    return buf;
}

// 大小写不敏感地在响应头里找某个字段，返回值起点（找不到返回 npos）
size_t FindHeaderValue(const std::string& head, const char* name)
{
    std::string lower;
    lower.reserve(head.size());
    for (char c : head)
    {
        lower.push_back((c >= 'A' && c <= 'Z') ? (char)(c - 'A' + 'a') : c);
    }

    std::string needle = "\r\n";
    needle += name;
    needle += ":";

    const size_t pos = lower.find(needle);
    if (pos == std::string::npos)
    {
        return std::string::npos;
    }
    return pos + needle.size();
}

// ---------------------------------------------------------------- HTTPS GET

struct HttpResponse
{
    int status = 0;
    int connectError = 0;   // TCP 建连失败时的 Winsock 错误码（0 = 未建连失败/其他阶段失败）
    bool tlsFailed = false;       // TLS 握手失败（证书校验失败之外的原因）
    bool certVerifyFailed = false;   // 对端证书/指纹校验失败（身份问题，不可重试）
    std::string body;
    std::string error;
};

// 重连阶段 HTTPS 失败归类：
//   HTTP 5xx → 服务不可用(8)；TCP 建连错误按具体 Winsock 码细分（拒绝→8，复位/中止→5，超时/不可达→4，其它非网络→3 不重试）；
//   证书/指纹/TLS 握手等身份问题 → 明确拒绝(7)；网络读/写失败 → 网络错误(4)，可继续有限重试。
int ClassifyHttpFailure(const HttpResponse& resp)
{
    if (resp.status >= 500)
    {
        return EndServiceStopped;
    }
    if (resp.connectError != 0)
    {
        return ClassifyWinsockError(resp.connectError);
    }
    if (resp.certVerifyFailed || resp.tlsFailed)
    {
        return EndRefused;
    }
    return EndNetworkError;
}

// 统一的"真实状态码 + 错误说明"：优先 XML 里的，其次 HTTP 状态行
int ResponseStatus(const HttpResponse& resp, std::string& message)
{
    message = XmlAttribute(resp.body, "status_message");
    const std::string code = XmlAttribute(resp.body, "status_code");
    if (!code.empty())
    {
        return atoi(code.c_str());
    }
    return resp.status;
}

// 建连：IPv4 优先（主机名常常同时解析出 IPv6 链路本地地址，直接连它要白等 20 秒超时），
// 非阻塞 connect + select，单个地址最多等 timeoutMs。
// outLastError（可空）：失败时返回最后一个 Winsock 错误码，供重连时区分“服务端口拒绝”与网络不可达。
bool ConnectSocket(const std::string& host, int port, int timeoutMs, SOCKET& outSock, int* outLastError = nullptr)
{
    outSock = INVALID_SOCKET;
    if (outLastError)
    {
        *outLastError = 0;
    }

    addrinfo hints = {};
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_protocol = IPPROTO_TCP;

    char portText[16] = {};
    sprintf_s(portText, "%d", port);

    addrinfo* addrs = nullptr;
    if (getaddrinfo(host.c_str(), portText, &hints, &addrs) != 0 || !addrs)
    {
        if (outLastError)
        {
            *outLastError = WSAHOST_NOT_FOUND;   // 名字解析失败：按网络问题处理
        }
        return false;
    }

    std::vector<addrinfo*> ordered;
    for (addrinfo* ai = addrs; ai; ai = ai->ai_next)
    {
        if (ai->ai_family == AF_INET) { ordered.push_back(ai); }
    }
    for (addrinfo* ai = addrs; ai; ai = ai->ai_next)
    {
        if (ai->ai_family != AF_INET) { ordered.push_back(ai); }
    }

    int lastError = 0;
    for (addrinfo* ai : ordered)
    {
        SOCKET s = socket(ai->ai_family, ai->ai_socktype, ai->ai_protocol);
        if (s == INVALID_SOCKET)
        {
            lastError = WSAGetLastError();
            continue;
        }

        u_long nonBlocking = 1;
        ioctlsocket(s, FIONBIO, &nonBlocking);

        bool connected = false;
        if (connect(s, ai->ai_addr, (int)ai->ai_addrlen) == 0)
        {
            connected = true;
        }
        else
        {
            const int immediateError = WSAGetLastError();
            if (immediateError == WSAEWOULDBLOCK)
            {
                fd_set writable;
                FD_ZERO(&writable);
                FD_SET(s, &writable);

                timeval tv = {};
                tv.tv_sec = timeoutMs / 1000;
                tv.tv_usec = (timeoutMs % 1000) * 1000;

                const int ready = select(0, nullptr, &writable, nullptr, &tv);
                if (ready > 0)
                {
                    int socketError = 0;
                    int len = (int)sizeof(socketError);
                    getsockopt(s, SOL_SOCKET, SO_ERROR, (char*)&socketError, &len);
                    connected = (socketError == 0);
                    if (!connected)
                    {
                        lastError = socketError != 0 ? socketError : WSAECONNREFUSED;
                    }
                }
                else if (ready == 0)
                {
                    lastError = WSAETIMEDOUT;
                }
                else
                {
                    lastError = WSAGetLastError();
                }
            }
            else
            {
                lastError = immediateError;
            }
        }

        if (connected)
        {
            nonBlocking = 0;
            ioctlsocket(s, FIONBIO, &nonBlocking);
            outSock = s;
            break;
        }

        closesocket(s);
    }

    freeaddrinfo(addrs);
    if (outSock == INVALID_SOCKET && outLastError)
    {
        *outLastError = lastError != 0 ? lastError : WSAETIMEDOUT;
    }
    return outSock != INVALID_SOCKET;
}

// 带客户端证书的 HTTPS GET。Sunshine 是自签证书，verify 一律关掉；
// 身份靠客户端证书（Qt 版已经配对好了）来认定。
bool HttpsGet(const std::string& host, const std::string& target, int timeoutMs, HttpResponse& out)
{
    out = HttpResponse();

    if (!g_tls)
    {
        out.error = "TLS 未初始化（先调 MS_Init）";
        return false;
    }

    // --- 建连 ---
    SOCKET sock = INVALID_SOCKET;
    const int connectTimeoutMs = timeoutMs < 10000 ? timeoutMs : 10000;
    int connectError = 0;
    if (!ConnectSocket(host, g_httpsPort, connectTimeoutMs, sock, &connectError))
    {
        out.connectError = connectError;
        out.error = "连不上 " + host + ":" + std::to_string(g_httpsPort) +
                    "（WSA=" + std::to_string(connectError) + "）";
        return false;
    }

    // TLS 握手仍快速失败；/resume 可能在响应前重建显示器、探测编码器。
    const int handshakeMs = timeoutMs < 3000 ? timeoutMs : 3000;
    const int firstByteTimeoutMs = timeoutMs == kLaunchTimeoutMs ? 12000 : handshakeMs;
    DWORD rcv = (DWORD)handshakeMs;
    DWORD snd = 10000;
    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&rcv, sizeof(rcv));
    setsockopt(sock, SOL_SOCKET, SO_SNDTIMEO, (const char*)&snd, sizeof(snd));
    g_httpSocket = sock;

    // --- TLS 握手 ---
    SSL* ssl = SSL_new(g_tls);
    if (!ssl)
    {
        out.error = "SSL_new 失败：" + SslErrorText();
        SOCKET expected = sock;
        g_httpSocket.compare_exchange_strong(expected, INVALID_SOCKET);
        closesocket(sock);
        return false;
    }

    SSL_set_fd(ssl, (int)sock);
    SSL_set_tlsext_host_name(ssl, host.c_str());   // SNI：Sunshine 不看，但留着无害
    SSL_set_connect_state(ssl);

    bool ok = (SSL_connect(ssl) == 1);
    if (!ok)
    {
        out.tlsFailed = true;
        const long verifyResult = SSL_get_verify_result(ssl);
        if (verifyResult != X509_V_OK)
        {
            out.certVerifyFailed = true;   // 证书 pin 不匹配 / 对端证书校验失败：身份问题，重连时归 Refused 不重试
            out.error = "主机证书校验失败（verify=" + std::to_string(verifyResult) + "）：" + SslErrorText();
        }
        else
        {
            out.error = "TLS 握手失败：" + SslErrorText();
        }
    }

    // --- 发请求 ---
    if (ok)
    {
        const std::string req =
            "GET " + target + " HTTP/1.1\r\n"
            "Host: " + host + ":" + std::to_string(g_httpsPort) + "\r\n"
            "Accept: */*\r\n"
            "User-Agent: MoonlightWinUI/0.1\r\n"
            "Connection: close\r\n"
            "\r\n";

        int sent = 0;
        const int total = (int)req.size();
        while (sent < total)
        {
            const int n = SSL_write(ssl, req.data() + sent, total - sent);
            if (n <= 0)
            {
                out.error = "发送请求失败：" + SslErrorText();
                ok = false;
                break;
            }
            sent += n;
        }
    }

    // --- 读到 EOF（Connection: close，Sunshine 会给 Content-Length）---
    if (ok)
    {
        std::string raw;
        std::vector<char> buf(16384);
        if (firstByteTimeoutMs != handshakeMs)
        {
            DWORD waitMs = (DWORD)firstByteTimeoutMs;
            setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&waitMs, sizeof(waitMs));
        }

        // 非阻塞 socket 上 SSL_read 返回 WANT_READ / WSA_IO_PENDING(997) 完全正常
        // （数据还没到）。以前把它当失败，导致网络刚恢复时一次重连白白失败。
        const ULONGLONG readDeadline = GetTickCount64() + (ULONGLONG)timeoutMs;
        for (;;)
        {
            const int n = SSL_read(ssl, buf.data(), (int)buf.size());
            if (n > 0)
            {
                if (raw.empty() && timeoutMs > firstByteTimeoutMs)
                {
                    // 已经收到首块：后续按原超时读，避免大响应体被截断
                    DWORD wide = (DWORD)timeoutMs;
                    setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, (const char*)&wide, sizeof(wide));
                }

                raw.append(buf.data(), (size_t)n);
                continue;
            }

            const int err = SSL_get_error(ssl, n);
            if (err == SSL_ERROR_ZERO_RETURN)
            {
                break; // 对端干净关闭
            }
            if (err == SSL_ERROR_SYSCALL && n == 0)
            {
                break; // 没发 close_notify 直接断，数据仍是完整的
            }

            const int sockErr = WSAGetLastError();
            const bool transient = (err == SSL_ERROR_WANT_READ || err == SSL_ERROR_WANT_WRITE ||
                                    sockErr == WSA_IO_PENDING || sockErr == WSAEWOULDBLOCK ||
                                    sockErr == WSAEINTR);
            if (transient)
            {
                if (GetTickCount64() >= readDeadline)
                {
                    if (!raw.empty())
                    {
                        SLog("响应超时（%zu 字节），按已有内容解析", raw.size());
                        break;
                    }

                    out.error = "读响应超时";
                    ok = false;
                    break;
                }

                // 等可读，最多 100ms 一轮（便于 MS_Stop 打断）
                fd_set rd;
                FD_ZERO(&rd);
                FD_SET(sock, &rd);
                timeval tv = { 0, 100 * 1000 };
                select(0, &rd, nullptr, nullptr, &tv);
                continue;
            }

            if (!raw.empty())
            {
                SLog("响应读取中断（err=%d sockErr=%d，%zu 字节），按已有内容解析",
                     err, sockErr, raw.size());
                break;
            }

            out.error = "读响应失败：" + SslErrorText();
            ok = false;
            break;
        }

        if (ok)
        {
            // --- 拆 header / body ---
            const size_t hdrEnd = raw.find("\r\n\r\n");
            if (hdrEnd == std::string::npos)
            {
                out.error = "响应不完整（没有 header 结束标记）";
                ok = false;
            }
            else
            {
                const std::string head = raw.substr(0, hdrEnd);
                std::string body = raw.substr(hdrEnd + 4);

                if (head.rfind("HTTP/", 0) == 0)
                {
                    const size_t sp = head.find(' ');
                    if (sp != std::string::npos)
                    {
                        out.status = atoi(head.c_str() + sp + 1);
                    }
                }

                const size_t clPos = FindHeaderValue(head, "content-length");
                if (clPos != std::string::npos)
                {
                    const long long len = _strtoi64(head.c_str() + clPos, nullptr, 10);
                    if (len >= 0 && body.size() > (size_t)len)
                    {
                        body.resize((size_t)len);
                    }
                }

                out.body = std::move(body);
            }
        }
    }

    // --- 收尾：先从全局槽位摘掉，再关（避免 MS_Stop 撞上被复用的句柄）---
    SOCKET expected = sock;
    g_httpSocket.compare_exchange_strong(expected, INVALID_SOCKET);
    SSL_free(ssl);
    closesocket(sock);

    return ok;
}

// ---------------------------------------------------------------- 回调

void ClStageStarting(int stage)
{
    // moonlight-common-c 给的阶段名是英文，转成中文再显示到遮罩上
    const char* name = LiGetStageName(stage);
    const char* zh = name;

    if (strstr(name, "RTSP")) { zh = "RTSP 握手"; }
    else if (strstr(name, "Control")) { zh = "控制流握手"; }
    else if (strstr(name, "video") || strstr(name, "Video")) { zh = "启动视频流"; }
    else if (strstr(name, "audio") || strstr(name, "Audio")) { zh = "启动音频流"; }

    SetStage(Phase::Starting, "%s…", zh);
}

void ClStageComplete(int stage)
{
    SLog("阶段完成：%s", LiGetStageName(stage));
}

void ClStageFailed(int stage, int errorCode)
{
    Fail("%s 失败（错误码 %d）", LiGetStageName(stage), errorCode);
    g_stop = true;
    CancelIdrSession();
}

void ClConnectionStarted(void)
{
    // MS_Start 已经清零。视频线程可能先于此回调收到首帧，不能再抹掉计数。
    g_connected = true;
    SetStage(Phase::Streaming, "已连接，等待首帧");
    // 启动回调早于 LiStartConnection 返回和输入流就绪：只登记本轮首帧请求，由工作循环投递。
    if (!g_stop && g_packets.load() == 0) { PostFirstIdr(); }
    SLog("主机能力位：0x%x（本地光标模式 %s）", LiGetHostFeatureFlags(), (LiGetHostFeatureFlags() & 0x40) ? "支持" : "不支持");
    SLog("触摸支持：%s（能力位 0x%x）", (LiGetHostFeatureFlags() & LI_FF_PEN_TOUCH_EVENTS) ? "是" : "否", LiGetHostFeatureFlags());
}

void ClConnectionTerminated(int errorCode)
{
    SLog("connectionTerminated: error=%d stop=%d packets=%lld", errorCode, (int)g_stop.load(), g_packets.load());
    RecordTerminationInfo(errorCode);   // 独立保存结束分类（回调后 worker 收尾覆盖阶段也不影响）
    if (errorCode == ML_ERROR_GRACEFUL_TERMINATION)
    {
        SetStage(Phase::Stopped, "主机关闭了会话（应用退出）");
    }
    else
    {
        SetStage(Phase::Stopped, "连接中断（错误码 %d）", errorCode);
    }
    {
        std::lock_guard<std::mutex> lock(g_pcmHostLock);
        Ds5PcmSetHostCapable(false);
        g_connected = false;
        g_stop = true; // 与撤销同一临界区，拒绝与建流返回并发的迟发布
    }
    CancelIdrSession();
    Ds5PcmOnSessionStop();   // 终止通知到达即停 PCM 输出/清队列（线程安全幂等；worker 收尾后会再调一次）
}

// MLC 的日志回调是变参的，先格式化再落盘
// ---- 本地光标：主机发来的形状/可见性（LI_CURSOR_UPDATE） ----
static std::mutex g_cursorMutex;
static bool g_cursorVisible = true;
static uint32_t g_cursorShapeId = 0;
static int g_cursorW = 0;
static int g_cursorH = 0;
static int g_cursorHotX = 0;
static int g_cursorHotY = 0;
static std::vector<uint8_t> g_cursorPixels;
static uint32_t g_cursorUpdates = 0;

// ---- 手柄反馈（多槽）：主机震动回调按 controllerNumber 存入对应槽位，C# 侧轮询取走 ----
// 旧实现只有一个无槽位全局量且忽略 controllerNumber，多手柄会串震；
// 四个槽位各自保存普通（低/高）与扳机（左/右）两路独立反馈。
constexpr int kPadSlots = 4;

struct PadFeedbackSlot
{
    uint16_t low = 0;     // 普通马达：低频
    uint16_t high = 0;    // 普通马达：高频
    uint16_t left = 0;    // 扳机马达：左
    uint16_t right = 0;   // 扳机马达：右
    bool active = false;  // 由 Arrival/Send 传入的活动位图维护
    bool dirty = false;   // 自上次 TakeFeedback 以来有更新（含清零 / 停止震动）
};

std::mutex g_padLock;                 // 只保护 g_padSlots
PadFeedbackSlot g_padSlots[kPadSlots];

// MLC 异步回调线程：只更新所属槽。未到达（非活跃）的槽丢弃迟到回调，
// 避免拔出或重连后旧震动又写回槽位；controllerNumber 超出 0..3 的一律忽略，绝不写别的槽。
void UpdatePadFeedback(unsigned int controllerNumber, bool triggers, uint16_t a, uint16_t b)
{
    if (controllerNumber >= (unsigned int)kPadSlots)
    {
        return;
    }

    std::lock_guard<std::mutex> lock(g_padLock);
    PadFeedbackSlot& slot = g_padSlots[controllerNumber];
    if (!slot.active)
    {
        return;
    }

    if (triggers)
    {
        slot.left = a;
        slot.right = b;
    }
    else
    {
        slot.low = a;
        slot.high = b;
    }
    slot.dirty = true;
}

static void ClRumble(unsigned short controllerNumber, unsigned short lowFreqMotor, unsigned short highFreqMotor)
{
    UpdatePadFeedback(controllerNumber, false, lowFreqMotor, highFreqMotor);
}

static void ClRumbleTriggers(uint16_t controllerNumber, uint16_t leftTriggerMotor, uint16_t rightTriggerMotor)
{
    UpdatePadFeedback(controllerNumber, true, leftTriggerMotor, rightTriggerMotor);
}

// 四值清零并标记有更新：0 值本身就是要下发的“停止震动”，上层必须能取到。
void ClearPadSlotLocked(PadFeedbackSlot& slot)
{
    slot.low = 0;
    slot.high = 0;
    slot.left = 0;
    slot.right = 0;
    slot.dirty = true;
}

// 重连 / 停流：所有槽回到初始状态，并通知上层把本地马达停掉。
void ClearAllPadFeedback()
{
    std::lock_guard<std::mutex> lock(g_padLock);
    for (int i = 0; i < kPadSlots; ++i)
    {
        g_padSlots[i].active = false;
        ClearPadSlotLocked(g_padSlots[i]);
    }
    GamepadEffectsResetAll();   // nav 的 .inl：清空四槽旧扳机/LED/体感请求（取自己的互斥锁，不取 g_padLock）
}

// 按本轮活动位图更新槽状态（只在持有 g_padLock 时调用）。
// 位从 1→0 视为拔出：清空该槽反馈并标记更新，让上层立刻停震；
// 位从 0→1 视为新到达：同样先清零，避免该槽上一台设备残留的震动串给新设备。
void ApplyPadActiveMaskLocked(int mask)
{
    const unsigned int newMask = (unsigned int)mask & ((1u << kPadSlots) - 1u);
    for (int i = 0; i < kPadSlots; ++i)
    {
        PadFeedbackSlot& slot = g_padSlots[i];
        const bool nowActive = (newMask & (1u << i)) != 0;
        if (slot.active == nowActive)
        {
            continue;
        }
        slot.active = nowActive;
        ClearPadSlotLocked(slot);
    }
}

void UpdatePadActiveMask(int mask)
{
    std::lock_guard<std::mutex> lock(g_padLock);
    ApplyPadActiveMaskLocked(mask);
    GamepadEffectsSyncActiveMask(mask & 0xF);   // nav 的 .inl：位变化清该槽旧事件/状态（不取 g_padLock/g_mlLock）
}

// 取某槽反馈：始终写出该槽最新四值；只有自上次读取后有更新才返回 true 并清除标记。
bool TakePadFeedback(int slot, int* low, int* high, int* left, int* right)
{
    int values[4] = { 0, 0, 0, 0 };
    bool updated = false;

    if (slot >= 0 && slot < kPadSlots)
    {
        std::lock_guard<std::mutex> lock(g_padLock);
        PadFeedbackSlot& s = g_padSlots[slot];
        values[0] = (int)s.low;
        values[1] = (int)s.high;
        values[2] = (int)s.left;
        values[3] = (int)s.right;
        updated = s.dirty;
        s.dirty = false;
    }

    if (low) { *low = values[0]; }
    if (high) { *high = values[1]; }
    if (left) { *left = values[2]; }
    if (right) { *right = values[3]; }
    return updated;
}

void ClCursorUpdate(const LI_CURSOR_UPDATE* update)
{
    if (!update)
    {
        return;
    }

    std::lock_guard<std::mutex> lock(g_cursorMutex);
    g_cursorUpdates++;
    g_cursorVisible = (update->flags & LI_CURSOR_UPDATE_FLAG_VISIBLE) != 0;

    if ((update->flags & LI_CURSOR_UPDATE_FLAG_SHAPE) && update->pixels && update->pixelDataLength > 0)
    {
        g_cursorShapeId = update->shapeId;
        g_cursorW = update->width;
        g_cursorH = update->height;
        g_cursorHotX = update->hotspotX;
        g_cursorHotY = update->hotspotY;
        g_cursorPixels.assign(update->pixels, update->pixels + update->pixelDataLength);
        SLog("光标形状：%ux%u 热点(%d,%d) visible=%d id=%u 第 %u 次更新",
             (unsigned)update->width, (unsigned)update->height,
             update->hotspotX, update->hotspotY,
             g_cursorVisible ? 1 : 0, update->shapeId, g_cursorUpdates);
    }
}

// ---------------- 剪贴板同步（Sunshine 扩展 0x5508） ----------------
// 负载格式（v1，小端）：u8 version=1 | u8 kind | u32 token | u32 length | payload
//   kind: 1 = UTF-8 文本，2 = PNG，3 = 大对象引用（走 HTTPS 另传）
// 回调在控制流接收线程上跑，所以只入队，解析和写系统剪贴板交给 UI 线程轮询。
std::mutex g_clipMutex;
std::deque<std::vector<uint8_t>> g_clipQueue;
unsigned g_clipDropped = 0;

void ClClipboardData(const char* data, int length)
{
    if (!data || length <= 0)
    {
        return;
    }

    std::lock_guard<std::mutex> lock(g_clipMutex);
    g_clipQueue.emplace_back((const uint8_t*)data, (const uint8_t*)data + length);
    while (g_clipQueue.size() > 8)
    {
        g_clipQueue.pop_front();
        g_clipDropped++;
    }

    SLog("剪贴板：主机推来 %d 字节（队列 %zu，丢弃 %u）", length, g_clipQueue.size(), g_clipDropped);
}

// C# 轮询：有数据时返回负载长度；buffer 为空或不够大时只返回需要的长度（不弹出）
extern "C" __declspec(dllexport) int MS_PollClipboard(unsigned char* buffer, int capacity, int* kind, int* outToken)
{
    std::lock_guard<std::mutex> lock(g_clipMutex);
    if (g_clipQueue.empty())
    {
        return 0;
    }

    const std::vector<uint8_t>& packet = g_clipQueue.front();
    int k = 0;
    int token = 0;
    size_t off = 0;

    if (packet.size() >= 10 && packet[0] == 1)
    {
        k = (int)packet[1];
        uint32_t tok = 0;
        memcpy(&tok, packet.data() + 2, 4);
        token = (int)tok;
        off = 10;
    }

    const int payloadLength = (int)(packet.size() - off);
    if (kind) { *kind = k; }
    if (outToken) { *outToken = token; }

    if (!buffer || capacity < payloadLength)
    {
        return payloadLength;
    }

    if (payloadLength > 0)
    {
        memcpy(buffer, packet.data() + off, (size_t)payloadLength);
    }

    g_clipQueue.pop_front();
    return payloadLength;
}

// C# 发文本到主机：这里补 v1 头（UTF-8 文本）
extern "C" __declspec(dllexport) int MS_SendClipboardText(const char* utf8, int length)
{
    if (!utf8 || length <= 0)
    {
        return -1;
    }

    if (length > 65000)
    {
        SLog("剪贴板：文本太大（%d 字节），跳过", length);
        return -2;
    }

    std::vector<uint8_t> payload((size_t)length + 10);
    payload[0] = 1;                          // version
    payload[1] = LI_CLIPBOARD_KIND_TEXT;
    const uint32_t token = (uint32_t)GetTickCount();
    const uint32_t len = (uint32_t)length;
    memcpy(payload.data() + 2, &token, 4);
    memcpy(payload.data() + 6, &len, 4);
    memcpy(payload.data() + 10, utf8, (size_t)length);

    const int rc = LiSendClipboardData(payload.data(), (int)payload.size());
    SLog("剪贴板：发送 %d 字节文本 → rc=%d", length, rc);
    return rc;
}

// 发 PNG 图片（kind=2）。控制帧上限 65511，头占 10 字节，所以 PNG 最多 65001。
extern "C" __declspec(dllexport) int MS_SendClipboardPng(const unsigned char* png, int length)
{
    if (!png || length <= 0)
    {
        return -1;
    }

    if (length > 65000)
    {
        SLog("剪贴板：PNG 太大（%d 字节），超过单帧上限，跳过", length);
        return -2;
    }

    std::vector<uint8_t> payload((size_t)length + 10);
    payload[0] = 1;                          // version
    payload[1] = LI_CLIPBOARD_KIND_PNG;
    const uint32_t token = (uint32_t)GetTickCount();
    const uint32_t len = (uint32_t)length;
    memcpy(payload.data() + 2, &token, 4);
    memcpy(payload.data() + 6, &len, 4);
    memcpy(payload.data() + 10, png, (size_t)length);

    const int rc = LiSendClipboardData(payload.data(), (int)payload.size());
    SLog("剪贴板：发送 %d 字节 PNG → rc=%d", length, rc);
    return rc;
}

// 发大对象引用（kind=3）：正文是 JSON {"id":..,"mime":..,"size":..}，真正的数据走 HTTPS blob。
extern "C" __declspec(dllexport) int MS_SendClipboardRef(const char* json, int length)
{
    if (!json || length <= 0)
    {
        return -1;
    }

    if (length > 65000)
    {
        SLog("剪贴板：引用 JSON 太大（%d 字节），跳过", length);
        return -2;
    }

    std::vector<uint8_t> payload((size_t)length + 10);
    payload[0] = 1;                          // version
    payload[1] = LI_CLIPBOARD_KIND_REF;
    const uint32_t token = (uint32_t)GetTickCount();
    const uint32_t len = (uint32_t)length;
    memcpy(payload.data() + 2, &token, 4);
    memcpy(payload.data() + 6, &len, 4);
    memcpy(payload.data() + 10, json, (size_t)length);

    const int rc = LiSendClipboardData(payload.data(), (int)payload.size());
    SLog("剪贴板：发送引用 %d 字节 → rc=%d", length, rc);
    return rc;
}

// 文件列表（offer JSON）发到主机：kind 4。协议见 foundation-sunshine
// src/file_transfer/file_transfer.h —— 客户端复制的文件，主机粘贴时再逐块来取。
// （MLC 的 Limelight.h 只定义到 kind 3，kind 4 是 foundation-sunshine 新增的）
extern "C" __declspec(dllexport) int MS_SendClipboardFileOffer(const char* json, int length)
{
    if (!json || length <= 0)
    {
        return -1;
    }

    if (length > 60000)
    {
        SLog("剪贴板：文件列表 JSON 太大（%d 字节），跳过", length);
        return -2;
    }

    std::vector<uint8_t> payload((size_t)length + 10);
    payload[0] = 1;                          // version
    payload[1] = 4;                          // kind = file transfer offer
    const uint32_t token = (uint32_t)GetTickCount();
    const uint32_t len = (uint32_t)length;
    memcpy(payload.data() + 2, &token, 4);
    memcpy(payload.data() + 6, &len, 4);
    memcpy(payload.data() + 10, json, (size_t)length);

    const int rc = LiSendClipboardData(payload.data(), (int)payload.size());
    SLog("剪贴板：发送文件列表 %d 字节 → rc=%d", length, rc);
    return rc;
}

void ClLogMessage(const char* format, ...)
{
    char text[2048] = {};
    va_list ap;
    va_start(ap, format);
    vsnprintf(text, sizeof(text), format ? format : "", ap);
    va_end(ap);

    SLog("mlc: %s", text);
}

int DrSetup(int videoFormat, int width, int height, int redrawRate, void* context, int drFlags)
{
    SLog("视频协商：format=0x%X %dx%d @%d（context=%p flags=%d）",
         videoFormat, width, height, redrawRate, context, drFlags);

    if (videoFormat == LI_PYROWAVE_VIDEO_FORMAT)
    {
        g_pyroGpuSyncFailures = 0;
        g_pyroCpuFallback = false;
        // PyroWave：每帧由 DrSubmitPyrowave 用自己的颜色契约更新 ML_SetHdrContent
        return DrSetupPyrowave(width, height, redrawRate);
    }

    if (videoFormat != VIDEO_FORMAT_H264 &&
        videoFormat != VIDEO_FORMAT_H265 &&
        videoFormat != VIDEO_FORMAT_H265_MAIN10 &&
        videoFormat != VIDEO_FORMAT_AV1_MAIN8)
    {
        SLog("mlrender 只支持 H.264 / HEVC / AV1(Main8)，主机选了 0x%X", videoFormat);
        return -1;
    }

    g_activeVideoFormat.store(videoFormat);
    g_hdrContentMode.store(-1);   // 等首帧 hdrActive 决定，避免把迟到的 HDR 元数据漏掉
    ML_SetHdrContent(0);

    // 让 mlrender 换到对应解码器（H264 ↔ HEVC）
    const int rc = ML_SetVideoFormat(videoFormat);
    if (rc == -3)
    {
        // 控制台探针没建 D3D 设备：不切换，但仍然让连接继续（只为看协商结果）
        SLog("没有 D3D 设备（探针模式）：跳过解码器切换");
        return 0;
    }
    if (rc != 0)
    {
        SLog("ML_SetVideoFormat(0x%X) 失败：%d", videoFormat, rc);
        return -1;
    }

    SLog("解码器已切换：%s",
         videoFormat == VIDEO_FORMAT_H264 ? "H.264" :
         videoFormat == VIDEO_FORMAT_AV1_MAIN8 ? "AV1" : "HEVC");

    return 0;
}

void DrStart(void)   { SLog("视频流开始"); }
void DrStop(void)    { SLog("视频流停止"); }
void DrCleanup(void) { SLog("视频解码清理"); DrCleanupPyrowave(); }

// 关键回调：du->bufferList 是 LENTRY 链（IDR 帧会先给 SPS/PPS），
// 拼成一整个 Annex-B 访问单元再交给 mlrender 的解码器
int DrSubmitDecodeUnit(PDECODE_UNIT du)
{
    if (!du || !du->bufferList)
    {
        return DR_OK;
    }

    if (g_pyroDec)
    {
        g_packets.fetch_add(1);   // PyroWave 也要计入，否则 UI 认为没收到包、断线检测失效
        return DrSubmitPyrowave(du);
    }

    // 普通流按每帧 du->hdrActive 更新传输函数。只有真正协商到 HEVC Main10 才允许
    // 使用 PQ/HLG；hdrMode 是启动偏好，不能拿来给 8-bit/H.264 帧伪装 HDR 码值。
    const int vf = g_activeVideoFormat.load();
    const int contentMode = (vf == VIDEO_FORMAT_H265_MAIN10 && g_hdrMode != 0 && du->hdrActive)
                                ? g_hdrMode : 0;
    int previousMode = g_hdrContentMode.load();
    if (contentMode != previousMode && g_hdrContentMode.compare_exchange_strong(previousMode, contentMode))
        ML_SetHdrContent(contentMode);

    // 对齐 moonlight-qt：本次会话还没拿到关键帧时，非 IDR 一律退回让 MLC 重新要 IDR。
    // 把 P 帧喂给解码器会解出绿/灰块（重连后大面积绿幕的根因）。
    if (g_framesIn.load() == 0 && du->frameType != FRAME_TYPE_IDR)
    {
        // 兜底：主机一直不发 IDR 时不能永远黑屏 —— 拒绝超过 3 秒就放宽一次（时间戳在 MS_Start 清零）
        if (g_firstRejectTick.load() == 0)
        {
            g_firstRejectTick.store((long long)GetTickCount64());
        }
        if ((long long)GetTickCount64() - g_firstRejectTick.load() > 3000)
        {
            SLog("等待 IDR 超时 3 秒，放宽接受非关键帧（frameType=%d）", (int)du->frameType);
            g_framesIn.store(1);
            g_firstRejectTick.store(0);
        }
        else
        {
        static std::atomic<long long> rejected{0};
        const long long n = rejected.fetch_add(1) + 1;
        if (n == 1 || n % 200 == 0)
        {
            SLog("等待 IDR：已退回 %lld 个非关键解码单元（frameType=%d）", (long long)n, (int)du->frameType);
        }
        return DR_NEED_IDR;
        }
    }

    thread_local std::vector<uint8_t> au; // 60fps 下别每帧分配
    au.clear();
    if (du->fullLength > 0)
    {
        au.reserve((size_t)du->fullLength);
    }

    for (PLENTRY e = du->bufferList; e; e = e->next)
    {
        if (e->data && e->length > 0)
        {
            const uint8_t* p = (const uint8_t*)e->data;
            au.insert(au.end(), p, p + e->length);
        }
    }

    if (au.empty())
    {
        return DR_OK;
    }

    // MLC 的 frameType 只有两种：FRAME_TYPE_PFRAME(0) / FRAME_TYPE_IDR(1)
    const int isKey = (du->frameType == FRAME_TYPE_IDR) ? 1 : 0;
    ML_PushPacketEx(au.data(), (int)au.size(), isKey);
    g_framesIn.fetch_add(1);
    g_bytes += (long long)au.size();

    // 主机在 DECODE_UNIT 里带出来的编码耗时（1/10 ms），有些帧是 0
    if (du->frameHostProcessingLatency)
    {
        g_hostLatencyTenthMs = du->frameHostProcessingLatency;
    }

    // 第一个解码单元到了才把"等待首帧"换掉（每个包都改状态太浪费）
    if (g_packets.fetch_add(1) == 0)
    {
        SetStage(Phase::Streaming, "串流中：首帧已到达");
    }
    return DR_OK;
}

// 音频：Opus 多流解码 + WASAPI 共享模式播放（mlaudio.cpp）
int ArInit(int audioConfiguration, const POPUS_MULTISTREAM_CONFIGURATION opusConfig, void* context, int arFlags)
{
    SLog("音频初始化：config=0x%X 采样率=%d 声道=%d（context=%p flags=%d）",
         audioConfiguration,
         opusConfig ? opusConfig->sampleRate : 0,
         opusConfig ? opusConfig->channelCount : 0,
         context, arFlags);

    return MA_Init(audioConfiguration, opusConfig);
}

void ArStart(void)   { MA_Start(); }
void ArStop(void)    { MA_Stop(); }
void ArCleanup(void) { MA_Shutdown(); }

void ArDecodeAndPlaySample(char* sampleData, int sampleLength)
{
    MA_Push(sampleData, sampleLength);
}

void InitCallbacks()
{
    if (g_callbacksReady)
    {
        return;
    }

    LiInitializeConnectionCallbacks(&g_connCb);
    g_connCb.stageStarting = ClStageStarting;
    g_connCb.stageComplete = ClStageComplete;
    g_connCb.stageFailed = ClStageFailed;
    g_connCb.connectionStarted = ClConnectionStarted;
    g_connCb.connectionTerminated = ClConnectionTerminated;
    g_connCb.logMessage = ClLogMessage;
    g_connCb.cursorUpdate = ClCursorUpdate;
    g_connCb.clipboardData = ClClipboardData;
    g_connCb.rumble = ClRumble;
    g_connCb.rumbleTriggers = ClRumbleTriggers;
    GamepadEffectsInstallCallbacks(&g_connCb);   // nav 的 .inl：注册自适应扳机/LED/体感请求回调（只动这三个新回调）

    LiInitializeVideoCallbacks(&g_videoCb);
    g_videoCb.setup = DrSetup;
    g_videoCb.start = DrStart;
    g_videoCb.stop = DrStop;
    g_videoCb.cleanup = DrCleanup;
    g_videoCb.submitDecodeUnit = DrSubmitDecodeUnit;
    g_videoCb.capabilities = 0; // 不开 DIRECT_SUBMIT：让 MLC 自己排队做帧节奏

    LiInitializeAudioCallbacks(&g_audioCb);
    g_audioCb.init = ArInit;
    g_audioCb.start = ArStart;
    g_audioCb.stop = ArStop;
    g_audioCb.cleanup = ArCleanup;
    g_audioCb.decodeAndPlaySample = ArDecodeAndPlaySample;
    // 我们的解码器能处理任意时长（5/10/20ms 的 Opus 帧都行），让 MLC 挑更好的预设
    g_audioCb.capabilities = CAPABILITY_SUPPORTS_ARBITRARY_AUDIO_DURATION;

    g_callbacksReady = true;
}

// 从 /applist 里挑应用 id：优先标题含 Desktop 的，其次第一个 <ID>。
// Sunshine 的 Desktop 不保证是 appid=1，所以 404 时要来这里查一次。
int ResolveAppId(const std::string& host)
{
    HttpResponse resp;
    if (!HttpsGet(host, "/applist?uniqueid=" + g_uniqueId + "&uuid=" + g_uniqueId,
                  kServerInfoTimeoutMs, resp))
    {
        SLog("applist 请求失败：%s", resp.error.c_str());
        return 0;
    }

    std::string message;
    const int status = ResponseStatus(resp, message);
    if (status != 200)
    {
        SLog("applist 返回 %d：%s", status, message.c_str());
        return 0;
    }

    SLog("applist 正文：%.800s", resp.body.c_str());

    int firstId = 0;
    size_t pos = 0;

    while ((pos = resp.body.find("<App", pos)) != std::string::npos)
    {
        const size_t end = resp.body.find("</App>", pos);
        if (end == std::string::npos)
        {
            break;
        }

        const std::string chunk = resp.body.substr(pos, end - pos);
        const std::string title = XmlTag(chunk, "AppTitle");
        const std::string idText = XmlTag(chunk, "ID");
        const int id = idText.empty() ? 0 : atoi(idText.c_str());

        if (id > 0)
        {
            if (firstId == 0)
            {
                firstId = id;
            }

            std::string lower;
            for (char c : title)
            {
                lower.push_back((char)tolower((unsigned char)c));
            }
            if (lower.find("desktop") != std::string::npos)
            {
                SLog("applist：Desktop → appid=%d", id);
                return id;
            }
        }

        pos = end + 6;
    }

    SLog("applist：没有标题为 Desktop 的应用，退回第一个 appid=%d", firstId);
    return firstId;
}

// ---------------------------------------------------------------- 工作线程

// 手柄虚拟类型偏好 → /launch、/resume 的查询参数（Foundation Sunshine 协议扩展）。
// 上游 gamepad_selection.h 只把显式声明的 x360/ds4/ds5 当作客户端偏好；自动识别必须完全省略
// gamepad 参数（不能发 gamepad=auto，那会覆盖主机自己的 auto 规则/逐游戏设置）。
// 纯函数：mode 0 自动或任何非法值都返回空串；手动模式与 mask 无关（mask=0 也照样发送）。
// 返回值全部是字符串字面量（data() 以 NUL 结尾），可直接交给 sprintf_s 的 %s。
constexpr std::string_view GamepadPreferenceQuery(int mode)
{
    switch (mode)
    {
    case 1: return "&gamepad=x360";
    case 2: return "&gamepad=ds4";
    case 3: return "&gamepad=ds5";
    default: return "";
    }
}

// 编译期自证序列化结果：自动必须完全省略（空串，既不是 gamepad=auto 也不是空参数）；
// 负数/越界按自动；手动三档精确映射。这是唯一实现，C# 侧不再保留镜像函数。
static_assert(GamepadPreferenceQuery(0).empty(), "auto mode must omit the gamepad parameter");
static_assert(GamepadPreferenceQuery(-1).empty(), "negative mode must fall back to auto");
static_assert(GamepadPreferenceQuery(4).empty(), "out-of-range mode must fall back to auto");
static_assert(GamepadPreferenceQuery(1) == "&gamepad=x360", "mode 1 must be x360");
static_assert(GamepadPreferenceQuery(2) == "&gamepad=ds4", "mode 2 must be ds4");
static_assert(GamepadPreferenceQuery(3) == "&gamepad=ds5", "mode 3 must be ds5");

void SessionThread(std::string host, int width, int height, int fps, int bitrateKbps, int appId,
                   int launchMask, int gamepadMode, bool resumeOnly)
{
    // 线程退出时统一复位标志（含所有提前 return 的分支）
    struct BusyGuard
    {
        ~BusyGuard()
        {
            // 线程退出（包括握手失败/提前返回）就注销本轮；未投递的请求不留给下一轮。
            g_idrWorkerGeneration = 0;
            CancelIdrSession();
            g_mlReady = false;
            g_connected = false;
            g_busy = false;
        }
    } guard;
    g_idrWorkerGeneration = IdrWorkerToken();

    // 1) 流配置：rikey/rikeyid 必须在 /launch 之前填好，MLC 之后用同一组 key 加密控制流
    STREAM_CONFIGURATION sc;
    LiInitializeStreamConfiguration(&sc);

    sc.width = width;
    sc.height = height;

    // 请求帧率 = 设置里的帧率，两者必须是同一个值（不做余量/映射）
    sc.fps = fps;
    sc.bitrate = bitrateKbps;
    // 视频包大小：1024 是官方老默认值，但 PyroWave 帧内编码单帧可达 700KB+，
    // 1024 字节一包意味着 100fps 下 79k pps，Realtek 千兆网卡/驱动在这个 pps
    // 上会周期性丢包（表现为"连续快速操作时定时卡顿一下"）。
    // 1392 是 16 的倍数（FEC 要求），加上 RTP/UDP/IP 头 1432 < 1500 不会分片，
    // 每帧包数降低约 30%，pps 同步下降。
    sc.packetSize = 1392;
    sc.streamingRemotely = STREAM_CFG_AUTO;
    sc.audioConfiguration = AUDIO_CONFIGURATION_STEREO;
    sc.supportedVideoFormats = VIDEO_FORMAT_H264; // 默认只开 H264，HEVC 以后再说

    sc.clientRefreshRateX100 = fps * 100;
    sc.colorSpace = COLORSPACE_REC_709;
    sc.colorRange = COLOR_RANGE_LIMITED;
    sc.encryptionFlags = ENCFLG_ALL;
    sc.hdrMode = g_hdrMode;   // 0=SDR 1=HDR10/PQ 2=HLG，主机会据此编码

    if (RAND_bytes((unsigned char*)sc.remoteInputAesKey, sizeof(sc.remoteInputAesKey)) != 1 ||
        RAND_bytes((unsigned char*)sc.remoteInputAesIv, sizeof(sc.remoteInputAesIv)) != 1)
    {
        Fail("生成 rikey 随机数失败：%s", SslErrorText().c_str());
        return;
    }

    // Qt 的写法：IV 前 4 字节按大端解释成 rikeyid，再按有符号 int 打印
    const uint32_t riKeyIdBits =
        ((uint32_t)(unsigned char)sc.remoteInputAesIv[0] << 24) |
        ((uint32_t)(unsigned char)sc.remoteInputAesIv[1] << 16) |
        ((uint32_t)(unsigned char)sc.remoteInputAesIv[2] << 8) |
        ((uint32_t)(unsigned char)sc.remoteInputAesIv[3]);
    const int riKeyId = (int)(int32_t)riKeyIdBits;

    // 2) /serverinfo
    SetStage(Phase::Starting, "serverinfo：查询 %s…", host.c_str());

    const std::string infoQuery =
        "/serverinfo?uniqueid=" + g_uniqueId + "&uuid=" + g_uniqueId + "&clientname=MoonlightWinUI";

    HttpResponse resp;
    if (!HttpsGet(host, infoQuery, kServerInfoTimeoutMs, resp))
    {
        if (g_stop) { return; }
        if (resumeOnly)
        {
            // 重连探测：TCP 被拒绝 → 服务停止不可用(8)；其余不可达/超时 → 网络错误(4) 可继续有限重试。
            SetEndInfo(ClassifyHttpFailure(resp), resp.connectError, 0);
        }
        Fail("%s", resp.error.c_str());
        return;
    }

    SLog("serverinfo HTTP %d，正文 %zu 字节：%.600s",
         resp.status, resp.body.size(), resp.body.c_str());

    std::string infoMessage;
    const int infoStatus = ResponseStatus(resp, infoMessage);
    if (infoStatus != 200)
    {
        const std::string detail = infoMessage.empty() ? resp.body.substr(0, 200) : infoMessage;
        if (resumeOnly)
        {
            // 服务端 5xx / 不可用 → 8；其余明确非 200 拒绝（401/403 等）→ 7；绝不回 /launch。
            SetEndInfo(infoStatus >= 500 ? EndServiceStopped : EndRefused, infoStatus, 0);
        }
        if (infoStatus == 401 || infoStatus == 403)
        {
            Fail("主机不认可这个客户端证书（%d：%s）——需要用这个身份重新配对", infoStatus, detail.c_str());
        }
        else
        {
            Fail("serverinfo 返回 %d：%s", infoStatus, detail.c_str());
        }
        return;
    }

    const std::string pairStatus = XmlTag(resp.body, "PairStatus");
    const std::string appVersion = XmlTag(resp.body, "appversion");
    const std::string gfeVersion = XmlTag(resp.body, "GfeVersion");
    const std::string codecText = XmlTag(resp.body, "ServerCodecModeSupport");
    const std::string state = XmlTag(resp.body, "state");
    const std::string currentGameText = XmlTag(resp.body, "currentgame");
    const int currentGame = currentGameText.empty() ? 0 : atoi(currentGameText.c_str());

    if (pairStatus == "0")
    {
        if (resumeOnly)
        {
            SetEndInfo(EndRefused, 0, 0);
        }
        Fail("主机报告未配对（PairStatus=0），先用同一个客户端身份完成配对");
        return;
    }

    int codecModeSupport = codecText.empty() ? 0 : (int)strtol(codecText.c_str(), nullptr, 0);
    if (codecModeSupport == 0)
    {
        codecModeSupport = SCM_H264; // 老主机不给这个字段时按 H264 处理
    }

    SLog("主机：state=%s appversion=%s gfe=%s codecModeSupport=0x%X pairStatus=%s currentgame=%d",
         state.c_str(), appVersion.c_str(), gfeVersion.c_str(), codecModeSupport, pairStatus.c_str(),
         currentGame);

    if (resumeOnly && currentGame != appId)
    {
        // 自动重连只允许恢复原会话应用：主机空闲/换应用/服务刚重启都绝不 /launch，也不恢复别的应用。
        SetEndInfo(EndNoGame, currentGame, 0);
        Fail("原会话应用（appid=%d）已不在主机上运行（currentgame=%d，state=%s）；重连只做 /resume，不自动启动新应用",
             appId, currentGame, state.c_str());
        return;
    }

    if ((codecModeSupport & SCM_MASK_H264) == 0 &&
        (codecModeSupport & SCM_MASK_HEVC) == 0 &&
        (codecModeSupport & SCM_MASK_AV1) == 0)
    {
        if (resumeOnly)
        {
            SetEndInfo(EndHostError, codecModeSupport, 0);
        }
        Fail("主机不支持任何已知编码（codecModeSupport=0x%X）", codecModeSupport);
        return;
    }

    // 客户端可解码并上报的格式由下方分支决定：H.264、HEVC（HDR 请求时为 Main10，否则 Main8）、AV1 Main8（仅手动选择）和 PyroWave。
    int offered = 0;
    const char* wanted = "自动";
    // 仅真正可协商到 HEVC Main10 时请求 HDR；其他编码仍可正常建立 SDR 会话。
    int hdrRequest = g_hdrMode;
    if (hdrRequest != 0 && g_videoCodec != 4)
    {
        const bool main10 = (codecModeSupport & SCM_HEVC_MAIN10) != 0;
        if (g_videoCodec == 1 || g_videoCodec == 3 || !main10)
        {
            SLog("HDR 请求降级 SDR：codec=%d 主机能力=0x%X 不含可用的 HEVC Main10", g_videoCodec, codecModeSupport);
            hdrRequest = 0;
        }
    }
    sc.hdrMode = hdrRequest;
    // 每次串流前清掉 PyroWave 能力位，避免上次选过 PyroWave 的残留影响别的编码
    g_videoCb.capabilities &= ~CAPABILITY_PYROWAVE;
    switch (g_videoCodec)
    {
    case 1:
        wanted = "H.264";
        offered = (codecModeSupport & SCM_MASK_H264) ? VIDEO_FORMAT_H264 : 0;
        break;
    case 2:
        wanted = "HEVC";
        // 对齐 Qt：HDR 时用 Main10，否则 Main8
        offered = (codecModeSupport & SCM_MASK_HEVC)
                      ? (hdrRequest != 0 ? VIDEO_FORMAT_H265_MAIN10 : VIDEO_FORMAT_H265)
                      : 0;
        break;
    case 3:
        wanted = "AV1";
        offered = (codecModeSupport & SCM_MASK_AV1) ? VIDEO_FORMAT_AV1_MAIN8 : 0;
        break;
    case 4:
        wanted = "PyroWave";
        // PyroWave 的协商位不在 serverinfo 的 codecModeSupport 里，靠 DESCRIBE 的 x-ss-pyrowave 广告；
        // 声明能力位后 common-c 会在 ANNOUNCE 里带上 x-ml-pyrowave.*，主机不广告就回退 H.264。
        offered = VIDEO_FORMAT_PYROWAVE;
        g_videoCb.capabilities |= CAPABILITY_PYROWAVE;
        break;
    default:
        offered = VIDEO_FORMAT_H264;
        if (codecModeSupport & SCM_MASK_HEVC)
        {
            // 自动模式：HDR 时优先 Main10（主机会用 10-bit 编码），否则 Main8
            if (hdrRequest != 0)
            {
                offered = VIDEO_FORMAT_H265_MAIN10 | VIDEO_FORMAT_H264;
            }
            else
            {
                offered |= VIDEO_FORMAT_H265;
            }
        }
        // AV1 的 OBU 解析还没对（dav1d 报 Error parsing OBU data），自动模式先不报，
        // 想试 AV1 需要在设置里手动选。
        break;
    }

    if (offered == 0)
    {
        if (resumeOnly)
        {
            SetEndInfo(EndHostError, codecModeSupport, 0);
        }
        Fail("主机不支持所选编码（%s，codecModeSupport=0x%X）", wanted, codecModeSupport);
        return;
    }

    sc.supportedVideoFormats = offered;
    SLog("客户端上报编码：0x%X（偏好：%s）", offered, wanted);

    if (g_stop) { return; }

    // 3) /launch（主机上已经有应用在跑时用 /resume 接管）
    const std::string riKeyHex = HexLower(sc.remoteInputAesKey, (int)sizeof(sc.remoteInputAesKey));
    // 主机可能在正文、状态消息或会话地址里回显密钥。先脱敏再截断日志。
    const auto redactLaunchDiagnostic = [&](std::string value)
    {
        constexpr char redacted[] = "[redacted]";
        auto start = value.begin();
        for (;;)
        {
            const auto match = std::search(start, value.end(), riKeyHex.begin(), riKeyHex.end(),
                [](unsigned char a, unsigned char b) { return std::tolower(a) == b; });
            if (match == value.end())
            {
                return value;
            }
            const size_t pos = (size_t)(match - value.begin());
            value.replace(pos, riKeyHex.size(), redacted);
            start = value.begin() + pos + sizeof(redacted) - 1;
        }
    };

    auto logLaunchResponse = [&](const char* verb, int launchAppId, const HttpResponse& response)
    {
        SLog("%s（appid=%d）HTTP %d，正文 %zu 字节：%.600s", verb, launchAppId, response.status,
             response.body.size(), redactLaunchDiagnostic(response.body).c_str());
    };

    auto requestLaunch = [&](const char* verb, int launchAppId, HttpResponse& result) -> bool
    {
        char query[2048] = {};
        // hdrMode 必须带上：主机的 display_device 只按这个查询参数决定是否把
        // 显示器/虚拟显示器切到 HDR（Sunshine nvhttp: enable_hdr = args["hdrMode"]）。
        // 不带的话主机一直认为客户端要 SDR：VDD 保持 SDR → is_hdr()=false →
        // PyroWave 的颜色契约被降级成 BT.2020/SDR（"cannot satisfy the negotiated
        // signal"），HDR 永远起不来。
        //
        // maxBrightness/minBrightness/maxAverageBrightness 是 HDR 亮度校准：
        // Sunshine 用它们设置 HDR 亮度目标（nvhttp.cpp: parse_client_display_capabilities）。
        // 不传就退回 safe_defaults（1000 / 0.001 / 1000 nits），客户端显示器实际峰值
        // 与之不符时画面会发灰/偏暗。
        char hdrCaps[160] = {};
        if (hdrRequest != 0)
        {
            float maxNits = 0.0f, minNits = 0.0f, maxFullNits = 0.0f;
            if (ML_GetMonitorHdrNits(&maxNits, &minNits, &maxFullNits))
            {
                sprintf_s(hdrCaps, sizeof(hdrCaps),
                          "&maxBrightness=%g&minBrightness=%g&maxAverageBrightness=%g",
                          maxNits, minNits, maxFullNits);
                SLog("HDR 亮度上报：max=%g min=%g maxFull=%g nits", maxNits, minNits, maxFullNits);
            }
            else
            {
                SLog("HDR 亮度上报：查询显示器能力失败，主机将使用默认值");
            }
        }

        // remoteControllersBitmap / gcmap 取启动前 SetLaunchMask 或 SetLaunchOptions 快照的
        // 活动手柄位图（低 4 位），不写死：前者告诉主机客户端有几个手柄，后者把客户端槽位
        // 1:1 映射到主机槽位，多手柄 /launch 与 /resume 走同一份掩码。
        // 手柄类型偏好只由 mode 决定：自动（或非法）时完全省略 gamepad 参数，由上游按到达
        // type/caps 识别；手动时本 lambda 的所有 /launch、/resume 及重试都带
        // &gamepad=x360|ds4|ds5，即使 launchMask=0（开局没手柄）也覆盖会话中热插拔的手柄。
        // 此处仅协商手柄类型；DS5 PCM/扳机等扩展由独立能力协商和控制回调负责。
        const int gamepadMask = launchMask & 0xF;
        const std::string_view gamepadPref = GamepadPreferenceQuery(gamepadMode);
        sprintf_s(query,
                  "/%s?appid=%d&mode=%dx%dx%d&additionalStates=1&sops=0&clientname=MoonlightWinUI"
                  "&rikey=%s&rikeyid=%d&localAudioPlayMode=0"
                  "&surroundAudioInfo=%d&remoteControllersBitmap=%d&gcmap=%d&gcpersist=0&hdrMode=%d%s%s%s",
                  verb, launchAppId, width, height, fps,
                  riKeyHex.c_str(), riKeyId,
                  SURROUNDAUDIOINFO_FROM_AUDIO_CONFIGURATION(sc.audioConfiguration),
                  gamepadMask, gamepadMask, hdrRequest, hdrCaps, gamepadPref.data(),
                  LiGetLaunchUrlQueryParameters());

        SLog("%s 请求 appid=%d mode=%dx%dx%d surroundAudioInfo=%d gamepadMask=0x%X hdrMode=%d%s gamepadMode=%d gamepadQuery=%s rikey=[redacted]",
             verb, launchAppId, width, height, fps,
             SURROUNDAUDIOINFO_FROM_AUDIO_CONFIGURATION(sc.audioConfiguration),
             gamepadMask, hdrRequest, hdrCaps, gamepadMode, gamepadPref.empty() ? "(omitted)" : gamepadPref.data());
        const bool ok = HttpsGet(host, query, kLaunchTimeoutMs, result);
        if (!ok)
        {
            result.error = redactLaunchDiagnostic(result.error);
            SLog("%s（appid=%d）请求失败：%s", verb, launchAppId, result.error.c_str());
        }
        return ok;
    };

    const char* verb = (currentGame != 0) ? "resume" : "launch";
    int appIdUsed = appId;
    bool appIdCorrectedByAppList = false;   // 404 后经由 /applist 纠正了 appId（原会话 appId 要记录纠正后的实际值）

    SetStage(Phase::Starting, "%s：请主机启动应用 %d…", verb, appId);

    if (!requestLaunch(verb, appId, resp))
    {
        if (g_stop) { return; }
        if (resumeOnly)
        {
            SetEndInfo(ClassifyHttpFailure(resp), resp.connectError, 0);
        }
        Fail("%s", resp.error.c_str());
        return;
    }

    logLaunchResponse(verb, appIdUsed, resp);

    std::string launchMessage;
    int launchStatus = ResponseStatus(resp, launchMessage);

    // appid 猜错了（Sunshine 的 Desktop 不一定是 1）：查一次 /applist 再试。
    // 自动重连（resumeOnly）禁止重查 applist / 猜别的 appId，404 直接按明确拒绝处理。
    if (!resumeOnly && launchStatus == 404)
    {
        SLog("%s 404（%s），改查 /applist", verb, redactLaunchDiagnostic(launchMessage).c_str());
        SetStage(Phase::Starting, "%s：查应用列表…", verb);

        const int resolved = ResolveAppId(host);
        if (resolved > 0 && resolved != appId && !g_stop)
        {
            appIdUsed = resolved;
            appIdCorrectedByAppList = true;
            SetStage(Phase::Starting, "%s：改用 appid=%d…", verb, resolved);
            if (!requestLaunch(verb, resolved, resp))
            {
                if (g_stop) { return; }
                Fail("%s", resp.error.c_str());
                return;
            }
            launchStatus = ResponseStatus(resp, launchMessage);
            logLaunchResponse(verb, resolved, resp);
        }
    }

    // 上一次会话没 /cancel，主机说"已有应用在跑"：改用 /resume 接管（仅首连/手动启动；自动重连绝不走这些回退）
    if (!resumeOnly && launchStatus == 400 && strcmp(verb, "launch") == 0 && !g_stop)
    {
        SLog("launch 400（%s），改用 /resume", redactLaunchDiagnostic(launchMessage).c_str());
        SetStage(Phase::Starting, "resume：接管已运行的应用 %d…", appIdUsed);

        if (requestLaunch("resume", appIdUsed, resp))
        {
            launchStatus = ResponseStatus(resp, launchMessage);
            logLaunchResponse("resume", appIdUsed, resp);
        }
    }
    // 反过来：resume 但主机上没应用了，退回 /launch（仅首连/手动启动；自动重连绝不回退 /launch）
    else if (!resumeOnly && launchStatus == 400 && strcmp(verb, "resume") == 0 && !g_stop)
    {
        SLog("resume 400（%s），改回 /launch", redactLaunchDiagnostic(launchMessage).c_str());

        if (requestLaunch("launch", appIdUsed, resp))
        {
            launchStatus = ResponseStatus(resp, launchMessage);
            logLaunchResponse("launch", appIdUsed, resp);
        }
    }

    if (launchStatus != 200)
    {
        const std::string detail = launchMessage.empty()
            ? redactLaunchDiagnostic(resp.body).substr(0, 200) : redactLaunchDiagnostic(launchMessage);
        if (resumeOnly)
        {
            // /resume 明确非 200：5xx/服务不可用 → 8；其余（4xx 等明确拒绝）→ 7；绝不回退 /launch。
            SetEndInfo(launchStatus >= 500 ? EndServiceStopped : EndRefused, launchStatus, 0);
        }
        Fail("启动失败（%d）：%s", launchStatus, detail.c_str());
        return;
    }

    const std::string rtspUrl = XmlTag(resp.body, "sessionUrl0");
    if (rtspUrl.empty())
    {
        if (resumeOnly)
        {
            SetEndInfo(EndRefused, launchStatus, 0);
        }
        Fail("launch 响应里没有 sessionUrl0：%.200s", redactLaunchDiagnostic(resp.body).c_str());
        return;
    }

    SLog("会话地址：%s", redactLaunchDiagnostic(rtspUrl).c_str());

    if (!resumeOnly)
    {
        // 记录“实际首连”的 appId，作为后续自动重连唯一允许 /resume 的原会话应用：
        //   - 404 后经 /applist 纠正：用纠正后的 appIdUsed（不能只记最初请求值）；
        //   - currentGame 非 0：本次首连走的是 /resume，实际对应主机正在运行的应用 currentGame；
        //   - 其余：用 /launch 实际使用的 appIdUsed。
        const int actualAppId = appIdCorrectedByAppList ? appIdUsed
                                                         : (currentGame != 0 ? currentGame : appIdUsed);
        {
            std::lock_guard<std::mutex> lock(g_endLock);
            g_originalAppId = actualAppId;
        }
        SLog("原会话 appId=%d（requested=%d appIdUsed=%d currentGame=%d appListCorrected=%d）",
             actualAppId, appId, appIdUsed, currentGame, (int)appIdCorrectedByAppList);
    }

    if (g_stop) { return; }

    // 4) 交给 moonlight-common-c：RTSP 握手 + 控制/视频/输入流
    SERVER_INFORMATION si;
    LiInitializeServerInformation(&si);

    si.address = host.c_str();
    si.serverInfoAppVersion = appVersion.c_str();
    si.serverInfoGfeVersion = gfeVersion.empty() ? nullptr : gfeVersion.c_str();
    si.rtspSessionUrl = rtspUrl.c_str();
    si.serverCodecModeSupport = codecModeSupport;

    SetStage(Phase::Starting, "connecting：RTSP 握手…");

    if (g_stop)
    {
        return;
    }
    // DS5 物理 USB 触觉 PCM：只在 HTTPS /launch|/resume 完成之后、LiStartConnection 之前，
    // 按“本机有已绑定且就绪的 USB DualSense/Edge 物理端点”门控决定回调是否注册（即是否向主机声明
    // ML_FF_DS5_HAPTICS_PCM）。纯蓝牙/无设备/未就绪会话必须保持回调为 NULL，让主机走普通马达回退；
    // 每次尝试都显式覆盖，避免上一轮的注册残留。回调内部只做有界队列复制，不取 g_padLock/g_mlLock。
    Ds5PcmOnSessionStart();
    const bool ds5PcmCallbackRegistered = Ds5PcmShouldEnable();
    g_connCb.ds5HapticsPcm = ds5PcmCallbackRegistered ? Ds5PcmOnMlcPcmFrame : nullptr;
    g_connCb.ds5HapticsIrV2 = nullptr;   // MLC 要求物理 PCM 与模拟 IR 互斥，二者不能同时非空

    // LiStartConnection 不持锁：握手/建流期间 g_mlReady 仍为 false，手柄发送走快路径
    // 立即返回未连接，既不会访问尚未就绪的输入流，也不会阻塞 UI。
    const int err = LiStartConnection(&si, &sc, &g_connCb, &g_videoCb, &g_audioCb,
                                      nullptr, 0, nullptr, 0);
    if (err != 0)
    {
        RevokeDs5HostCapability();
        Ds5PcmOnSessionStop();
        // LiStartConnection 的返回值就是失败的阶段号（MLC 内部已自行清理）。
        // 重连时 /resume 已经 200，RTSP/建流失败归 Unknown（5）：上层可再探测主机状态，不直接当可重试网络错误。
        if (resumeOnly)
        {
            SetEndInfo(EndUnknown, err, 0);
        }
        Fail("LiStartConnection 失败：%s（%d）", LiGetStageName(err), err);
        return;
    }

    // 连接成功：仅本次实际注册了回调、仍属当前连接且主机支持才允许通告/输出 PCM；
    // 物理端点稍后就绪由 DS5 模块自行更新 ready 位，不能替代本轮回调与主机协商。
    PublishDs5HostCapability(ds5PcmCallbackRegistered);
    {
        // 建流成功返回后才置就绪；若返回前已收到终止（g_connected 已撤销 / g_stop 已置位）
        // 就不置，随后立即进入停止收尾。
        std::lock_guard<std::mutex> lock(g_mlLock);
        if (g_connected && !g_stop)
        {
            g_mlReady = true;
        }
    }

    // ClConnectionStarted 已发布连接状态；不能覆盖握手返回前到达的终止回调。

    // 等停止指令，并在同一工作循环投递本轮 IDR；不再由回调 / UI / setup 起脱离生命周期的线程。
    ServiceIdrRequests(g_idrWorkerGeneration);

    {
        // 锁内撤销就绪：拿到 g_mlLock 即说明所有在途手柄发送（全程持锁调用 MLC 入队）都已离开；
        // 置 false 后立刻放锁，之后的新发送在锁内检查被拒。LiStopConnection 在锁外执行，
        // 不会阻塞 UI，也杜绝它与手柄发送并发访问输入流。
        std::lock_guard<std::mutex> lock(g_mlLock);
        g_mlReady = false;
    }
    SLog("开始收尾：LiStopConnection()");
    LiStopConnection();
    RevokeDs5HostCapability();
    Ds5PcmOnSessionStop();   // 停流/重连清理：清 PCM 队列、静音并撤销 advertise（幂等、非阻塞；不持 g_padLock）
    g_connected = false;
    // 停流后四槽清零并标记更新：上层下一次 TakeFeedback 取到 0 值停震，重连不残留旧反馈。
    ClearAllPadFeedback();

    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        if (g_phase == Phase::Streaming)
        {
            g_phase = Phase::Stopped;
            g_stage = "已停止";
        }
    }
}

} // namespace

// 同 DLL 调用（mlrender 的 setup 可能早于控制/视频流就绪）。锁只用于登记，绝不在调用方线程发 MLC。
extern "C" void MS_QueueDecoderIdr(void)
{
    RequestDecoderIdr();
}

// ---------------------------------------------------------------- 导出

extern "C" {

__declspec(dllexport) int MS_Init(const char* certPemPath, const char* keyPemPath, const char* uniqueId)
{
    if (g_busy)
    {
        return -1; // 先 MS_Stop
    }

    g_certPath = certPemPath ? certPemPath : "";
    g_keyPath = keyPemPath ? keyPemPath : "";
    g_uniqueId = uniqueId ? uniqueId : "";

    if (!FileExists(g_certPath))
    {
        SLog("客户端证书读不到：%s", g_certPath.c_str());
        SetEndInfo(EndRefused, -2, 0);   // 客户端身份/证书问题：归 Refused（重连时直接关，不重试）
        return -2;
    }
    if (!FileExists(g_keyPath))
    {
        SLog("客户端私钥读不到：%s", g_keyPath.c_str());
        SetEndInfo(EndRefused, -3, 0);
        return -3;
    }

    if (!g_wsaStarted)
    {
        WSADATA wsa = {};
        if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0)
        {
            SLog("WSAStartup 失败");
            return -10;
        }
        g_wsaStarted = true;
    }

    InitCallbacks();

    if (g_tls)
    {
        SSL_CTX_free(g_tls);
        g_tls = nullptr;
    }
    ERR_clear_error();

    g_tls = SSL_CTX_new(TLS_client_method());
    if (!g_tls)
    {
        SLog("SSL_CTX_new 失败：%s", SslErrorText().c_str());
        return -11;
    }

    // Sunshine 用的是自签证书，链和主机名都不校验；身份由客户端证书证明。
    // 但主机证书必须 pin：同一域名/端口后面可能挂不同机器（FRP 端口映射），
    // 不校验会连到没配对过的那台。指纹来自 hosts.json（配对时记录）。
    SSL_CTX_set_verify(g_tls, SSL_VERIFY_PEER, VerifyPinnedCert);
    SSL_CTX_set_security_level(g_tls, 0); // 兼容老自签证书的弱参数

    if (SSL_CTX_use_certificate_chain_file(g_tls, g_certPath.c_str()) != 1)
    {
        SLog("加载客户端证书失败（%s）：%s", g_certPath.c_str(), SslErrorText().c_str());
        SetEndInfo(EndRefused, -2, 0);
        return -2;
    }
    if (SSL_CTX_use_PrivateKey_file(g_tls, g_keyPath.c_str(), SSL_FILETYPE_PEM) != 1)
    {
        SLog("加载客户端私钥失败（%s）：%s", g_keyPath.c_str(), SslErrorText().c_str());
        SetEndInfo(EndRefused, -3, 0);
        return -3;
    }
    if (SSL_CTX_check_private_key(g_tls) != 1)
    {
        SLog("证书和私钥不匹配：%s", SslErrorText().c_str());
        SetEndInfo(EndRefused, -4, 0);
        return -4;
    }

    SLog("初始化完成：uniqueid=%s cert=%s", g_uniqueId.c_str(), g_certPath.c_str());
    SetStage(Phase::Idle, "就绪");
    return 0;
}

__declspec(dllexport) int MS_Status(char* stage, int stageLen)
{
    std::lock_guard<std::mutex> lock(g_stateLock);

    if (stage && stageLen > 0)
    {
        strncpy_s(stage, (size_t)stageLen, g_stage.c_str(), _TRUNCATE);
    }

    switch (g_phase)
    {
    case Phase::Starting:  return 1;
    case Phase::Streaming: return 2;
    case Phase::Failed:    return -1;
    default:               return 0;
    }
}

// 设置编码偏好（要在 MS_Start 之前调用）：0=自动，1=H264，2=HEVC，3=AV1
__declspec(dllexport) void MS_SetVideoCodec(int codec)
{
    if (codec < 0 || codec > 4)
    {
        codec = 0;
    }

    g_videoCodec = codec;
    SLog("编码偏好：%d（0=自动 1=H264 2=HEVC 3=AV1 4=PyroWave）", codec);
}

// 设置 HDR（要在 MS_Start 之前调用）：0=SDR，1=HDR10/PQ，2=HLG。
// 对齐 Moonlight-Qt 的 StreamingPreferences::hdrMode：只改 STREAM_CONFIGURATION.hdrMode
// 和 10-bit 格式的优先级，真正的 PQ/HLG 上屏由渲染层决定。
__declspec(dllexport) void MS_SetHdrMode(int mode)
{
    if (mode < 0 || mode > 2)
    {
        mode = 0;
    }

    g_hdrMode = mode;
    SLog("HDR 模式：%d（0=SDR 1=HDR10/PQ 2=HLG）", mode);
}

// 首连/手动改参（resumeOnly=false）与自动重连（resumeOnly=true）共用启动流程；
// 仅 resumeOnly 时强制只用原会话 appId 做 /resume，绝不 /launch 或回退。
static int StartSessionCore(const char* host, int width, int height, int fps, int bitrateKbps, int appId, int httpPort,
                            const char* serverCertSha256, bool resumeOnly)
{
    if (g_busy)
    {
        return -1;
    }
    if (!g_tls)
    {
        return -2;
    }
    if (!host || !*host)
    {
        return -3;
    }
    if (width <= 0 || height <= 0 || fps <= 0 || bitrateKbps <= 0)
    {
        return -4;
    }

    // 每次会话（含重连）都要重新等关键帧：否则第一帧是 P 帧，HEVC/H.264 会解出一片绿
    ML_ResetKeyFrame();
    g_framesIn.store(0);
    g_pyroTargetSize.store(0);
    g_firstRejectTick.store(0);

    // 主机证书 pin（配对时记录）：必须非空并匹配，防止连到同域名下的另一台机器。
    // 老记录没有指纹时直接拒绝，并引导走「配对电脑」的显式 PIN 修复（不引导删除电脑；不再"静默不校验"）。
    g_pinnedCertSha256 = (serverCertSha256 && *serverCertSha256) ? serverCertSha256 : "";
    if (g_pinnedCertSha256.empty())
    {
        if (resumeOnly)
        {
            SetEndInfo(EndRefused, -5, 0);   // 身份/证书缺失：重连明确拒绝，不重试
        }
        Fail("这台电脑没有记录主机证书指纹，无法确认对端身份，不会自动信任新指纹。请打开「配对电脑」输入同一地址（同一 HTTP 端口），按提示到主机网页输入弹出的 PIN 完成安全修复；成功后才会记录指纹，无需删除电脑");
        return -5;
    }
    SSL_CTX_set_verify(g_tls, SSL_VERIFY_PEER, VerifyPinnedCert);
    SLog("主机证书 pin：%s", g_pinnedCertSha256.c_str());

    // 主机的 HTTP 端口（默认 47989）；HTTPS = HTTP - 5。非标准端口的 Sunshine 靠这里对齐，
    // 否则 serverinfo/launch 会连到错误的端口（甚至同 IP 上的另一台主机）。
    if (httpPort <= 5 || httpPort > 65535)
    {
        httpPort = kDefaultHttpPort;
    }
    g_httpsPort = httpPort - 5;
    SLog("主机端口：HTTP=%d HTTPS=%d", httpPort, g_httpsPort);

    // 上一轮可能刚好结束，把线程收尸
    if (g_worker.joinable())
    {
        g_worker.join();
    }

    // 启动选项整体快照（mask + mode 一次 load）：本会话所有 /launch、/resume 及重试共用；
    // 握手期间再调 SetLaunchOptions/SetLaunchMask 只影响下一会话，不改变本轮。
    const int launchOptions = g_launchOptions.load();
    const int launchMask = launchOptions & 0xF;
    // 存储时 mode 已规范化为 0..3（非法→0 自动），两个 bit 解码即得。
    const int gamepadMode = (launchOptions >> 4) & 0x3;
    const std::string_view launchGamepadQuery = GamepadPreferenceQuery(gamepadMode);

    const int requestedAppId = appId > 0 ? appId : 1;
    int sessionAppId = requestedAppId;
    // resumeOnly 的最终校验、原会话 appId 读取与结束状态清零，在下方 TryResetEndInfoForStart 的同一临界区完成。
    // 首连/手动启动：g_originalAppId 延迟到 /launch|/resume 真正成功后，由 SessionThread 按实际应用写入
    // （currentGame 非 0 的 /resume 或 404 后 /applist 纠正的 appId，不能只记录最初请求值）。

    g_stop = false;
    g_connected = false;
    g_packets = 0;
    g_bytes = 0;
    g_hostLatencyTenthMs = 0;
    g_perfLastTime = 0;
    g_perfLastBytes = 0;
    g_perfLastFrames = 0;
    g_perfFps = 0;
    g_perfKbps = 0;
    {
        int originalAppIdNow = 0;
        if (!TryResetEndInfoForStart(resumeOnly, originalAppIdNow))
        {
            // 与迟到终止回调的竞态兜底：检查后若终态已被显式主机终止/强终态更新，不再启动自动重连。
            SLog("MS_Start%s: 拒绝启动（上一轮终态不可重试或缺少原会话 appId）", resumeOnly ? "Reconnect" : "");
            return -6;
        }
        if (resumeOnly)
        {
            sessionAppId = originalAppIdNow;
            if (requestedAppId != sessionAppId)
            {
                SLog("MS_StartReconnect: 传入 appid=%d，与原会话 appid=%d 不同；强制只恢复原会话应用", requestedAppId, sessionAppId);
            }
        }
    }
    {
        // 重连清空：在生命周期锁内撤销就绪并把四槽清零、标记更新（上层取到 0 值停震），
        // 活跃位图与旧反馈都不带入新会话；同时把可能迟到的旧发送挡在 MLC 之外。
        std::lock_guard<std::mutex> lock(g_mlLock);
        g_mlReady = false;
        ClearAllPadFeedback();
    }
    SLog("启动手柄选项：mask=0x%X gamepadMode=%d gamepadQuery=%s（remoteControllersBitmap、gcmap 与 gamepad 使用启动前整体快照）",
         launchMask, gamepadMode, launchGamepadQuery.empty() ? "(omitted)" : launchGamepadQuery.data());
    g_busy = true;
    SetStage(Phase::Starting, "正在建立视频会话…");
    ML_SetRenderPaused(0);
    OpenIdrSession();

    g_worker = std::thread(SessionThread, std::string(host), width, height, fps, bitrateKbps,
                           sessionAppId, launchMask, gamepadMode, resumeOnly);
    return 0;
}

// 原有首连 / 手动改参数入口：行为完全不变（可 /launch、可 /applist 404 重查、可 launch↔resume 400 回退）。
__declspec(dllexport) int MS_Start(const char* host, int width, int height, int fps, int bitrateKbps, int appId, int httpPort, const char* serverCertSha256)
{
    return StartSessionCore(host, width, height, fps, bitrateKbps, appId, httpPort, serverCertSha256, false);
}

// 独立的会话结束/重连失败分类：不依赖会被 worker 收尾覆盖的 g_phase/g_stage；MS_Stop 不覆盖非 None 的分类。
__declspec(dllexport) int MS_GetEndInfo(int* kind, int* errorCode, int* hostNotified)
{
    std::lock_guard<std::mutex> lock(g_endLock);
    if (kind) { *kind = g_endKind; }
    if (errorCode) { *errorCode = g_endError; }
    if (hostNotified) { *hostNotified = g_endHostNotified; }
    return g_endKind;
}

// 自动重连专用入口：仅当原会话之后是“未知/网络/尚未回调（0/1/4/5）”才允许；
// 强制只对原会话 appId 做 /serverinfo + /resume，服务重启/空闲/不同 app/明确拒绝 → 失败且不重试。
__declspec(dllexport) int MS_StartReconnect(const char* host, int width, int height, int fps, int bitrateKbps, int appId, int httpPort, const char* serverCertSha256)
{
    {
        std::lock_guard<std::mutex> lock(g_endLock);
        const int prevKind = g_endKind;
        if (prevKind == EndAppExit || prevKind == EndHostError || prevKind == EndNoGame ||
            prevKind == EndRefused || prevKind == EndServiceStopped)
        {
            SLog("MS_StartReconnect: 拒绝（上一轮终态 kind=%d 不可重试）", prevKind);
            return -6;
        }
        if (g_originalAppId <= 0)
        {
            SLog("MS_StartReconnect: 拒绝（没有原会话 appId）");
            return -6;
        }
    }

    const int rc = StartSessionCore(host, width, height, fps, bitrateKbps, appId, httpPort, serverCertSha256, true);
    SLog("MS_StartReconnect: rc=%d host=%s appId=%d（仅 /resume，绝不 /launch）", rc, host ? host : "", appId);
    return rc;
}

__declspec(dllexport) void MS_Stop(void)
{
    SLog("MS_Stop: busy=%d connected=%d stop=%d packets=%lld", (int)g_busy.load(),
         (int)g_connected.load(), (int)g_stop.load(), g_packets.load());
    // 先让渲染线程空转：否则 join 会卡在 Present/共享纹理路径上（PyroWave 实测 7 秒）
    ML_SetRenderPaused(1);
    g_stop = true;
    RevokeDs5HostCapability();
    CancelIdrSession();

    // 打断可能还卡在 HTTPS 上的工作线程
    SOCKET s = g_httpSocket.exchange(INVALID_SOCKET);
    if (s != INVALID_SOCKET)
    {
        shutdown(s, SD_BOTH);
    }

    // 只有"还没连上"时才用 LiInterruptConnection 打断 LiStartConnection；
    // 已经连上的走正常 LiStopConnection（由工作线程自己调）
    if (g_busy && !g_connected)
    {
        LiInterruptConnection();
    }

    if (g_worker.joinable())
    {
        g_worker.join();
    }

    // 工作线程收尾时已清过一次；这里再兜底清空并标记更新，确保停流后取到 0 值停震。
    ClearAllPadFeedback();
    g_connected = false;
    g_busy = false;
    RecordLocalStopIfNone();   // 本地主动停止：仅当此前无任何终态时记 1=Graceful，绝不覆盖已回调的真实原因

    {
        std::lock_guard<std::mutex> lock(g_stateLock);
        if (g_phase != Phase::Failed)
        {
            g_phase = Phase::Idle;
            g_stage = "空闲";
        }
    }
    SLog("已停止");
}

__declspec(dllexport) int MS_SendMouseMove(int dx, int dy)
{
    if (!g_connected)
    {
        return -1;
    }
    if (dx < -32768) { dx = -32768; }
    if (dx > 32767) { dx = 32767; }
    if (dy < -32768) { dy = -32768; }
    if (dy > 32767) { dy = 32767; }
    return LiSendMouseMoveEvent((short)dx, (short)dy);
}

// 绝对鼠标：把光标直接放到「流画面坐标系」的 (x, y)。
// 好处是没有相对增量累积误差、也不受主机端指针加速影响（远程主机最容易踩这个）。
// 本地光标模式：0 = 主机把光标画进视频（默认），1 = 主机不发光标像素，改发光标更新由客户端自己画
extern "C" __declspec(dllexport) int MS_SetCursorMode(int mode)
{
    const int rc = LiSetCursorMode(mode);
    SLog("光标模式：%s → rc=%d（host features=0x%x）",
         mode == 1 ? "本地渲染" : "视频内合成", rc, LiGetHostFeatureFlags());
    return rc;
}

// 当前光标状态：visible / shapeId / 宽高 / 热点
extern "C" __declspec(dllexport) int MS_CursorInfo(int* visible, int* shapeId, int* width, int* height, int* hotX, int* hotY)
{
    std::lock_guard<std::mutex> lock(g_cursorMutex);
    if (visible) { *visible = g_cursorVisible ? 1 : 0; }
    if (shapeId) { *shapeId = (int)g_cursorShapeId; }
    if (width) { *width = g_cursorW; }
    if (height) { *height = g_cursorH; }
    if (hotX) { *hotX = g_cursorHotX; }
    if (hotY) { *hotY = g_cursorHotY; }
    return 0;
}

// 收到过多少次光标更新（诊断用）
extern "C" __declspec(dllexport) unsigned MS_CursorUpdates(void)
{
    std::lock_guard<std::mutex> lock(g_cursorMutex);
    return g_cursorUpdates;
}

// 拷贝当前光标形状的 BGRA 像素（buffer 为 nullptr 时只返回需要的字节数）
extern "C" __declspec(dllexport) int MS_CursorShape(unsigned char* buffer, int capacity, int* shapeId)
{
    std::lock_guard<std::mutex> lock(g_cursorMutex);
    if (shapeId) { *shapeId = (int)g_cursorShapeId; }

    const int needed = (int)g_cursorPixels.size();
    if (!buffer)
    {
        return needed;
    }

    if (capacity < needed)
    {
        return -needed;
    }

    if (needed > 0)
    {
        memcpy(buffer, g_cursorPixels.data(), (size_t)needed);
    }

    return needed;
}
// 主机能力位（LI_FF_CURSOR_SHAPE = 0x40 表示支持本地光标模式）
extern "C" __declspec(dllexport) unsigned MS_HostFeatures(void)
{
    return LiGetHostFeatureFlags();
}
__declspec(dllexport) int MS_SendMousePosition(int x, int y, int width, int height)
{
    if (!g_connected)
    {
        return -1;
    }
    if (width <= 0 || height <= 0)
    {
        return -2;
    }
    if (x < 0) { x = 0; }
    if (y < 0) { y = 0; }
    if (x >= width) { x = width - 1; }
    if (y >= height) { y = height - 1; }
    if (width > 32767) { width = 32767; }
    if (height > 32767) { height = 32767; }

    return LiSendMousePositionEvent((short)x, (short)y, (short)width, (short)height);
}

// vk：Win32 Virtual Key（0x41='A'，0x0D=Enter…）；down：1 按下 / 0 抬起；
// modifiers：MODIFIER_* 位（SHIFT=1 CTRL=2 ALT=4 META=8 EXTENDED=0x10），一般传 0，
// MLC 会按 VK 自己修正左右修饰键。
__declspec(dllexport) int MS_SendKey(int vk, int down, int modifiers)
{
    if (!g_connected)
    {
        return -1;
    }
    if (vk <= 0 || vk > 0xFF)
    {
        return -2;
    }

    // Moonlight/Sunshine 的约定：keyCode 高位置 1 表示"这是 VK 码，不要按扫描码处理"
    const short code = (short)(0x8000 | (vk & 0xFF));
    return LiSendKeyboardEvent(code,
                               down ? KEY_ACTION_DOWN : KEY_ACTION_UP,
                               (char)modifiers);
}

// button：1 左 2 中 3 右 4 X1 5 X2（对应 Limelight 的 BUTTON_*）
__declspec(dllexport) int MS_SendMouseButton(int button, int down)
{
    if (!g_connected)
    {
        return -1;
    }
    if (button < 1 || button > 5)
    {
        return -2;
    }
    return LiSendMouseButtonEvent(down ? BUTTON_ACTION_PRESS : BUTTON_ACTION_RELEASE, button);
}

// clicks：正数向上滚，一格 = 1（MLC 内部乘 120）
__declspec(dllexport) int MS_SendMouseScroll(int clicks)
{
    if (!g_connected)
    {
        return -1;
    }
    if (clicks < -127) { clicks = -127; }
    if (clicks > 127) { clicks = 127; }
    return LiSendScrollEvent((signed char)clicks);
}

__declspec(dllexport) int MS_SendMouseHScroll(int clicks)
{
    if (!g_connected)
    {
        return -1;
    }
    if (clicks < -127) { clicks = -127; }
    if (clicks > 127) { clicks = 127; }
    return LiSendHScrollEvent((signed char)clicks);
}

__declspec(dllexport) void MS_Stats(long long* packets, long long* bytes, int* connected)
{
    if (packets) { *packets = g_packets.load(); }
    if (bytes) { *bytes = g_bytes.load(); }
    if (connected) { *connected = g_connected ? 1 : 0; }
}

// 性能浮窗：一次取回 6 个值（UI 线程每 0.5s 调一次）
// out = { fps, 编码ms(主机), 解码ms, 网络ms(RTT/2), 丢包%, 码率kbps }
__declspec(dllexport) void MS_Perf(float* out)
{
    if (!out)
    {
        return;
    }

    for (int i = 0; i < 7; i++)
    {
        out[i] = 0;
    }

    int decodedFrames = 0;
    double lastDecodeMs = 0;
    double presentMs = 0;
    ML_Stats(&decodedFrames, &lastDecodeMs, &presentMs);

    const double now = PerfNowSeconds();
    const uint64_t bytes = (uint64_t)LiGetRTPVideoBytesReceived();

    if (g_perfLastTime <= 0)
    {
        g_perfLastTime = now;
        g_perfLastBytes = (long long)bytes;
        g_perfLastFrames = decodedFrames;
    }
    else
    {
        const double dt = now - g_perfLastTime;
        if (dt >= 0.25)
        {
            const int frames = decodedFrames - g_perfLastFrames;
            const long long deltaBytes = (long long)bytes - g_perfLastBytes;
            g_perfFps = (float)(frames / dt);
            g_perfKbps = (float)((double)deltaBytes * 8.0 / 1000.0 / dt);
            g_perfLastTime = now;
            g_perfLastBytes = (long long)bytes;
            g_perfLastFrames = decodedFrames;
        }
    }

    uint32_t rtt = 0;
    uint32_t rttVariance = 0;
    LiGetEstimatedRttInfo(&rtt, &rttVariance);

    const float encodeMs = g_hostLatencyTenthMs.load() / 10.0f;   // 主机编码（PyroWave 上报，普通编码为 0）
    const float netMs = rtt / 2.0f;                               // 网络单程
    const float decodeMs = (float)lastDecodeMs;
    const float renderMs = (float)presentMs;

    out[0] = g_perfFps;
    out[1] = encodeMs;
    out[2] = decodeMs;
    out[3] = netMs;
    out[4] = (float)LiGetEstimatedVideoFrameLossPercentage();    out[5] = g_perfKbps;
    // 帧延迟 = 端到端：主机编码 + 网络单程 + 客户端解码 + 上屏
    out[6] = encodeMs + netMs + decodeMs + renderMs;

    {
        static int perfLogTick = 0;
        if (++perfLogTick % 60 == 0)
        {
            SLog("perf: enc=%.1f net=%.1f dec=%.1f render=%.1f e2e=%.1f fps=%.1f loss=%.1f%% kbps=%.0f",
                 encodeMs, netMs, decodeMs, renderMs, out[6], out[0], out[4], out[5]);
    }
}

} // extern "C"
extern "C" int LiSendDynamicResolution(int width, int height);

// 通过控制流请求主机改分辨率（Sunshine 统一动态参数包 0x5506：int[type=0, width, height]）
extern "C" __declspec(dllexport) int MS_RequestResolution(int width, int height)
{
    if (width <= 0 || height <= 0)
    {
        return -1;
    }

    return LiSendDynamicResolution(width, height);
}


// ---------------- 多点触控（Sunshine 扩展） ----------------
// 主机是否支持触摸：对应 MLC 的 LI_FF_PEN_TOUCH_EVENTS
extern "C" __declspec(dllexport) int MS_TouchSupported(void)
{
    return (LiGetHostFeatureFlags() & LI_FF_PEN_TOUCH_EVENTS) != 0 ? 1 : 0;
}

// type: 1=DOWN 2=UP 3=MOVE 4=CANCEL；x/y 为相对视频区域的 0..1 归一化坐标
extern "C" __declspec(dllexport) int MS_SendTouch(int type, unsigned int pointerId, float x, float y)
{
    if (x < 0.0f) { x = 0.0f; }
    if (x > 1.0f) { x = 1.0f; }
    if (y < 0.0f) { y = 0.0f; }
    if (y > 1.0f) { y = 1.0f; }

    return LiSendTouchEvent((uint8_t)type, pointerId, x, y, 1.0f, 0.0f, 0.0f, LI_ROT_UNKNOWN);
}

// 请求主机立刻发一个关键帧（画面卡住时用来恢复）
extern "C" __declspec(dllexport) int MS_RequestIdr(void)
{
    // 只向当前会话登记；UI 不等待 MLC/锁外线程，空闲/停机时丢弃，旧代次不会落到下一次 Start。
    RequestManualIdr();
    return 0;
}
// ---- 手柄（多槽 0..3）：到达 / 状态 / 触摸 / 四槽反馈 ----
// 导出给托管桥 GamepadBridge（src/Streaming/GamepadBridge.cs）。
// 每次进入 MLC 都在 g_mlLock 内先检查 PadInputReady() 再调用（MLC 发送只是非阻塞入队）：
//   * 未连接、已断开（g_connected=false / g_stop=true）或正在停止 → 返回 -1，不触碰 MLC；
//   * 槽位非法 → 返回 -2；其它非 0 为 MLC 原始返回码；0 成功。
// 停止线程在锁内撤销就绪后才于锁外 LiStopConnection，所以持锁发送与停机天然互斥；
// LiStartConnection / LiStopConnection 本身从不持锁。
static bool PadInputReady()
{
    return g_mlReady.load() && g_connected.load() && !g_stop.load();
}

// 旧入口（保留）：只设活动手柄位图（低 4 位），mode 位写 0，把类型偏好清回自动；
// 等价于 MS_GamepadSetLaunchOptions(mask, 0)。
extern "C" __declspec(dllexport) void MS_GamepadSetLaunchMask(int mask)
{
    g_launchOptions.store(mask & 0xF);
}

// 一次设置 mask 与手柄类型偏好（单次原子 store = 整体快照）：
// mode 0=自动、1=Xbox360、2=DualShock4、3=DualSense；其它值（负数/越界/极大）一律按自动 0 处理。
// mask 只取低 4 位（槽 0..3）。偏好只在 /launch、/resume 查询中生效，不改变 arrival 透传的能力位。
extern "C" __declspec(dllexport) void MS_GamepadSetLaunchOptions(int mask, int mode)
{
    const int normalizedMode = (mode >= 0 && mode <= 3) ? mode : 0;
    g_launchOptions.store((mask & 0xF) | (normalizedMode << 4));
}

extern "C" __declspec(dllexport) int MS_GamepadIsConnected(void)
{
    return PadInputReady() ? 1 : 0;
}

// 到达：附带按钮集与能力位（LI_CTYPE_* / LI_CCAP_*）；不支持到达扩展的主机由 MLC 自动回退。
extern "C" __declspec(dllexport) int MS_GamepadArrival(int slot, int mask, int type, int buttons, int caps)
{
    if (slot < 0 || slot >= kPadSlots)
    {
        return -2;
    }
    std::lock_guard<std::mutex> lock(g_mlLock);
    if (!PadInputReady())
    {
        return -1;
    }

    // mask 是本轮全部活动槽位图：先更新槽状态（新到达清零 / 拔出清空），再通知主机。
    UpdatePadActiveMask(mask);
    return LiSendControllerArrivalEvent((uint8_t)slot, (uint16_t)(mask & 0xF), (uint8_t)(type & 0xFF),
                                       (uint32_t)buttons, (uint16_t)(caps & 0xFFFF));
}

extern "C" __declspec(dllexport) int MS_GamepadSend(int slot, int mask, int buttons,
    int lt, int rt, int lx, int ly, int rx, int ry)
{
    if (slot < 0 || slot >= kPadSlots)
    {
        return -2;
    }
    std::lock_guard<std::mutex> lock(g_mlLock);
    if (!PadInputReady())
    {
        return -1;
    }

    // 即使 slot 不在 mask 中（拔出/关闭该槽时的空事件）也照常转发，由主机据此移除手柄；
    // 同时按位图清空被移除槽位的反馈，不影响其他槽。
    UpdatePadActiveMask(mask);

    lt = std::clamp(lt, 0, 255);
    rt = std::clamp(rt, 0, 255);
    lx = std::clamp(lx, -32768, 32767);
    ly = std::clamp(ly, -32768, 32767);
    rx = std::clamp(rx, -32768, 32767);
    ry = std::clamp(ry, -32768, 32767);
    return LiSendMultiControllerEvent((short)slot, (short)(mask & 0xF), buttons,
        (unsigned char)lt, (unsigned char)rt, (short)lx, (short)ly, (short)rx, (short)ry);
}

// 触摸板：kind = LI_TOUCH_EVENT_DOWN(1)/UP(2)/MOVE(3)/CANCEL(4)，finger 0/1 → pointerId，
// x/y/pressure 归一化 0..1（越界或 NaN clamp）。
extern "C" __declspec(dllexport) int MS_GamepadTouch(int slot, int kind, int finger,
    float x, float y, float pressure)
{
    if (slot < 0 || slot >= kPadSlots)
    {
        return -2;
    }
    if (kind < LI_TOUCH_EVENT_DOWN || kind > LI_TOUCH_EVENT_CANCEL)
    {
        return -2;
    }
    if (finger < 0)
    {
        return -2;
    }
    std::lock_guard<std::mutex> lock(g_mlLock);
    if (!PadInputReady())
    {
        return -1;
    }

    if (!(x >= 0.0f)) { x = 0.0f; }
    if (x > 1.0f) { x = 1.0f; }
    if (!(y >= 0.0f)) { y = 0.0f; }
    if (y > 1.0f) { y = 1.0f; }
    if (!(pressure >= 0.0f)) { pressure = 0.0f; }
    if (pressure > 1.0f) { pressure = 1.0f; }
    return LiSendControllerTouchEvent((uint8_t)slot, (uint8_t)kind, (uint32_t)finger, x, y, pressure);
}

// 取 slot 反馈：1 = 自上次读取后有更新（四值写该槽最新值并清除标记）；0 = 无更新（仍写最新值）。
extern "C" __declspec(dllexport) int MS_GamepadTakeFeedback(int slot, int* low, int* high, int* left, int* right)
{
    return TakePadFeedback(slot, low, high, left, right) ? 1 : 0;
}
} // extern "C"

// nav 的手柄高级反馈桥（自适应扳机 / RGB LED / 体感请求与上报 / 电池上报）：文件末尾全局作用域 include。
// 依赖前面已有的 Limelight.h、g_mlLock/g_mlReady/g_connected/g_stop、kPadSlots、PadInputReady()。
#include "gamepad_effects.inl"

// log 的 DS5 物理 USB 触觉 PCM 输出：同为文件末尾全局作用域 include；依赖 Limelight.h 的 LI_DS5_HAPTICS_PCM_FRAME /
// LI_FF_DS5_HAPTICS_PCM 与已有 SLog。状态/锁/线程均在 .inl 内，不取 g_padLock/g_mlLock。
#include "ds5_pcm.inl"
