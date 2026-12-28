// ds5_pcm.inl — USB DualSense / DualSense Edge physical haptics (WASAPI shared render).
// Included once at global scope from mlsession.cpp (after SLog / Limelight.h). All state, COM and
// WASAPI objects owned by one lazily-started worker thread; other threads only copy into bounded
// per-slot queues or atomically publish small requests/snapshots. Never blocks the UI or MLC thread.
// Device binding is strictly: SDL HID interface path -> SetupDi/CM USB Sony DS5/Edge + ContainerId ->
// exactly one active 4ch/48kHz render endpoint with the same ContainerId. No default device / names.
#include <windows.h>
#include <objbase.h>
#include <mmreg.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <setupapi.h>
#include <cfgmgr32.h>
#include <propkey.h>
#include <propvarutil.h>
#include <wrl/client.h>
#include <Limelight.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <condition_variable>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "setupapi.lib")
#pragma comment(lib, "cfgmgr32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "uuid.lib")

namespace ds5pcm {

using Microsoft::WRL::ComPtr;

constexpr int kSlots = 4;
constexpr int kQueueCapacity = 32;
constexpr unsigned kMaxFrames = 480;
constexpr unsigned kProbeBackoffMs = 2000;
constexpr unsigned kValidateIntervalMs = 2000;
constexpr unsigned kIdleTimeoutMs = 500;
constexpr unsigned kWriteTimeoutMs = 200;
constexpr unsigned kRetryBlockedMs = 3;
constexpr unsigned kPrebufferFrames = 720;
constexpr uint32_t kReadyBits = 0xFu;

// Property keys built locally (avoids INITGUID in this translation unit).
static const PROPERTYKEY kPkeyContainerId = {
    { 0x8c7ed206, 0x3f8a, 0x4827, { 0xb3, 0xab, 0xae, 0x9e, 0x1f, 0xae, 0xfc, 0x6c } }, 2
};
static const DEVPROPKEY kDevContainerId = {
    { 0x8c7ed206, 0x3f8a, 0x4827, { 0xb3, 0xab, 0xae, 0x9e, 0x1f, 0xae, 0xfc, 0x6c } }, 2
};
static const DEVPROPKEY kDevHardwareIds = {
    { 0xa45c254e, 0xdf1c, 0x4efd, { 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0 } }, 3
};
static const DEVPROPKEY kDevEnumeratorName = {
    { 0xa45c254e, 0xdf1c, 0x4efd, { 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0 } }, 24
};
static const GUID kHidInterfaceGuid = {
    0x4d1e55b2, 0xf16f, 0x11cf, { 0x88, 0xcb, 0x00, 0x11, 0x11, 0x00, 0x00, 0x30 }
};
static const GUID kWaveSubtypePcm = {
    WAVE_FORMAT_PCM, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 }
};
static const GUID kWaveSubtypeFloat = {
    WAVE_FORMAT_IEEE_FLOAT, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 }
};

struct FormatInfo {
    uint32_t formatTag = 0;
    uint32_t channels = 0;
    uint32_t sampleRate = 0;
    uint32_t bits = 0;
    bool isFloat = false;
};

static bool SameFormat(const FormatInfo& a, const FormatInfo& b)
{
    return a.formatTag == b.formatTag && a.channels == b.channels &&
           a.sampleRate == b.sampleRate && a.bits == b.bits && a.isFloat == b.isFloat;
}

// Accepts shared-mode 4-channel / 48 kHz output as PCM16, PCM32 or float32 (plain or EXTENSIBLE).
static bool FormatAccepted(const FormatInfo& f)
{
    if (f.channels != 4 || f.sampleRate != 48000) return false;
    if (f.formatTag == WAVE_FORMAT_IEEE_FLOAT) return f.isFloat && f.bits == 32;
    if (f.formatTag == WAVE_FORMAT_EXTENSIBLE) {
        return f.isFloat ? f.bits == 32 : (f.bits == 16 || f.bits == 32);
    }
    if (f.formatTag == WAVE_FORMAT_PCM) return !f.isFloat && (f.bits == 16 || f.bits == 32);
    return false;
}

static FormatInfo ParseWaveFormat(const WAVEFORMATEX* wf)
{
    FormatInfo f;
    if (!wf) return f;
    f.formatTag = wf->wFormatTag;
    f.channels = wf->nChannels;
    f.sampleRate = wf->nSamplesPerSec;
    f.bits = wf->wBitsPerSample;
    if (wf->wFormatTag == WAVE_FORMAT_EXTENSIBLE) {
        if (wf->cbSize < sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX)) {
            f.formatTag = 0;
            return f;
        }
        const auto* ext = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(wf);
        if (IsEqualGUID(ext->SubFormat, kWaveSubtypePcm)) f.isFloat = false;
        else if (IsEqualGUID(ext->SubFormat, kWaveSubtypeFloat)) f.isFloat = true;
        else f.formatTag = 0;
    } else if (wf->wFormatTag == WAVE_FORMAT_IEEE_FLOAT) {
        f.isFloat = true;
    }
    return f;
}

struct HidInfo {
    GUID containerId{};
    uint32_t vendor = 0;
    uint32_t product = 0;
    bool usb = false;
};

struct EndpointInfo {
    std::wstring id;
    GUID containerId{};
    bool active = false;
    FormatInfo fmt;
    ComPtr<IMMDevice> device;   // real backend only; owned/used by the worker
};

struct FakeHid {
    std::wstring path;
    GUID containerId{};
    uint32_t vendor = 0;
    uint32_t product = 0;
    bool usb = false;
};

struct FakeEndpoint {
    std::wstring id;
    GUID containerId{};
    bool active = false;
    FormatInfo fmt;
    uint32_t fault = 0;
};

struct FramePacket {
    uint32_t sequence = 0;
    uint8_t flags = 0;
    uint16_t frames = 0;
    int16_t pcm[kMaxFrames * 2] = {};
};

struct PacketQueue {
    FramePacket items[kQueueCapacity];
    uint32_t head = 0;
    uint32_t count = 0;
    void Clear() { head = 0; count = 0; }
    FramePacket& Head() { return items[head]; }
    void Pop() { head = (head + 1) % kQueueCapacity; count--; }
};

struct Tracker {
    bool active = false;
    uint32_t expected = 0;

    enum class Act { Accept, ResetAccept, End, Ignore };

    Act Observe(uint8_t flags, uint32_t sequence)
    {
        if (flags & LI_DS5_HAPTICS_PCM_FLAG_STREAM_END) {
            if (!active) return Act::Ignore;
            active = false;
            return Act::End;
        }
        const bool start = (flags & LI_DS5_HAPTICS_PCM_FLAG_STREAM_START) != 0;
        const bool jump = active && sequence != expected;
        const bool discontinuity = (flags & LI_DS5_HAPTICS_PCM_FLAG_DISCONTINUITY) != 0;
        active = true;
        expected = sequence + 1;
        return (start || jump || discontinuity) ? Act::ResetAccept : Act::Accept;
    }

    void reset() { active = false; }
};

static void ds5pcmShutdownImpl();

struct Sink {
    bool open = false;
    bool started = false;
    bool fake = false;
    FormatInfo fmt;
    UINT32 bufferFrames = 0;
    std::wstring endpointId;
    ComPtr<IAudioClient> client;
    ComPtr<IAudioRenderClient> render;
};

enum class WriteResult { Ok, WouldBlock, Failed };

struct State {
    std::mutex m;
    std::condition_variable cv;
    bool enabled = false;
    bool stop = false;
    bool wake = false;
    bool forceProbe = false;
    bool workerRunning = false;
    bool workerBusy = false;
    bool shuttingDown = false;
    std::thread worker;

    std::wstring reqPath[kSlots];
    bool reqHasPath[kSlots] = {};
    uint64_t reqGen[kSlots] = {};

    PacketQueue queues[kSlots];
    uint64_t queueSerial[kSlots] = {};

    std::atomic<uint32_t> readyMask{ 0 };
    std::atomic<bool> hostNegotiated{ false };
    uint32_t epoch = 0;

    std::atomic<uint32_t> mirrorOpen[kSlots] = {};
    std::atomic<uint32_t> mirrorStarted[kSlots] = {};
    std::atomic<uint32_t> mirrorStream[kSlots] = {};
    std::atomic<uint32_t> mirrorBackoff[kSlots] = {};
    std::atomic<uint32_t> mirrorPrebuffer[kSlots] = {};
    std::atomic<uint32_t> cOpen[kSlots] = {};
    std::atomic<uint32_t> cClose[kSlots] = {};
    std::atomic<uint32_t> cStart[kSlots] = {};
    std::atomic<uint32_t> cReset[kSlots] = {};
    std::atomic<uint32_t> cWriteTimeout[kSlots] = {};
    std::atomic<uint32_t> cIdleReset[kSlots] = {};
    std::atomic<uint32_t> cProbeFail[kSlots] = {};
    std::atomic<uint32_t> cDropped[kSlots] = {};
    std::atomic<uint32_t> cInvalid[kSlots] = {};

    // Offline test backend (never touches Win32 devices while fakeMode is set).
    bool fakeMode = false;
    std::vector<FakeHid> fakeHids;
    std::vector<FakeEndpoint> fakeEps;
    std::vector<uint8_t> fakeCapture[kSlots];

    ~State() { ds5pcmShutdownImpl(); }
};

static State& G()
{
    static State g;
    return g;
}

enum class Phase { None, Unprobed, Ready, Backoff };

struct WorkerSlot {
    uint64_t appliedGen = 0;
    std::wstring appliedPath;
    bool hasPath = false;
    Phase phase = Phase::None;
    Sink sink;
    FormatInfo fmt;
    std::wstring endpointId;
    GUID containerId{};
    Tracker tracker;
    uint32_t prebufferFrames = 0;
    uint64_t nextProbeMs = 0;
    uint64_t nextValidateMs = 0;
    uint64_t lastFrameMs = 0;
    uint64_t blockedSinceMs = 0;
    uint64_t blockedUntilMs = 0;
    bool headObserved = false;   // tracker already saw the queue head (retries after WouldBlock must not re-observe)
    uint64_t headSerial = 0;
    std::string lastFailReason;
};

// ------------------------------------------------------------------------------------------------
// Format helpers / rendering
// ------------------------------------------------------------------------------------------------

// Expands interleaved s16 stereo into the endpoint's 4-channel layout: [silence, silence, L, R].
static unsigned RenderFourChannel(BYTE* dst, const int16_t* pcm, unsigned frames, const FormatInfo& fmt)
{
    if (!dst || !pcm || frames == 0) return 0;
    if (fmt.isFloat) {
        float* out = reinterpret_cast<float*>(dst);
        for (unsigned i = 0; i < frames; ++i) {
            out[i * 4 + 0] = 0.0f;
            out[i * 4 + 1] = 0.0f;
            out[i * 4 + 2] = static_cast<float>(pcm[i * 2]) / 32768.0f;
            out[i * 4 + 3] = static_cast<float>(pcm[i * 2 + 1]) / 32768.0f;
        }
        return frames * 16u;
    }
    if (fmt.bits == 16) {
        int16_t* out = reinterpret_cast<int16_t*>(dst);
        for (unsigned i = 0; i < frames; ++i) {
            out[i * 4 + 0] = 0;
            out[i * 4 + 1] = 0;
            out[i * 4 + 2] = pcm[i * 2];
            out[i * 4 + 3] = pcm[i * 2 + 1];
        }
        return frames * 8u;
    }
    int32_t* out = reinterpret_cast<int32_t*>(dst);
    for (unsigned i = 0; i < frames; ++i) {
        out[i * 4 + 0] = 0;
        out[i * 4 + 1] = 0;
        out[i * 4 + 2] = static_cast<int32_t>(pcm[i * 2]) * 65536;
        out[i * 4 + 3] = static_cast<int32_t>(pcm[i * 2 + 1]) * 65536;
    }
    return frames * 16u;
}

// ------------------------------------------------------------------------------------------------
// Real Windows backend: HID interface path -> ContainerId, endpoint enumeration, WASAPI sink
// ------------------------------------------------------------------------------------------------

static bool ReadCmProperty(DEVINST dev, const DEVPROPKEY& key, std::vector<BYTE>& bytes, DEVPROPTYPE& type)
{
    bytes.clear();
    ULONG size = 0;
    type = 0;
    CONFIGRET cr = CM_Get_DevNode_PropertyW(dev, &key, &type, nullptr, &size, 0);
    if ((cr != CR_BUFFER_SMALL && cr != CR_SUCCESS) || size == 0) return false;
    bytes.assign(size, 0);
    cr = CM_Get_DevNode_PropertyW(dev, &key, &type, bytes.data(), &size, 0);
    if (cr != CR_SUCCESS || size == 0) return false;
    bytes.resize(size);
    return true;
}

static bool FindSonyUsbId(const std::vector<BYTE>& bytes, uint32_t* pidOut)
{
    if (bytes.size() < sizeof(wchar_t)) return false;
    const size_t n = bytes.size() / sizeof(wchar_t);
    const wchar_t* text = reinterpret_cast<const wchar_t*>(bytes.data());
    size_t pos = 0;
    while (pos < n && text[pos] != L'\0') {
        size_t end = pos;
        while (end < n && text[end] != L'\0') ++end;
        std::wstring id(text + pos, end - pos);
        for (auto& ch : id) {
            if (ch >= L'A' && ch <= L'Z') ch = static_cast<wchar_t>(ch - L'A' + L'a');
        }
        if (id.find(L"vid_054c") != std::wstring::npos) {
            if (id.find(L"pid_0ce6") != std::wstring::npos) {
                if (pidOut) *pidOut = 0x0CE6;
                return true;
            }
            if (id.find(L"pid_0df2") != std::wstring::npos) {
                if (pidOut) *pidOut = 0x0DF2;
                return true;
            }
        }
        pos = end + 1;
    }
    return false;
}

static bool ResolveHidReal(const std::wstring& path, HidInfo& out, const char*& reason)
{
    HDEVINFO h = SetupDiGetClassDevsW(&kHidInterfaceGuid, nullptr, nullptr,
                                      DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (h == INVALID_HANDLE_VALUE) {
        reason = "SetupDiGetClassDevs(HID) failed";
        return false;
    }
    struct Guard { HDEVINFO h; ~Guard() { SetupDiDestroyDeviceInfoList(h); } } guard{ h };

    GUID container{};
    bool gotContainer = false;
    std::wstring instanceId;

    for (DWORD index = 0;; ++index) {
        SP_DEVICE_INTERFACE_DATA ifd{};
        ifd.cbSize = sizeof(ifd);
        if (!SetupDiEnumDeviceInterfaces(h, nullptr, &kHidInterfaceGuid, index, &ifd)) break;

        DWORD needed = 0;
        SetupDiGetDeviceInterfaceDetailW(h, &ifd, nullptr, 0, &needed, nullptr);
        if (needed == 0) continue;
        std::vector<BYTE> detailBuf(needed);
        auto* detail = reinterpret_cast<PSP_DEVICE_INTERFACE_DETAIL_DATA_W>(detailBuf.data());
        detail->cbSize = sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W);
        SP_DEVINFO_DATA devInfo{};
        devInfo.cbSize = sizeof(devInfo);
        if (!SetupDiGetDeviceInterfaceDetailW(h, &ifd, detail, needed, nullptr, &devInfo)) continue;
        if (_wcsicmp(detail->DevicePath, path.c_str()) != 0) continue;

        DEVPROPTYPE type = 0;
        DWORD size = 0;
        if (!SetupDiGetDevicePropertyW(h, &devInfo, &kDevContainerId, &type,
                                       reinterpret_cast<PBYTE>(&container), sizeof(container), &size, 0) ||
            type != DEVPROP_TYPE_GUID || size != sizeof(GUID)) {
            reason = "HID device has no ContainerId";
            return false;
        }
        gotContainer = true;

        DWORD len = 0;
        if (!SetupDiGetDeviceInstanceIdW(h, &devInfo, nullptr, 0, &len) || len == 0) {
            reason = "SetupDiGetDeviceInstanceId failed";
            return false;
        }
        std::vector<wchar_t> idBuf(len + 1, L'\0');
        if (!SetupDiGetDeviceInstanceIdW(h, &devInfo, idBuf.data(), len + 1, nullptr)) {
            reason = "SetupDiGetDeviceInstanceId failed";
            return false;
        }
        instanceId = idBuf.data();
        break;
    }

    if (!gotContainer) {
        reason = "SDL HID path is not a present HID device interface";
        return false;
    }
    if (instanceId.empty()) {
        reason = "HID device instance id missing";
        return false;
    }

    DEVINST devInst = 0;
    if (CM_Locate_DevNodeW(&devInst, instanceId.data(), 0) != CR_SUCCESS) {   // 0 == local machine
        reason = "CM_Locate_DevNode failed";
        return false;
    }

    std::vector<BYTE> bytes;
    DEVPROPTYPE type = 0;
    uint32_t pid = 0;
    if (!ReadCmProperty(devInst, kDevHardwareIds, bytes, type) ||
        type != DEVPROP_TYPE_STRING_LIST || !FindSonyUsbId(bytes, &pid)) {
        reason = "HID interface is not a USB-attached Sony DualSense/Edge";
        return false;
    }

    // Walking up to a USB-enumerated ancestor also rules out Bluetooth HID collections.
    bool usbSony = false;
    DEVINST cur = devInst;
    for (int depth = 0; depth < 10; ++depth) {
        if (ReadCmProperty(cur, kDevEnumeratorName, bytes, type) && type == DEVPROP_TYPE_STRING) {
            const size_t n = bytes.size() / sizeof(wchar_t);
            const wchar_t* text = reinterpret_cast<const wchar_t*>(bytes.data());
            std::wstring enumerator(text, wcsnlen(text, n));
            if (_wcsicmp(enumerator.c_str(), L"USB") == 0) {
                uint32_t ancestorPid = 0;
                if (ReadCmProperty(cur, kDevHardwareIds, bytes, type) &&
                    type == DEVPROP_TYPE_STRING_LIST && FindSonyUsbId(bytes, &ancestorPid)) {
                    pid = ancestorPid;
                    usbSony = true;
                    break;
                }
            }
        }
        DEVINST parent = 0;
        if (CM_Get_Parent(&parent, cur, 0) != CR_SUCCESS) break;
        cur = parent;
    }
    if (!usbSony) {
        reason = "HID interface has no USB Sony DualSense/Edge ancestor";
        return false;
    }

    out.containerId = container;
    out.vendor = 0x054C;
    out.product = pid;
    out.usb = true;
    return true;
}

static bool IsHidPathSyntax(const std::wstring& path)
{
    static const wchar_t kPrefix[] = L"\\\\?\\hid#";
    return path.size() > 8 && path.size() <= 4096 && _wcsnicmp(path.c_str(), kPrefix, 8) == 0;
}

static bool HidAccepted(const HidInfo& h)
{
    return h.usb && h.vendor == 0x054C && (h.product == 0x0CE6 || h.product == 0x0DF2);
}

static bool ResolveHid(State& g, const std::wstring& path, HidInfo& out, const char*& reason)
{
    if (!IsHidPathSyntax(path)) {
        reason = "not a Windows HID interface path";
        return false;
    }
    if (g.fakeMode) {
        std::lock_guard<std::mutex> lk(g.m);
        for (const auto& h : g.fakeHids) {
            if (_wcsicmp(h.path.c_str(), path.c_str()) == 0) {
                out.containerId = h.containerId;
                out.vendor = h.vendor;
                out.product = h.product;
                out.usb = h.usb;
                return true;
            }
        }
        reason = "HID interface path not found";
        return false;
    }
    return ResolveHidReal(path, out, reason);
}

static bool QueryEndpointFormat(IMMDevice* device, FormatInfo& out)
{
    out = FormatInfo{};
    ComPtr<IAudioClient> client;
    if (!device || FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                                           reinterpret_cast<void**>(client.GetAddressOf())))) {
        return false;
    }
    WAVEFORMATEX* mix = nullptr;
    if (FAILED(client->GetMixFormat(&mix)) || !mix) {
        if (mix) CoTaskMemFree(mix);
        return false;
    }
    out = ParseWaveFormat(mix);
    CoTaskMemFree(mix);
    return true;
}

static bool EnumerateEndpoints(State& g, std::vector<EndpointInfo>& out)
{
    out.clear();
    if (g.fakeMode) {
        std::lock_guard<std::mutex> lk(g.m);
        for (const auto& f : g.fakeEps) {
            EndpointInfo e;
            e.id = f.id;
            e.containerId = f.containerId;
            e.active = f.active;
            e.fmt = f.fmt;
            out.push_back(std::move(e));
        }
        return true;
    }

    ComPtr<IMMDeviceEnumerator> enumerator;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
                                IID_PPV_ARGS(enumerator.GetAddressOf())))) {
        return false;
    }
    ComPtr<IMMDeviceCollection> collection;
    if (FAILED(enumerator->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, collection.GetAddressOf()))) {
        return false;
    }
    UINT count = 0;
    if (FAILED(collection->GetCount(&count))) return false;

    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> device;
        if (FAILED(collection->Item(i, device.GetAddressOf()))) continue;
        DWORD state = 0;
        if (FAILED(device->GetState(&state)) || state != DEVICE_STATE_ACTIVE) continue;
        LPWSTR id = nullptr;
        if (FAILED(device->GetId(&id)) || !id) {
            if (id) CoTaskMemFree(id);
            continue;
        }
        EndpointInfo ep;
        ep.id = id;
        CoTaskMemFree(id);
        ep.active = true;

        bool gotGuid = false;
        ComPtr<IPropertyStore> store;
        if (SUCCEEDED(device->OpenPropertyStore(STGM_READ, store.GetAddressOf()))) {
            PROPVARIANT pv;
            PropVariantInit(&pv);
            if (SUCCEEDED(store->GetValue(kPkeyContainerId, &pv))) {
                if (pv.vt == VT_CLSID && pv.puuid) {
                    ep.containerId = *pv.puuid;
                    gotGuid = true;
                } else if (pv.vt == VT_BLOB && pv.blob.pBlobData && pv.blob.cbSize == sizeof(GUID)) {
                    memcpy(&ep.containerId, pv.blob.pBlobData, sizeof(GUID));
                    gotGuid = true;
                } else if (pv.vt == VT_LPWSTR && pv.pwszVal &&
                           SUCCEEDED(IIDFromString(pv.pwszVal, &ep.containerId))) {
                    gotGuid = true;
                }
                PropVariantClear(&pv);
            }
        }
        if (!gotGuid) continue;
        FormatInfo fmt;
        QueryEndpointFormat(device.Get(), fmt);   // failure leaves formatTag==0 -> rejected if matched
        ep.fmt = fmt;
        ep.device = device;
        out.push_back(std::move(ep));
    }
    return true;
}

static const EndpointInfo* SelectEndpoint(const GUID& containerId, const std::vector<EndpointInfo>& eps,
                                          const char*& reason)
{
    const EndpointInfo* good = nullptr;
    int goodCount = 0;
    bool matched = false;
    bool unreadable = false;
    for (const auto& ep : eps) {
        if (!ep.active || !IsEqualGUID(ep.containerId, containerId)) continue;
        matched = true;
        if (ep.fmt.formatTag == 0 || ep.fmt.channels == 0) {
            unreadable = true;
            continue;
        }
        if (!FormatAccepted(ep.fmt)) continue;
        good = &ep;
        ++goodCount;
    }
    if (!matched) { reason = "no active render endpoint with matching ContainerId"; return nullptr; }
    if (unreadable) { reason = "matching endpoint format unreadable"; return nullptr; }
    if (goodCount == 0) { reason = "endpoint is not 4ch/48kHz PCM16/32 or float32"; return nullptr; }
    if (goodCount > 1) { reason = "multiple qualifying endpoints share ContainerId"; return nullptr; }
    return good;
}

static bool OpenWasapiSink(Sink& sink, IMMDevice* device, const FormatInfo& expected, const char*& reason)
{
    ComPtr<IAudioClient> client;
    if (!device || FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                                           reinterpret_cast<void**>(client.GetAddressOf())))) {
        reason = "IAudioClient Activate failed";
        return false;
    }
    WAVEFORMATEX* mix = nullptr;
    if (FAILED(client->GetMixFormat(&mix)) || !mix) {
        if (mix) CoTaskMemFree(mix);
        reason = "GetMixFormat failed";
        return false;
    }
    FormatInfo f = ParseWaveFormat(mix);
    if (!SameFormat(f, expected)) {
        CoTaskMemFree(mix);
        reason = "mix format changed or unsupported";
        return false;
    }
    // Shared 50 ms buffer, no persistence; never take an exclusive lock on the endpoint.
    HRESULT hr = client->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_NOPERSIST,
                                    500000, 0, mix, nullptr);
    CoTaskMemFree(mix);
    if (FAILED(hr)) {
        reason = "IAudioClient Initialize failed";
        return false;
    }
    ComPtr<IAudioRenderClient> render;
    if (FAILED(client->GetService(IID_PPV_ARGS(render.GetAddressOf()))) || !render) {
        reason = "IAudioRenderClient unavailable";
        return false;
    }
    UINT32 bufferFrames = 0;
    if (FAILED(client->GetBufferSize(&bufferFrames)) || bufferFrames == 0) {
        reason = "GetBufferSize failed";
        return false;
    }
    sink = Sink{};
    sink.client = client;
    sink.render = render;
    sink.fmt = f;
    sink.bufferFrames = bufferFrames;
    sink.open = true;
    sink.fake = false;
    return true;
}

static bool OpenSink(State& g, Sink& sink, const EndpointInfo& ep, int slot, const char*& reason)
{
    sink = Sink{};
    if (g.fakeMode) {
        (void)slot;
        sink.fake = true;
        sink.open = true;
        sink.started = false;
        sink.fmt = ep.fmt;
        sink.bufferFrames = 2400;
        sink.endpointId = ep.id;
        return true;
    }
    if (!ep.device) {
        reason = "endpoint device unavailable";
        return false;
    }
    if (!OpenWasapiSink(sink, ep.device.Get(), ep.fmt, reason)) {
        sink = Sink{};
        return false;
    }
    sink.endpointId = ep.id;
    return true;
}

static void SinkReset(Sink& sink)
{
    if (!sink.open) {
        sink.started = false;
        return;
    }
    if (!sink.fake && sink.client) {
        if (sink.started) sink.client->Stop();
        sink.client->Reset();
    }
    sink.started = false;
}

static void SinkClose(Sink& sink)
{
    if (sink.open) SinkReset(sink);
    sink.client.Reset();
    sink.render.Reset();
    sink.open = false;
    sink.started = false;
    sink.fake = false;
    sink.bufferFrames = 0;
    sink.endpointId.clear();
}

static bool StartSink(State& g, Sink& sink, int slot)
{
    if (sink.started) return true;
    if (!sink.open) return false;
    if (!sink.fake) {
        if (!sink.client || FAILED(sink.client->Start())) return false;
    }
    sink.started = true;
    g.cStart[slot].fetch_add(1, std::memory_order_relaxed);
    g.mirrorStarted[slot].store(1, std::memory_order_relaxed);
    g.mirrorPrebuffer[slot].store(0, std::memory_order_relaxed);
    return true;
}

static WriteResult SinkWrite(State& g, Sink& sink, int slot, const int16_t* pcm, unsigned frames)
{
    if (!sink.open) return WriteResult::Failed;
    if (frames == 0) return WriteResult::Ok;
    if (sink.fake) {
        std::lock_guard<std::mutex> lk(g.m);
        FakeEndpoint* ep = nullptr;
        for (auto& f : g.fakeEps) {
            if (_wcsicmp(f.id.c_str(), sink.endpointId.c_str()) == 0) { ep = &f; break; }
        }
        if (!ep || !ep->active) return WriteResult::Failed;
        if (ep->fault & 2u) return WriteResult::Failed;
        if (ep->fault & 1u) return WriteResult::WouldBlock;
        alignas(16) BYTE tmp[kMaxFrames * 4 * 4];
        const unsigned bytes = RenderFourChannel(tmp, pcm, frames, sink.fmt);
        auto& cap = g.fakeCapture[slot];
        cap.insert(cap.end(), tmp, tmp + bytes);
        return WriteResult::Ok;
    }
    if (!sink.client || !sink.render) return WriteResult::Failed;
    UINT32 padding = 0;
    if (FAILED(sink.client->GetCurrentPadding(&padding))) return WriteResult::Failed;
    if (padding > sink.bufferFrames || sink.bufferFrames - padding < frames) return WriteResult::WouldBlock;
    BYTE* dst = nullptr;
    if (FAILED(sink.render->GetBuffer(frames, &dst)) || !dst) return WriteResult::Failed;
    RenderFourChannel(dst, pcm, frames, sink.fmt);
    if (FAILED(sink.render->ReleaseBuffer(frames, 0))) return WriteResult::Failed;
    return WriteResult::Ok;
}

// ------------------------------------------------------------------------------------------------
// Worker state transitions (all called only from the worker thread)
// ------------------------------------------------------------------------------------------------

static void ClearQueueLocked(State& g, int slot)
{
    g.queues[slot].Clear();
    ++g.queueSerial[slot];
}

static void CloseSlot(State& g, WorkerSlot& s, int slot)
{
    if (s.sink.open) {
        SinkClose(s.sink);
        g.cClose[slot].fetch_add(1, std::memory_order_relaxed);
    } else {
        SinkClose(s.sink);
    }
    g.readyMask.fetch_and(~(1u << slot), std::memory_order_relaxed);
    s.prebufferFrames = 0;
    s.tracker.reset();
    s.blockedSinceMs = 0;
    s.blockedUntilMs = 0;
    s.lastFrameMs = 0;
    s.headObserved = false;
    s.headSerial = 0;
    s.phase = Phase::None;
    g.mirrorOpen[slot].store(0, std::memory_order_relaxed);
    g.mirrorStarted[slot].store(0, std::memory_order_relaxed);
    g.mirrorStream[slot].store(0, std::memory_order_relaxed);
    g.mirrorPrebuffer[slot].store(0, std::memory_order_relaxed);
}

// Stop + discard buffered audio, keep the sink open. Does not change the tracker.
static void ResetAudioStream(State& g, WorkerSlot& s, int slot)
{
    if (s.sink.open) SinkReset(s.sink);
    s.prebufferFrames = 0;
    s.blockedSinceMs = 0;
    s.blockedUntilMs = 0;
    g.cReset[slot].fetch_add(1, std::memory_order_relaxed);
    g.mirrorStarted[slot].store(0, std::memory_order_relaxed);
    g.mirrorPrebuffer[slot].store(0, std::memory_order_relaxed);
}

static void FailProbe(State& g, WorkerSlot& s, int slot, const char* reason)
{
    CloseSlot(g, s, slot);
    s.phase = Phase::Backoff;
    s.nextProbeMs = GetTickCount64() + kProbeBackoffMs;
    g.mirrorBackoff[slot].store(1, std::memory_order_relaxed);
    g.cProbeFail[slot].fetch_add(1, std::memory_order_relaxed);
    const std::string r = reason ? reason : "unknown";
    if (s.lastFailReason != r) {
        s.lastFailReason = r;
        SLog("[ds5pcm] slot %d not ready: %s", slot, r.c_str());
    }
}

static void FailOutput(State& g, WorkerSlot& s, int slot, const char* reason)
{
    CloseSlot(g, s, slot);
    {
        std::lock_guard<std::mutex> lk(g.m);
        ClearQueueLocked(g, slot);
    }
    s.phase = Phase::Backoff;
    s.nextProbeMs = GetTickCount64() + kProbeBackoffMs;
    g.mirrorBackoff[slot].store(1, std::memory_order_relaxed);
    SLog("[ds5pcm] slot %d output closed: %s", slot, reason);
}

static void ProbeSlot(State& g, WorkerSlot* ws, int slot, const std::wstring& path)
{
    WorkerSlot& s = ws[slot];
    HidInfo hid;
    const char* reason = nullptr;
    if (!ResolveHid(g, path, hid, reason)) { FailProbe(g, s, slot, reason); return; }
    if (!HidAccepted(hid)) {
        FailProbe(g, s, slot, "HID is not a USB Sony DualSense/Edge (054C:0CE6/0DF2)");
        return;
    }
    for (int j = 0; j < kSlots; ++j) {
        if (j != slot && ws[j].hasPath && ws[j].phase == Phase::Ready &&
            IsEqualGUID(ws[j].containerId, hid.containerId)) {
            FailProbe(g, s, slot, "ContainerId already bound to another slot");
            return;
        }
    }
    std::vector<EndpointInfo> eps;
    if (!EnumerateEndpoints(g, eps)) { FailProbe(g, s, slot, "enumerate render endpoints failed"); return; }
    const EndpointInfo* chosen = SelectEndpoint(hid.containerId, eps, reason);
    if (!chosen) { FailProbe(g, s, slot, reason); return; }
    for (int j = 0; j < kSlots; ++j) {
        if (j != slot && ws[j].phase == Phase::Ready &&
            _wcsicmp(ws[j].endpointId.c_str(), chosen->id.c_str()) == 0) {
            FailProbe(g, s, slot, "endpoint already owned by another slot");
            return;
        }
    }
    Sink sink;
    if (!OpenSink(g, sink, *chosen, slot, reason)) { FailProbe(g, s, slot, reason); return; }

    s.sink = std::move(sink);
    s.fmt = chosen->fmt;
    s.endpointId = chosen->id;
    s.containerId = hid.containerId;
    s.prebufferFrames = 0;
    s.tracker.reset();
    s.blockedSinceMs = 0;
    s.blockedUntilMs = 0;
    s.lastFrameMs = 0;
    s.lastFailReason.clear();
    s.nextValidateMs = GetTickCount64() + kValidateIntervalMs;
    s.phase = Phase::Ready;
    g.mirrorOpen[slot].store(1, std::memory_order_relaxed);
    g.mirrorStarted[slot].store(0, std::memory_order_relaxed);
    g.mirrorStream[slot].store(0, std::memory_order_relaxed);
    g.mirrorPrebuffer[slot].store(0, std::memory_order_relaxed);
    g.mirrorBackoff[slot].store(0, std::memory_order_relaxed);
    g.cOpen[slot].fetch_add(1, std::memory_order_relaxed);

    bool stale = false;
    {
        std::lock_guard<std::mutex> lk(g.m);
        if (g.enabled && g.reqHasPath[slot] && g.reqGen[slot] == s.appliedGen) {
            g.readyMask.fetch_or(1u << slot, std::memory_order_relaxed);
        } else {
            stale = true;
        }
    }
    if (stale) {
        CloseSlot(g, s, slot);
        s.phase = Phase::Unprobed;
        return;
    }
    SLog("[ds5pcm] slot %d READY (4ch/48000, tag=%u bits=%u float=%d, bufferFrames=%u)",
         slot, s.fmt.formatTag, s.fmt.bits, s.fmt.isFloat ? 1 : 0, s.sink.bufferFrames);
}

static void ValidateSlot(State& g, WorkerSlot& s, int slot)
{
    std::vector<EndpointInfo> eps;
    const char* reason = nullptr;
    if (!EnumerateEndpoints(g, eps)) { FailProbe(g, s, slot, "enumerate render endpoints failed"); return; }
    const EndpointInfo* chosen = SelectEndpoint(s.containerId, eps, reason);
    if (!chosen) { FailProbe(g, s, slot, reason); return; }
    if (_wcsicmp(chosen->id.c_str(), s.endpointId.c_str()) != 0) {
        FailProbe(g, s, slot, "matched endpoint changed");
        return;
    }
    if (!SameFormat(chosen->fmt, s.fmt)) {
        FailProbe(g, s, slot, "endpoint format changed");
        return;
    }
    s.nextValidateMs = GetTickCount64() + kValidateIntervalMs;
}

static void PopPacketIfSame(State& g, int slot, uint64_t serial, uint32_t sequence)
{
    std::lock_guard<std::mutex> lk(g.m);
    if (g.queueSerial[slot] != serial || g.queues[slot].count == 0) return;
    if (g.queues[slot].Head().sequence == sequence) g.queues[slot].Pop();
}

static void ProcessNextFrame(State& g, WorkerSlot& s, int slot, uint64_t now)
{
    FramePacket pkt;
    uint64_t serial = 0;
    {
        std::lock_guard<std::mutex> lk(g.m);
        if (!g.enabled || g.reqGen[slot] != s.appliedGen) return;
        if ((g.readyMask.load(std::memory_order_relaxed) & (1u << slot)) == 0) return;
        if (g.queues[slot].count == 0) return;
        pkt = g.queues[slot].Head();
        serial = g.queueSerial[slot];
    }

    if (!s.headObserved || s.headSerial != serial) {
        const Tracker::Act act = s.tracker.Observe(pkt.flags, pkt.sequence);
        g.mirrorStream[slot].store(s.tracker.active ? 1u : 0u, std::memory_order_relaxed);
        if (act == Tracker::Act::Ignore) {
            PopPacketIfSame(g, slot, serial, pkt.sequence);
            s.headObserved = false;
            return;
        }
        if (act == Tracker::Act::End) {
            ResetAudioStream(g, s, slot);
            s.lastFrameMs = 0;
            PopPacketIfSame(g, slot, serial, pkt.sequence);
            s.headObserved = false;
            return;
        }
        if (act == Tracker::Act::ResetAccept) {
            ResetAudioStream(g, s, slot);
            s.lastFrameMs = 0;
        }
        s.headObserved = true;
        s.headSerial = serial;
    }

    const unsigned frames = pkt.frames;
    if (frames == 0) {
        PopPacketIfSame(g, slot, serial, pkt.sequence);
        s.headObserved = false;
        return;
    }
    if (frames > s.sink.bufferFrames) {
        FailOutput(g, s, slot, "packet exceeds endpoint buffer");
        return;
    }

    // Never fill a stopped endpoint to the brim: start before adding a packet that would not fit.
    if (!s.sink.started && s.prebufferFrames > 0 && s.prebufferFrames + frames > s.sink.bufferFrames) {
        if (!StartSink(g, s.sink, slot)) { FailOutput(g, s, slot, "IAudioClient Start failed"); return; }
        s.prebufferFrames = 0;
    }

    WriteResult r = SinkWrite(g, s.sink, slot, pkt.pcm, frames);
    if (r == WriteResult::WouldBlock && !s.sink.started && s.prebufferFrames > 0) {
        if (!StartSink(g, s.sink, slot)) { FailOutput(g, s, slot, "IAudioClient Start failed"); return; }
        s.prebufferFrames = 0;
        r = SinkWrite(g, s.sink, slot, pkt.pcm, frames);
    }
    if (r == WriteResult::WouldBlock) {
        if (s.blockedSinceMs == 0) s.blockedSinceMs = now;
        s.blockedUntilMs = now + kRetryBlockedMs;
        return;   // bounded backpressure: retry later, do not block the worker
    }
    if (r == WriteResult::Failed) {
        FailOutput(g, s, slot, "Write/ReleaseBuffer failed");
        return;
    }

    s.blockedSinceMs = 0;
    s.blockedUntilMs = 0;
    s.lastFrameMs = GetTickCount64();
    if (!s.sink.started) {
        s.prebufferFrames += frames;
        const unsigned threshold = std::min<unsigned>(kPrebufferFrames, s.sink.bufferFrames);
        if (s.prebufferFrames >= threshold) {
            if (!StartSink(g, s.sink, slot)) { FailOutput(g, s, slot, "IAudioClient Start failed"); return; }
            s.prebufferFrames = 0;
        } else {
            g.mirrorPrebuffer[slot].store(s.prebufferFrames, std::memory_order_relaxed);
        }
    }
    PopPacketIfSame(g, slot, serial, pkt.sequence);
    s.headObserved = false;
    s.headSerial = 0;
}

static bool AnyQueuedLocked(const State& g)
{
    for (int i = 0; i < kSlots; ++i) if (g.queues[i].count != 0) return true;
    return false;
}

static void ds5pcmWorkerMain();

static void EnsureWorkerLocked(State& g)
{
    if (!g.enabled || g.workerRunning || g.shuttingDown) return;
    try {
        if (g.worker.joinable()) g.worker.join();
        g.stop = false;
        g.worker = std::thread([] { ds5pcmWorkerMain(); });
        g.workerRunning = true;
    } catch (...) {
        g.workerRunning = false;
    }
}

// ------------------------------------------------------------------------------------------------
// Worker main loop (owns COM apartment, every COM/WASAPI object, all timers)
// ------------------------------------------------------------------------------------------------

static void ds5pcmWorkerMain()
{
    State& g = G();
    bool comInited = false;
    const HRESULT coHr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (SUCCEEDED(coHr)) comInited = true;

    WorkerSlot ws[kSlots];
    uint32_t seenEpoch = 0;

    try {
        for (;;) {
            std::unique_lock<std::mutex> lk(g.m);
            g.workerBusy = false;
            if (g.stop) break;
            if (!g.wake && !g.forceProbe && !AnyQueuedLocked(g)) {
                g.cv.wait_for(lk, std::chrono::milliseconds(10));
            }
            if (g.stop) break;
            g.wake = false;
            const bool force = g.forceProbe;
            g.forceProbe = false;
            const bool enabled = g.enabled;
            const uint32_t epoch = g.epoch;
            struct ReqSnap { bool hasPath; uint64_t gen; std::wstring path; } req[kSlots];
            for (int i = 0; i < kSlots; ++i) {
                req[i].hasPath = g.reqHasPath[i];
                req[i].gen = g.reqGen[i];
                req[i].path = g.reqPath[i];
            }
            g.workerBusy = true;
            lk.unlock();

            if (!enabled) {
                for (int i = 0; i < kSlots; ++i) {
                    CloseSlot(g, ws[i], i);
                    ws[i].appliedGen = 0;
                    ws[i].appliedPath.clear();
                    ws[i].hasPath = false;
                    ws[i].lastFailReason.clear();
                    ws[i].headObserved = false;
                    ws[i].headSerial = 0;
                    g.mirrorBackoff[i].store(0, std::memory_order_relaxed);
                }
                g.readyMask.store(0, std::memory_order_relaxed);
                seenEpoch = epoch;
                continue;
            }

            if (epoch != seenEpoch) {
                for (int i = 0; i < kSlots; ++i) {
                    if (ws[i].sink.open) ResetAudioStream(g, ws[i], i);
                    ws[i].tracker.reset();
                    ws[i].lastFrameMs = 0;
                    ws[i].blockedSinceMs = 0;
                    ws[i].blockedUntilMs = 0;
                    ws[i].headObserved = false;
                    ws[i].headSerial = 0;
                    g.mirrorStream[i].store(0, std::memory_order_relaxed);
                }
                seenEpoch = epoch;
            }

            for (int i = 0; i < kSlots; ++i) {
                WorkerSlot& s = ws[i];
                const bool pathChanged = req[i].hasPath &&
                    (!s.hasPath || _wcsicmp(s.appliedPath.c_str(), req[i].path.c_str()) != 0);
                if (s.appliedGen != req[i].gen || s.hasPath != req[i].hasPath || pathChanged) {
                    CloseSlot(g, s, i);
                    s.appliedGen = req[i].gen;
                    s.appliedPath = req[i].path;
                    s.hasPath = req[i].hasPath;
                    s.phase = s.hasPath ? Phase::Unprobed : Phase::None;
                    s.nextProbeMs = 0;
                    s.nextValidateMs = 0;
                    s.lastFailReason.clear();
                    g.mirrorBackoff[i].store(0, std::memory_order_relaxed);
                }
            }

            uint64_t now = GetTickCount64();
            bool anyBackpressured = false;
            for (int i = 0; i < kSlots; ++i) {
                WorkerSlot& s = ws[i];
                if (!s.hasPath) continue;
                if (force) {
                    s.nextProbeMs = 0;
                    s.nextValidateMs = 0;
                }
                if ((s.phase == Phase::Unprobed || s.phase == Phase::Backoff) && now >= s.nextProbeMs) {
                    ProbeSlot(g, ws, i, req[i].path);
                    now = GetTickCount64();
                }
                if (s.phase != Phase::Ready) continue;

                if (now >= s.nextValidateMs) {
                    ValidateSlot(g, s, i);
                    now = GetTickCount64();
                    if (s.phase != Phase::Ready) continue;
                }

                if (s.sink.open && s.lastFrameMs != 0 && (s.sink.started || s.prebufferFrames > 0) &&
                    now - s.lastFrameMs > kIdleTimeoutMs) {
                    ResetAudioStream(g, s, i);
                    s.tracker.reset();
                    s.lastFrameMs = 0;
                    g.mirrorStream[i].store(0, std::memory_order_relaxed);
                    g.cIdleReset[i].fetch_add(1, std::memory_order_relaxed);
                    continue;
                }

                if (s.blockedSinceMs != 0 && now - s.blockedSinceMs >= kWriteTimeoutMs) {
                    g.cWriteTimeout[i].fetch_add(1, std::memory_order_relaxed);
                    FailOutput(g, s, i, "endpoint stopped draining (write timeout)");
                    continue;
                }

                if (s.blockedSinceMs == 0 || now >= s.blockedUntilMs) {
                    ProcessNextFrame(g, s, i, now);
                }
                if (s.blockedSinceMs != 0 && s.blockedUntilMs > GetTickCount64()) {
                    anyBackpressured = true;
                }
            }
            // A full endpoint buffer is retried shortly, without a busy loop and without holding locks.
            if (anyBackpressured) {
                std::this_thread::sleep_for(std::chrono::milliseconds(kRetryBlockedMs));
            }
        }
    } catch (...) {
        // Never let an exception escape a native thread (would terminate the process).
    }

    for (int i = 0; i < kSlots; ++i) CloseSlot(g, ws[i], i);
    g.readyMask.store(0, std::memory_order_relaxed);
    if (comInited) CoUninitialize();

    {
        std::lock_guard<std::mutex> lk(g.m);
        g.workerRunning = false;
        g.workerBusy = false;
        g.cv.notify_all();
    }
}

// ------------------------------------------------------------------------------------------------
// Request implementations
// ------------------------------------------------------------------------------------------------

static void ds5pcmShutdownImpl()
{
    State& g = G();
    std::thread toJoin;
    {
        std::unique_lock<std::mutex> lk(g.m);
        g.enabled = false;
        g.stop = true;
        g.wake = true;
        g.forceProbe = false;
        g.shuttingDown = true;
        g.cv.notify_all();
        if (g.worker.joinable()) toJoin = std::move(g.worker);
        g.workerRunning = false;
        g.readyMask.store(0, std::memory_order_relaxed);
        g.hostNegotiated.store(false, std::memory_order_relaxed);
        ++g.epoch;
        for (int i = 0; i < kSlots; ++i) {
            ++g.reqGen[i];
            g.reqHasPath[i] = false;
            g.reqPath[i].clear();
            ClearQueueLocked(g, i);
            g.mirrorBackoff[i].store(0, std::memory_order_relaxed);
        }
    }
    if (toJoin.joinable()) toJoin.join();
    {
        std::lock_guard<std::mutex> lk(g.m);
        g.stop = false;
        g.shuttingDown = false;
        g.workerBusy = false;
        if (g.enabled) EnsureWorkerLocked(g);
        g.cv.notify_all();
    }
}

static void SetSlotImpl(int slot, const wchar_t* hidPath)
{
    if (slot < 0 || slot >= kSlots) return;
    std::wstring newPath;
    bool hasNew = false;
    if (hidPath && hidPath[0] != L'\0') {
        newPath.assign(hidPath, wcsnlen(hidPath, 4096));
        hasNew = !newPath.empty();
    }
    State& g = G();
    std::lock_guard<std::mutex> lk(g.m);
    if (hasNew == g.reqHasPath[slot] &&
        (!hasNew || _wcsicmp(newPath.c_str(), g.reqPath[slot].c_str()) == 0)) {
        return;
    }
    g.reqPath[slot] = hasNew ? newPath : std::wstring();
    g.reqHasPath[slot] = hasNew;
    ++g.reqGen[slot];
    if (g.reqGen[slot] == 0) g.reqGen[slot] = 1;
    g.readyMask.fetch_and(~(1u << slot), std::memory_order_relaxed);
    ClearQueueLocked(g, slot);
    g.mirrorBackoff[slot].store(0, std::memory_order_relaxed);
    g.wake = true;
    if (g.enabled) EnsureWorkerLocked(g);
    g.cv.notify_all();
}

static void SetEnabledImpl(int enabled)
{
    State& g = G();
    const bool on = enabled != 0;
    std::lock_guard<std::mutex> lk(g.m);
    if (on == g.enabled) {
        if (on) EnsureWorkerLocked(g);
        return;
    }
    g.enabled = on;
    ++g.epoch;
    g.readyMask.store(0, std::memory_order_relaxed);
    for (int i = 0; i < kSlots; ++i) ClearQueueLocked(g, i);
    if (on) g.stop = false;
    g.wake = true;
    if (on) EnsureWorkerLocked(g);
    g.cv.notify_all();
}

static void SessionResetImpl()
{
    State& g = G();
    std::lock_guard<std::mutex> lk(g.m);
    g.hostNegotiated.store(false, std::memory_order_relaxed);
    ++g.epoch;
    for (int i = 0; i < kSlots; ++i) ClearQueueLocked(g, i);
    g.wake = true;
    if (g.enabled) EnsureWorkerLocked(g);
    g.cv.notify_all();
}

static void SubmitFrameImpl(unsigned flags, unsigned controllerNumber, unsigned sequenceNumber,
                            unsigned long long presentationTimeUs, const void* pcmData,
                            unsigned pcmDataLength, unsigned frameCount, unsigned sampleRate,
                            unsigned channelCount, unsigned bitsPerSample)
{
    (void)presentationTimeUs;
    try {
        if (controllerNumber >= static_cast<unsigned>(kSlots)) return;
        State& g = G();
        const int slot = static_cast<int>(controllerNumber);
        {
            std::lock_guard<std::mutex> lk(g.m);
            if (!g.enabled || !g.hostNegotiated.load(std::memory_order_relaxed) ||
                (g.readyMask.load(std::memory_order_relaxed) & (1u << slot)) == 0) {
                g.cInvalid[slot].fetch_add(1, std::memory_order_relaxed);
                return;
            }
            const bool knownFlags = (flags & ~0x07u) == 0;
            // STREAM_END may legally carry zero frames; all non-empty frames are stereo s16 at 48 kHz.
            const bool emptyOk = frameCount == 0 && pcmDataLength == 0;
            const bool dataOk = frameCount > 0 && frameCount <= kMaxFrames &&
                pcmDataLength == frameCount * 4 && pcmData != nullptr;
            const bool valid = knownFlags && sampleRate == 48000 && channelCount == 2 &&
                bitsPerSample == 16 && (emptyOk || dataOk);
            if (!valid) {
                g.cInvalid[slot].fetch_add(1, std::memory_order_relaxed);
                return;
            }
            PacketQueue& q = g.queues[slot];
            if (q.count >= kQueueCapacity) {
                g.cDropped[slot].fetch_add(1, std::memory_order_relaxed);
                return;   // drop the newest packet; never block the MLC receive thread
            }
            FramePacket& pkt = q.items[(q.head + q.count) % kQueueCapacity];
            pkt.sequence = sequenceNumber;
            pkt.flags = static_cast<uint8_t>(flags);
            pkt.frames = static_cast<uint16_t>(frameCount);
            if (pcmDataLength != 0) memcpy(pkt.pcm, pcmData, pcmDataLength);
            ++q.count;
        }
        g.cv.notify_one();
    } catch (...) {
    }
}

} // namespace ds5pcm

// ------------------------------------------------------------------------------------------------
// Exported C ABI (mlrender.dll)
// ------------------------------------------------------------------------------------------------

extern "C" __declspec(dllexport) void DS5PCM_SetSlot(int slot, const wchar_t* hidPath)
{
    try { ds5pcm::SetSlotImpl(slot, hidPath); } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_SetEnabled(int enabled)
{
    try { ds5pcm::SetEnabledImpl(enabled); } catch (...) {}
}

extern "C" __declspec(dllexport) unsigned int DS5PCM_GetReadyMask(void)
{
    return ds5pcm::G().readyMask.load(std::memory_order_relaxed) & ds5pcm::kReadyBits;
}

extern "C" __declspec(dllexport) unsigned int DS5PCM_GetAdvertiseMask(void)
{
    ds5pcm::State& g = ds5pcm::G();
    if (!g.hostNegotiated.load(std::memory_order_relaxed)) return 0;
    return g.readyMask.load(std::memory_order_relaxed) & ds5pcm::kReadyBits;
}

extern "C" __declspec(dllexport) unsigned int DS5PCM_GetStatus(int slot)
{
    try {
        if (slot < 0 || slot >= ds5pcm::kSlots) return 0;
        ds5pcm::State& g = ds5pcm::G();
        unsigned int bits = 0;
        {
            std::lock_guard<std::mutex> lk(g.m);
            if (g.enabled) bits |= 0x80u;
            if (g.reqHasPath[slot]) bits |= 0x01u;
            if (g.mirrorBackoff[slot].load(std::memory_order_relaxed)) bits |= 0x20u;
        }
        if (g.readyMask.load(std::memory_order_relaxed) & (1u << slot)) bits |= 0x02u;
        if (g.mirrorOpen[slot].load(std::memory_order_relaxed)) bits |= 0x04u;
        if (g.mirrorStarted[slot].load(std::memory_order_relaxed)) bits |= 0x08u;
        if (g.mirrorStream[slot].load(std::memory_order_relaxed)) bits |= 0x10u;
        if (g.hostNegotiated.load(std::memory_order_relaxed)) bits |= 0x40u;
        return bits;
    } catch (...) { return 0; }
}

extern "C" __declspec(dllexport) void DS5PCM_SessionStart(void)
{
    try { ds5pcm::SessionResetImpl(); } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_SessionStop(void)
{
    try { ds5pcm::SessionResetImpl(); } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_SetHostCapable(int capable)
{
    try { ds5pcm::G().hostNegotiated.store(capable != 0, std::memory_order_relaxed); } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_Shutdown(void)
{
    try { ds5pcm::ds5pcmShutdownImpl(); } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_SubmitFrame(
    unsigned int flags, unsigned int controllerNumber, unsigned int sequenceNumber,
    unsigned long long presentationTimeUs, const void* pcmData, unsigned int pcmDataLength,
    unsigned int frameCount, unsigned int sampleRate, unsigned int channelCount, unsigned int bitsPerSample)
{
    ds5pcm::SubmitFrameImpl(flags, controllerNumber, sequenceNumber, presentationTimeUs, pcmData,
                            pcmDataLength, frameCount, sampleRate, channelCount, bitsPerSample);
}

extern "C" __declspec(dllexport) void DS5PCM_OnMlcPcmFrame(const void* frame)
{
    try {
        if (!frame) return;
        const auto* f = static_cast<const LI_DS5_HAPTICS_PCM_FRAME*>(frame);
        ds5pcm::SubmitFrameImpl(f->flags, f->controllerNumber, f->sequenceNumber, f->presentationTimeUs,
                                f->pcmData, f->pcmDataLength, f->frameCount, f->sampleRate,
                                f->channelCount, f->bitsPerSample);
    } catch (...) {}
}

// ------------------------------------------------------------------------------------------------
// Offline test hooks (fixed in the DLL; production C# bridge does not call these)
// ------------------------------------------------------------------------------------------------

struct DS5PCM_TestStatus {
    unsigned int size;
    unsigned int ready;
    unsigned int hasPath;
    unsigned int open;
    unsigned int started;
    unsigned int streamActive;
    unsigned int backoff;
    unsigned int queuedPackets;
    unsigned int queuedFrames;
    unsigned int prebufferFrames;
    unsigned int droppedPackets;
    unsigned int invalidFrames;
    unsigned int writeTimeouts;
    unsigned int idleResets;
    unsigned int openCount;
    unsigned int closeCount;
    unsigned int startCount;
    unsigned int resetCount;
    unsigned int probeFailures;
};

namespace ds5pcm {

static void HardResetForTest(bool newFakeMode, bool setMode)
{
    State& g = G();
    ds5pcmShutdownImpl();
    std::lock_guard<std::mutex> lk(g.m);
    if (setMode) g.fakeMode = newFakeMode;
    g.fakeHids.clear();
    g.fakeEps.clear();
    for (int i = 0; i < kSlots; ++i) {
        g.fakeCapture[i].clear();
        g.reqPath[i].clear();
        g.reqHasPath[i] = false;
        g.reqGen[i] = 0;
        g.queues[i].Clear();
        g.mirrorOpen[i].store(0);
        g.mirrorStarted[i].store(0);
        g.mirrorStream[i].store(0);
        g.mirrorBackoff[i].store(0);
        g.mirrorPrebuffer[i].store(0);
        g.cOpen[i].store(0);
        g.cClose[i].store(0);
        g.cStart[i].store(0);
        g.cReset[i].store(0);
        g.cWriteTimeout[i].store(0);
        g.cIdleReset[i].store(0);
        g.cProbeFail[i].store(0);
        g.cDropped[i].store(0);
        g.cInvalid[i].store(0);
    }
    g.readyMask.store(0);
    g.hostNegotiated.store(false);
    g.forceProbe = false;
    g.wake = false;
    g.epoch = 0;
}

static FakeEndpoint* FindFakeEndpointLocked(State& g, const wchar_t* id)
{
    if (!id) return nullptr;
    for (auto& ep : g.fakeEps) {
        if (_wcsicmp(ep.id.c_str(), id) == 0) return &ep;
    }
    return nullptr;
}

} // namespace ds5pcm

extern "C" __declspec(dllexport) void DS5PCM_Test_SetFakeMode(int enabled)
{
    try { ds5pcm::HardResetForTest(enabled != 0, true); } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_Test_Reset(void)
{
    try { ds5pcm::HardResetForTest(false, false); } catch (...) {}
}

extern "C" __declspec(dllexport) int DS5PCM_Test_AddHid(
    const wchar_t* path, const unsigned char* containerId16, unsigned int vendorId,
    unsigned int productId, int isUsb)
{
    try {
        if (!path || !containerId16 || !path[0]) return 0;
        ds5pcm::FakeHid h;
        h.path.assign(path, wcsnlen(path, 4096));
        if (h.path.empty()) return 0;
        memcpy(&h.containerId, containerId16, sizeof(GUID));
        h.vendor = vendorId;
        h.product = productId;
        h.usb = isUsb != 0;
        ds5pcm::State& g = ds5pcm::G();
        std::lock_guard<std::mutex> lk(g.m);
        for (auto& old : g.fakeHids) {
            if (_wcsicmp(old.path.c_str(), h.path.c_str()) == 0) { old = h; return 1; }
        }
        g.fakeHids.push_back(std::move(h));
        return 1;
    } catch (...) { return 0; }
}

extern "C" __declspec(dllexport) int DS5PCM_Test_AddEndpoint(
    const wchar_t* id, const unsigned char* containerId16, int active, int formatTag,
    int channels, int sampleRate, int bits, int isFloat)
{
    try {
        if (!id || !containerId16 || !id[0]) return 0;
        ds5pcm::FakeEndpoint ep;
        ep.id.assign(id, wcsnlen(id, 4096));
        if (ep.id.empty()) return 0;
        memcpy(&ep.containerId, containerId16, sizeof(GUID));
        ep.active = active != 0;
        ep.fmt.formatTag = static_cast<uint32_t>(formatTag);
        ep.fmt.channels = static_cast<uint32_t>(channels);
        ep.fmt.sampleRate = static_cast<uint32_t>(sampleRate);
        ep.fmt.bits = static_cast<uint32_t>(bits);
        ep.fmt.isFloat = isFloat != 0;
        ds5pcm::State& g = ds5pcm::G();
        std::lock_guard<std::mutex> lk(g.m);
        g.fakeEps.push_back(std::move(ep));
        return 1;
    } catch (...) { return 0; }
}

extern "C" __declspec(dllexport) void DS5PCM_Test_SetEndpointActive(const wchar_t* id, int active)
{
    try {
        ds5pcm::State& g = ds5pcm::G();
        std::lock_guard<std::mutex> lk(g.m);
        for (auto& ep : g.fakeEps) {
            if (id && _wcsicmp(ep.id.c_str(), id) == 0) ep.active = active != 0;
        }
    } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_Test_SetSinkFault(const wchar_t* id, int fault)
{
    try {
        ds5pcm::State& g = ds5pcm::G();
        std::lock_guard<std::mutex> lk(g.m);
        auto* ep = ds5pcm::FindFakeEndpointLocked(g, id);
        if (ep) ep->fault = static_cast<uint32_t>(fault) & 3u;
    } catch (...) {}
}

extern "C" __declspec(dllexport) void DS5PCM_Test_ForceProbe(void)
{
    try {
        ds5pcm::State& g = ds5pcm::G();
        std::lock_guard<std::mutex> lk(g.m);
        g.forceProbe = true;
        g.wake = true;
        if (g.enabled) ds5pcm::EnsureWorkerLocked(g);
        g.cv.notify_all();
    } catch (...) {}
}

extern "C" __declspec(dllexport) int DS5PCM_Test_Flush(int timeoutMs)
{
    try {
        ds5pcm::State& g = ds5pcm::G();
        if (timeoutMs < 0) timeoutMs = 0;
        const uint64_t deadline = GetTickCount64() + static_cast<uint64_t>(timeoutMs);
        std::unique_lock<std::mutex> lk(g.m);
        for (;;) {
            const bool idle = !g.workerBusy && !g.wake && !g.forceProbe && !ds5pcm::AnyQueuedLocked(g);
            if (idle) return 1;
            if (GetTickCount64() >= deadline) return 0;
            g.cv.wait_for(lk, std::chrono::milliseconds(1));
        }
    } catch (...) { return 0; }
}

extern "C" __declspec(dllexport) int DS5PCM_Test_TakeOutput(int slot, void* outBuf, int outCapBytes)
{
    try {
        if (slot < 0 || slot >= ds5pcm::kSlots || outCapBytes < 0 || (!outBuf && outCapBytes > 0)) return -1;
        ds5pcm::State& g = ds5pcm::G();
        std::lock_guard<std::mutex> lk(g.m);
        auto& v = g.fakeCapture[slot];
        const size_t n = std::min<size_t>(v.size(), static_cast<size_t>(outCapBytes));
        if (n > 0 && outBuf) {
            memcpy(outBuf, v.data(), n);
            v.erase(v.begin(), v.begin() + static_cast<std::ptrdiff_t>(n));
        }
        return static_cast<int>(n);
    } catch (...) { return -1; }
}

extern "C" __declspec(dllexport) int DS5PCM_Test_GetStatus(int slot, void* outStatus, int size)
{
    try {
        if (slot < 0 || slot >= ds5pcm::kSlots || !outStatus ||
            size != static_cast<int>(sizeof(DS5PCM_TestStatus))) return 0;
        ds5pcm::State& g = ds5pcm::G();
        DS5PCM_TestStatus st{};
        st.size = static_cast<unsigned>(sizeof(DS5PCM_TestStatus));
        {
            std::lock_guard<std::mutex> lk(g.m);
            st.hasPath = g.reqHasPath[slot] ? 1u : 0u;
            st.queuedPackets = g.queues[slot].count;
            uint32_t frames = 0;
            for (uint32_t i = 0; i < g.queues[slot].count; ++i) {
                frames += g.queues[slot].items[(g.queues[slot].head + i) % ds5pcm::kQueueCapacity].frames;
            }
            st.queuedFrames = frames;
        }
        st.ready = (g.readyMask.load(std::memory_order_relaxed) >> slot) & 1u;
        st.open = g.mirrorOpen[slot].load(std::memory_order_relaxed);
        st.started = g.mirrorStarted[slot].load(std::memory_order_relaxed);
        st.streamActive = g.mirrorStream[slot].load(std::memory_order_relaxed);
        st.backoff = g.mirrorBackoff[slot].load(std::memory_order_relaxed);
        st.prebufferFrames = g.mirrorPrebuffer[slot].load(std::memory_order_relaxed);
        st.droppedPackets = g.cDropped[slot].load(std::memory_order_relaxed);
        st.invalidFrames = g.cInvalid[slot].load(std::memory_order_relaxed);
        st.writeTimeouts = g.cWriteTimeout[slot].load(std::memory_order_relaxed);
        st.idleResets = g.cIdleReset[slot].load(std::memory_order_relaxed);
        st.openCount = g.cOpen[slot].load(std::memory_order_relaxed);
        st.closeCount = g.cClose[slot].load(std::memory_order_relaxed);
        st.startCount = g.cStart[slot].load(std::memory_order_relaxed);
        st.resetCount = g.cReset[slot].load(std::memory_order_relaxed);
        st.probeFailures = g.cProbeFail[slot].load(std::memory_order_relaxed);
        memcpy(outStatus, &st, sizeof(st));
        return 1;
    } catch (...) { return 0; }
}

// ------------------------------------------------------------------------------------------------
// Static hooks for mlsession.cpp (forward-declared there; defined here because the .inl is
// included at the bottom of that file).
// ------------------------------------------------------------------------------------------------

// Only advertise / register the MLC PCM callback when at least one real USB endpoint is confirmed.
static bool Ds5PcmShouldEnable(void)
{
    return (DS5PCM_GetReadyMask() & 0xFu) != 0;
}

static void Ds5PcmOnSessionStart(void) { DS5PCM_SessionStart(); }
static void Ds5PcmOnSessionStop(void) { DS5PCM_SessionStop(); }

static void Ds5PcmSetHostCapable(bool capable)
{
    DS5PCM_SetHostCapable(capable ? 1 : 0);
}

static void Ds5PcmOnMlcPcmFrame(const LI_DS5_HAPTICS_PCM_FRAME* frame)
{
    DS5PCM_OnMlcPcmFrame(static_cast<const void*>(frame));
}
