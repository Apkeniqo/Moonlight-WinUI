// mlrender.cpp —— WinUI 3 视频面 + 网络包接口
//
// 第三版：不再"从文件读一帧画一帧"，而是模拟 moonlight-common-c 的解码回调：
//   · ML_PushPacket(data, len)  —— 外部（将来的 session 回调）把访问单元推进来
//   · ML_StartFile(path, fps)   —— 演示用：起一个线程按 60fps 把测试流当"网络包"推进来
//   · ML_Frame()                —— UI 线程每 tick 调一次：取包 → 解码 → 上屏
//
// 这样"喂数据"和"渲染"是解耦的，和真实串流的结构一致（网络线程 push，UI 线程画）。

#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <dxgi1_6.h>
#include <d3d11_3.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <dbghelp.h>

#include "logpath.h"
#include "frameclock.h"

#pragma comment(lib, "dbghelp.lib")

#include <cstdio>
#include <cstdint>
#include <cstdarg>
#include <cstring>
#include <vector>
#include <deque>
#include <mutex>
#include <thread>
#include <atomic>
#include <string>
#include <algorithm>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/imgutils.h>
#include <libavutil/error.h>
#include <libswscale/swscale.h>
}

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d3dcompiler.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "dwmapi.lib")

extern "C" {
int  HudInit(void* d3dDevice);
void HudSetOwner(void* videoHwnd);
void HudSetVisible(int visible);
void HudSetText(const wchar_t* text, float opacity, float x, float y);
void HudSetGear(int x, int y, int visible);
int  HudTakeGearClick(void);
int  HudHitGear(int x, int y);
void HudGetGear(int* x, int* y);
void HudSetGearVisible(int visible);
void HudSetGear(int x, int y, int visible);
void HudDraw(void* swapChain, int width, int height);
}

namespace {

const char* kShader = R"(
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 p = float2((id << 1) & 2, id & 2);
    o.uv = p;
    o.pos = float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

Texture2D<float>  texY  : register(t0);
Texture2D<float2> texUV : register(t1);
SamplerState      samp  : register(s0);
// b0: x=swapUV, y=hdrFormat, z=sampleKind(0=normalized8,1=P010,2=Pyro normalized), w=flags(bit0=fullRange,bit1=matrix2020)
cbuffer SwapCB : register(b0) { float4 b0; };

float3 decodeYuv(float yRaw, float uRaw, float vRaw)
{
    const bool full = ((uint)b0.w & 1u) != 0;
    const bool bt2020 = ((uint)b0.w & 2u) != 0;
    const int kind = (int)b0.z;
    float y, cb, cr;
    if (kind == 1)
    {
        // P010 复用 R16_UNORM 视图：10-bit 码值放在高 10 位。
        const float scale = 65535.0 / 64.0;
        float Y = yRaw * scale, U = uRaw * scale, V = vRaw * scale;
        if (full) { y = Y / 1023.0; cb = (U - 512.0) / 1023.0; cr = (V - 512.0) / 1023.0; }
        else { y = (Y - 64.0) / 876.0; cb = (U - 512.0) / 896.0; cr = (V - 512.0) / 896.0; }
    }
    else if (kind == 2)
    {
        // PyroWave R16_UNORM：解码器输出已是归一化分量，不按 P010 左对齐码值换算。
        if (full) { y = yRaw; cb = uRaw - 512.0 / 1023.0; cr = vRaw - 512.0 / 1023.0; }
        else { y = (yRaw - 64.0 / 1023.0) * (1023.0 / 876.0); cb = (uRaw - 512.0 / 1023.0) * (1023.0 / 896.0); cr = (vRaw - 512.0 / 1023.0) * (1023.0 / 896.0); }
    }
    else
    {
        if (full) { y = yRaw; cb = uRaw - 0.5; cr = vRaw - 0.5; }
        else { y = (yRaw - 16.0 / 255.0) * (255.0 / 219.0); cb = (uRaw - 128.0 / 255.0) * (255.0 / 224.0); cr = (vRaw - 128.0 / 255.0) * (255.0 / 224.0); }
    }
    return bt2020 ? float3(y + 1.4746 * cr, y - 0.164553 * cb - 0.571353 * cr, y + 1.8814 * cb)
                  : float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb);
}

float4 PS(VSOut i) : SV_Target
{
    float yRaw = texY.Sample(samp, i.uv).r;
    float2 c = texUV.Sample(samp, i.uv).rg;
    float uRaw = (b0.x > 0.5) ? c.g : c.r;
    float vRaw = (b0.x > 0.5) ? c.r : c.g;
    return float4(saturate(decodeYuv(yRaw, uRaw, vRaw)), 1.0);
}
)";

const char* kShaderHdr = R"(
// HDR 专用：源是 HDR10（PQ 传输、BT.2020 原色），YUV→RGB 后仍在 PQ 域，
// 直接送 10-bit HDR 交换链，不做额外 EOTF/OETF。
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 p = float2((id << 1) & 2, id & 2);
    o.uv = p;
    o.pos = float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

Texture2D<float>  texY  : register(t0);
Texture2D<float2> texUV : register(t1);
SamplerState      samp  : register(s0);
// b0: x=swapUV, y=hdrFormat, z=sampleKind, w=flags（bit0=fullRange, bit1=matrix2020）
cbuffer SwapCB : register(b0) { float4 b0; };

// SMPTE ST 2084 PQ OETF：输入是"显示参考线性亮度"（0..1 = 0..10000 nits）
float3 linearToPq(float3 lin)
{
    const float m1 = 0.1593017578125;
    const float m2 = 78.84375;
    const float c1 = 0.8359375;
    const float c2 = 18.8515625;
    const float c3 = 18.6875;
    float3 p = pow(max(lin, 0.0), m1);
    return pow((c1 + c2 * p) / (1.0 + c3 * p), m2);
}

float3 decodeYuv(float yRaw, float uRaw, float vRaw)
{
    const bool full = ((uint)b0.w & 1u) != 0;
    const bool bt2020 = true; // HDR10/HLG 均以 BT.2020 原色输出
    const int kind = (int)b0.z;
    float y, cb, cr;
    if (kind == 1)
    {
        const float scale = 65535.0 / 64.0;
        float Y = yRaw * scale, U = uRaw * scale, V = vRaw * scale;
        if (full) { y = Y / 1023.0; cb = (U - 512.0) / 1023.0; cr = (V - 512.0) / 1023.0; }
        else { y = (Y - 64.0) / 876.0; cb = (U - 512.0) / 896.0; cr = (V - 512.0) / 896.0; }
    }
    else if (kind == 2)
    {
        if (full) { y = yRaw; cb = uRaw - 512.0 / 1023.0; cr = vRaw - 512.0 / 1023.0; }
        else { y = (yRaw - 64.0 / 1023.0) * (1023.0 / 876.0); cb = (uRaw - 512.0 / 1023.0) * (1023.0 / 896.0); cr = (vRaw - 512.0 / 1023.0) * (1023.0 / 896.0); }
    }
    else
    {
        if (full) { y = yRaw; cb = uRaw - 0.5; cr = vRaw - 0.5; }
        else { y = (yRaw - 16.0 / 255.0) * (255.0 / 219.0); cb = (uRaw - 128.0 / 255.0) * (255.0 / 224.0); cr = (vRaw - 128.0 / 255.0) * (255.0 / 224.0); }
    }
    return bt2020 ? float3(y + 1.4746 * cr, y - 0.164553 * cb - 0.571353 * cr, y + 1.8814 * cb)
                  : float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb);
}

float4 PS(VSOut i) : SV_Target
{
    float yRaw = texY.Sample(samp, i.uv).r;
    float2 c = texUV.Sample(samp, i.uv).rg;
    float uRaw = (b0.x > 0.5) ? c.g : c.r;
    float vRaw = (b0.x > 0.5) ? c.r : c.g;
    float3 rgb = saturate(decodeYuv(yRaw, uRaw, vRaw));

    if (b0.y > 1.5)
    {
        // BT.2100 HLG：反 OETF 得场景线性光；再施加 BT.2020 亮度导向 OOTF（1000 nit 参考峰值，gamma 1.2）。
        const float hl_a = 0.17883277;
        const float hl_b = 0.28466892;
        const float hl_c = 0.55991073;
        float3 lin;
        [unroll]
        for (int ch = 0; ch < 3; ch++)
        {
            float e = saturate(rgb[ch]);
            lin[ch] = e <= 0.5 ? (e * e / 3.0) : ((exp((e - hl_c) / hl_a) + hl_b) / 12.0);
        }
        float Ys = max(0.0, dot(lin, float3(0.2627, 0.6780, 0.0593)));
        float3 nits = lin * (1000.0 * pow(Ys, 0.2));
        return float4(linearToPq(saturate(nits / 10000.0)), 1.0);
    }

    // HDR10：YUV 已重建为 BT.2020 原色上的 PQ 码值，交换链使用 PQ 输出，不再做 EOTF/OETF。
    return float4(rgb, 1.0);
}
)";

// HDR 交换链 + SDR 内容：把 SDR 的 sRGB 值转成 PQ 域再输出（避免过曝）。
// 参考 BT.2408：SDR 参考白取 203 nits。
const char* kShaderHdrFromSdr = R"(
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 p = float2((id << 1) & 2, id & 2);
    o.uv = p;
    o.pos = float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

Texture2D<float>  texY  : register(t0);
Texture2D<float2> texUV : register(t1);
SamplerState      samp  : register(s0);
// b0: x=swapUV, y=hdrFormat, z=sampleKind, w=flags
cbuffer SwapCB : register(b0) { float4 b0; };

float3 linearToPq(float3 lin)
{
    const float m1 = 0.1593017578125;
    const float m2 = 78.84375;
    const float c1 = 0.8359375;
    const float c2 = 18.8515625;
    const float c3 = 18.6875;
    float3 p = pow(max(lin, 0.0), m1);
    return pow((c1 + c2 * p) / (1.0 + c3 * p), m2);
}

float4 PS(VSOut i) : SV_Target
{
    const bool full = ((uint)b0.w & 1u) != 0;
    const bool bt2020 = ((uint)b0.w & 2u) != 0;
    const int kind = (int)b0.z;
    float yRaw = texY.Sample(samp, i.uv).r;
    float2 c = texUV.Sample(samp, i.uv).rg;
    float uRaw = (b0.x > 0.5) ? c.g : c.r;
    float vRaw = (b0.x > 0.5) ? c.r : c.g;
    float y, cb, cr;
    if (kind == 1)
    {
        const float scale = 65535.0 / 64.0;
        float Y = yRaw * scale, U = uRaw * scale, V = vRaw * scale;
        if (full) { y = Y / 1023.0; cb = (U - 512.0) / 1023.0; cr = (V - 512.0) / 1023.0; }
        else { y = (Y - 64.0) / 876.0; cb = (U - 512.0) / 896.0; cr = (V - 512.0) / 896.0; }
    }
    else if (kind == 2)
    {
        if (full) { y = yRaw; cb = uRaw - 512.0 / 1023.0; cr = vRaw - 512.0 / 1023.0; }
        else { y = (yRaw - 64.0 / 1023.0) * (1023.0 / 876.0); cb = (uRaw - 512.0 / 1023.0) * (1023.0 / 896.0); cr = (vRaw - 512.0 / 1023.0) * (1023.0 / 896.0); }
    }
    else
    {
        if (full) { y = yRaw; cb = uRaw - 0.5; cr = vRaw - 0.5; }
        else { y = (yRaw - 16.0 / 255.0) * (255.0 / 219.0); cb = (uRaw - 128.0 / 255.0) * (255.0 / 224.0); cr = (vRaw - 128.0 / 255.0) * (255.0 / 224.0); }
    }
    float3 rgb = bt2020 ? float3(y + 1.4746 * cr, y - 0.164553 * cb - 0.571353 * cr, y + 1.8814 * cb)
                        : float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb);
    rgb = saturate(rgb);
    // 显示 SDR 参考传递到线性后，将 BT.709 广色域转换到 HDR 交换链的 BT.2020 原色。
    float3 lin = pow(rgb, 2.2);
    if (!bt2020)
        lin = float3(dot(lin, float3(0.6274, 0.3293, 0.0433)),
                     dot(lin, float3(0.0691, 0.9195, 0.0114)),
                     dot(lin, float3(0.0164, 0.0880, 0.8956)));
    lin *= 203.0 / 10000.0; // BT.2408 HDR Reference White
    return float4(linearToPq(max(lin, 0.0)), 1.0);
}
)";

const char* kShaderPyro = R"(
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 p = float2((id << 1) & 2, id & 2);
    o.uv = p;
    o.pos = float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

Texture2D<float> texY  : register(t0);
Texture2D<float> texU  : register(t1);
Texture2D<float> texV  : register(t2);
SamplerState     samp  : register(s0);
// b0: x=swapUV, y=hdrFormat, z=sampleKind, w=flags（Pyro 为归一化分量；bit0=fullRange, bit1=matrix2020）
cbuffer SwapCB : register(b0) { float4 b0; };

float4 PS(VSOut i) : SV_Target
{
    float yRaw = texY.Sample(samp, i.uv).r;
    float uRaw = texU.Sample(samp, i.uv).r;
    float vRaw = texV.Sample(samp, i.uv).r;
    const bool full = ((uint)b0.w & 1u) != 0;
    const bool bt2020 = ((uint)b0.w & 2u) != 0;
    const bool tenBit = (int)b0.z == 2;
    const float yBase = tenBit ? 64.0 / 1023.0 : 16.0 / 255.0;
    const float yRange = tenBit ? 1023.0 / 876.0 : 255.0 / 219.0;
    const float cBase = tenBit ? 512.0 / 1023.0 : 128.0 / 255.0;
    const float cRange = tenBit ? 1023.0 / 896.0 : 255.0 / 224.0;
    float y, cb, cr;
    if (full)
    {
        y = yRaw;
        cb = uRaw - cBase;
        cr = vRaw - cBase;
    }
    else
    {
        y = (yRaw - yBase) * yRange;
        cb = (uRaw - cBase) * cRange;
        cr = (vRaw - cBase) * cRange;
    }
    float3 rgb = bt2020 ? float3(y + 1.4746 * cr, y - 0.164553 * cb - 0.571353 * cr, y + 1.8814 * cb)
                        : float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb);
    return float4(saturate(rgb), 1.0);
}
)";

// PyroWave 三平面 + 10-bit HDR 交换链：三平面 R8 是 SDR/HLG 编码值，
// 直接画到 PQ 交换链会整屏过曝，必须先按内容类型做传输函数转换。
// cbuffer.hdrFormat: 0=内容 SDR，1=HDR10/PQ，2=HLG。
const char* kShaderPyroHdr = R"(
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 p = float2((id << 1) & 2, id & 2);
    o.uv = p;
    o.pos = float4(p * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

Texture2D<float> texY  : register(t0);
Texture2D<float> texU  : register(t1);
Texture2D<float> texV  : register(t2);
SamplerState     samp  : register(s0);
// b0: x=swapUV, y=hdrFormat(0=SDR,1=PQ,2=HLG,3=BT.2020 SDR), z=sampleKind, w=flags
cbuffer SwapCB : register(b0) { float4 b0; };

float3 linearToPq(float3 lin)
{
    const float m1 = 0.1593017578125;
    const float m2 = 78.84375;
    const float c1 = 0.8359375;
    const float c2 = 18.8515625;
    const float c3 = 18.6875;
    float3 p = pow(max(lin, 0.0), m1);
    return pow((c1 + c2 * p) / (1.0 + c3 * p), m2);
}

float4 PS(VSOut i) : SV_Target
{
    float yRaw = texY.Sample(samp, i.uv).r;
    float uRaw = texU.Sample(samp, i.uv).r;
    float vRaw = texV.Sample(samp, i.uv).r;
    const bool full = ((uint)b0.w & 1u) != 0;
    const bool bt2020 = ((uint)b0.w & 2u) != 0;
    float y, cb, cr;
    if (full)
    {
        y = yRaw;
        cb = uRaw - 512.0 / 1023.0;
        cr = vRaw - 512.0 / 1023.0;
    }
    else
    {
        y = (yRaw - 64.0 / 1023.0) * (1023.0 / 876.0);
        cb = (uRaw - 512.0 / 1023.0) * (1023.0 / 896.0);
        cr = (vRaw - 512.0 / 1023.0) * (1023.0 / 896.0);
    }
    float3 rgb = bt2020 ? float3(y + 1.4746 * cr, y - 0.164553 * cb - 0.571353 * cr, y + 1.8814 * cb)
                        : float3(y + 1.5748 * cr, y - 0.187324 * cb - 0.468124 * cr, y + 1.8556 * cb);
    rgb = saturate(rgb);
    if (b0.y > 1.5 && b0.y < 2.5)
    {
        // BT.2100 HLG：反 OETF 得到场景线性光，再施加 BT.2020 亮度导向 OOTF（1000 nit，gamma 1.2）。
        const float hl_a = 0.17883277;
        const float hl_b = 0.28466892;
        const float hl_c = 0.55991073;
        float3 lin;
        [unroll]
        for (int ch = 0; ch < 3; ch++)
        {
            float e = saturate(rgb[ch]);
            lin[ch] = e <= 0.5 ? (e * e / 3.0) : ((exp((e - hl_c) / hl_a) + hl_b) / 12.0);
        }
        float Ys = max(0.0, dot(lin, float3(0.2627, 0.6780, 0.0593)));
        float3 nits = lin * (1000.0 * pow(Ys, 0.2));
        return float4(linearToPq(saturate(nits / 10000.0)), 1.0);
    }
    if (b0.y > 0.5 && b0.y < 1.5)
        return float4(rgb, 1.0); // PQ 码值直接送 HDR10 交换链

    float3 linSdr = pow(rgb, 2.2);
    if (!bt2020)
        linSdr = float3(dot(linSdr, float3(0.6274, 0.3293, 0.0433)),
                        dot(linSdr, float3(0.0691, 0.9195, 0.0114)),
                        dot(linSdr, float3(0.0164, 0.0880, 0.8956)));
    return float4(linearToPq(max(linSdr, 0.0) * (203.0 / 10000.0)), 1.0);
}
)";

double NowSeconds()
{
    static LARGE_INTEGER freq = {};
    if (freq.QuadPart == 0) { QueryPerformanceFrequency(&freq); }
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    return (double)now.QuadPart / (double)freq.QuadPart;
}

struct Renderer
{
    // --- D3D11 ---
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    IDXGISwapChain1* swap = nullptr;
    ID3D11RenderTargetView* rtv = nullptr;
    ID3D11VertexShader* vs = nullptr;
    ID3D11PixelShader* ps = nullptr;
    // PyroWave GPU 双平面路径专用：三张单通道纹理（Y / Cb / Cr）
    ID3D11PixelShader* psPyro = nullptr;
    ID3D11PixelShader* psPyroHdr = nullptr;   // 三平面 + HDR 交换链（按内容类型转 PQ）
    ID3D11Buffer* swapCb = nullptr;           // {swapUV, hdrFormat} 常量缓冲（两分支共用）
    ID3D11ShaderResourceView* srvCb = nullptr;
    ID3D11ShaderResourceView* srvCr = nullptr;
    ID3D11SamplerState* samp = nullptr;
    ID3D11Texture2D* copyTex = nullptr;
    ID3D11ShaderResourceView* srvY = nullptr;
    ID3D11ShaderResourceView* srvUV = nullptr;
    // PyroWave 三平面 SRV 是否已建（每次重建共享纹理都要复位）
    std::atomic<bool> pyroSrv3Ready{false};
    int w = 0;
    int h = 0;

    // 最近一帧的解码尺寸（= 流的分辨率，和 D3D 交换链尺寸无关）
    std::atomic<uint64_t> streamSize{0};   // 高 32 位是宽，低 32 位是高

    // --- 解码 ---
    AVCodecContext* dec = nullptr;
    AVCodecID codecId = AV_CODEC_ID_NONE;   // 当前解码器对应的编码器（H264 / HEVC / AV1）
    int mlcFormat = 0;                      // 上次 ML_SetVideoFormat 的原始 MLC 格式码（区分 HEVC 8bit / Main10）
    bool software = false;                  // true = 软件解码（AV1 走这条）
    AVBufferRef* hw = nullptr;
    AVPacket* pkt = nullptr;
    AVFrame* frame = nullptr;
    AVFrame* hold = nullptr;   // 一次 ML_Frame 里只上屏最后一帧

    // --- 软件解码上屏（AV1 用）---
    SwsContext* sws = nullptr;
    std::vector<uint8_t> nv12;
    int copyW = 0;
    int copyH = 0;
    bool copyTenBit = false;   // copyTex 是 P010（HDR/10-bit）还是 NV12
    bool hdrOutput = false;    // 交换链用 10-bit + HDR10 色彩空间（PQ/BT.2020）
    std::atomic<int> hdrFormat{0};         // 0=SDR 1=HDR10/PQ 2=HLG 3=10-bit SDR/BT.2020
    std::atomic<int> pyroColorFlags{-1};   // -1=默认；bit0=fullRange，bit1=matrix2020
    std::atomic<bool> deviceLost{false};   // D3D 设备丢失后 Present 全失败，上层要重建视频面
    ID3D11PixelShader* psHdr = nullptr;    // HDR 内容 → PQ 直出
    ID3D11PixelShader* psHdrFromSdr = nullptr;   // SDR 内容 → 转 PQ 输出（避免过曝）
    int swW = 0;
    int swH = 0;
    int swFormat = -1;

    // --- 包队列（模拟网络回调）---
    std::mutex qmutex;
    std::mutex decodeLock;   // ML_Frame 与 ML_SetVideoFormat/ML_Close 互斥（不在解码中途换解码器）
    std::deque<std::pair<std::vector<uint8_t>, bool>> queue;   // 数据 + 是否关键帧
    std::thread feeder;
    std::atomic<bool> running{false};
    std::atomic<long long> pushed{0};
    std::atomic<long long> dropped{0};

    // --- 统计 ---
    std::atomic<bool> lastPresentOk{true};    // 上一帧是否真的上屏（false = 被遮挡/忙跳过）
    std::atomic<long long> decoded{0};
    std::atomic<double> lastDecodeMs{0};
    // 单帧客户端延迟：本 tick 从开始解码到上屏完成（解码 + 提交 + Present）
    std::atomic<double> lastFrameLatencyMs{0};
    // 最近一次 PresentFrame 的耗时（PyroWave/软解等不走 ML_Frame 解码循环的路径靠它）
    std::atomic<double> lastPresentMs{0};
    std::atomic<int> pyrowaveActive{0};   // PyroWave 解码在 mlsession，这里只存标志给 UI 查
    std::atomic<int> queueDepth{0};
    // 重连/切解码器后必须先见到关键帧，否则 HEVC/H.264 会解出一片绿
    std::atomic<bool> sawKeyFrame{false};
    // 是否已把至少一帧真正画进交换链：重连后 copyTex 是全 0 纹理，全 0 NV12 = 绿
    std::atomic<bool> hasFrame{false};
};

Renderer g;

// 串流子窗口状态（定义放这里，供前面 ML_SetHdrOutput 重建交换链时访问）
struct HostWindowState
{
    HWND parent = nullptr;
    HWND child = nullptr;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    IDXGISwapChain1* swap = nullptr;
    int x = 0, y = 0, w = 0, h = 0;
    HCURSOR cursor = nullptr;
    HCURSOR lastCursor = nullptr;
    int cursorId = -1;
};

HostWindowState g_host;
bool g_hdrDowngraded = false;

// ---- HDR 固定交换链尺寸 ----
// HDR 下白闪的直接触发点是 ResizeBuffers：新 back buffer 内容未定义、色彩空间要重设，
// 这中间 DWM 若取到 surface 就会输出一帧过曝白/空帧。切换全屏·最大化·还原·开始/退出串流
// 每条路径都会走到它，于是每次都闪一下。
// 做法：HDR 会话把交换链尺寸钉在「全屏视频区域的尺寸」，窗口怎么变都只让 DWM 缩放同一张
// 交换链，切换路径上不再有 ResizeBuffers。代价是窗口模式下由 DWM 缩放（清晰度略降），
// 全屏时仍是 1:1。SDR 会话不走这套，保持原来的动态 resize。
static int g_fixedSwapW = 0;
static int g_fixedSwapH = 0;

static void TargetSwapSizeFor(bool hdrOutput, int* outW, int* outH)
{
    if (hdrOutput && g_fixedSwapW >= 2 && g_fixedSwapH >= 2)
    {
        *outW = g_fixedSwapW;
        *outH = g_fixedSwapH;
        return;
    }

    *outW = g_host.w;
    *outH = g_host.h;
}

static void TargetSwapSize(int* outW, int* outH)
{
    TargetSwapSizeFor(g.hdrOutput, outW, outH);
}

// 实现在文件后半段
bool CreateHostSwapChain();
bool CreateRenderTarget();
// 给现有交换链重设 HDR10 色彩空间（ResizeBuffers 之后必须重设）
bool TargetSupportsHdrOutput();
bool ApplyHostHdrColorSpace();
// 仅自建宿主可重建；composition 的外部交换链不可走宿主重建。
bool CanRebuildHostSwapChain();
bool RebuildHostSwapChain(int targetW, int targetH, const char* reason);
void StopPresentation(const char* reason, bool releaseHostSwap);

extern "C" void LiRequestIdrFrame(void);

void RequestIdrSoon();   // 定义在下方

// Updated only under decodeLock, including resize redraws and Present retries.
static struct PresentStats
{
    double start = 0, last = 0, longestMs = 0;
    int frames = 0, late = 0, busy = 0;
} g_presentStats;
static std::atomic<int> g_renderThreadFps{ 100 };
// DWM 忙时下轮先重试同一个后台缓冲；不能跨会话重试。
static bool g_presentPending = false;
static long long g_firstFrameTick = 0;

// resize 防抖：ML_Resize 只登记目标尺寸，由 ML_Frame 在稳定 150ms 后执行。
// 状态提前定义，ML_Init 成功时可一并清除上一会话遗留的待处理尺寸。
static int g_pendingResizeW = 0;
static int g_pendingResizeH = 0;
static ULONGLONG g_pendingResizeSince = 0;

// mlsession 在每次 MS_Start（含重连）时调用：清掉关键帧标志，避免把上一会话的参考帧当有效
// 每次 MS_Start（含重连）调用：重连复用同一个 AVCodecContext，
// 不 flush 的话上一会话的 DPB/SPS 会污染新流，FFmpeg 会静默输出全 0 帧（NV12 全 0 = 整屏绿）。
extern "C" __declspec(dllexport) void ML_ResetKeyFrame(void)
{
    g.sawKeyFrame.store(false);
    g.hasFrame.store(false);
    g.streamSize.store(0);

    {
        std::lock_guard<std::mutex> lock(g.decodeLock);
        g_presentStats = {};
        // ML_Stats 是进程级的。新窗口和原窗口重连都必须等本轮的新帧。
        g.decoded.store(0);
        g_firstFrameTick = 0;
        g_presentPending = false;
        if (g.dec)
        {
            avcodec_flush_buffers(g.dec);   // 丢掉上一会话的参考帧与参数集缓存
        }
        if (g.hold) { av_frame_unref(g.hold); }
        if (g.frame) { av_frame_unref(g.frame); }
    }
    {
        std::lock_guard<std::mutex> q(g.qmutex);
        g.queue.clear();
        g.queueDepth = 0;
    }

    // 此时还未初始化 MLC 控制队列；首帧请求由 ClConnectionStarted 发出。
    // 日志由调用方（MS_Start）记录，这里在 Log 定义之前不能调用
}

// 请求主机补发关键帧（换解码器 / 分辨率变化后用），后台线程延迟 200ms 发，避免打断当前流程
void RequestIdrSoon()
{
    static std::atomic<int> pending{ 0 };

    if (pending.exchange(1) != 0)
    {
        return;
    }

    std::thread([]()
    {
        Sleep(200);
        LiRequestIdrFrame();
        pending.store(0);
    }).detach();
}

// ---------------------------------------------------------------- 工具

bool PipeProbe()
{
    static const bool enabled = []()
    {
        wchar_t buf[8] = {};
        return GetEnvironmentVariableW(L"ML_DEBUG_PIPE", buf, 8) > 0;
    }();

    return enabled;
}

void Log(const char* fmt, ...)
{
    // 日志统一落 %LOCALAPPDATA%\MoonlightForPC（见 logpath.h）；写不进去就静默跳过
    FILE* f = ML_OpenLogFile("decoder.log");
    if (f)
    {
        va_list ap;
        va_start(ap, fmt);
        vfprintf(f, fmt, ap);
        va_end(ap);
        fputc('\n', f);
        fclose(f);
    }
}

// 交换链/RTV 失效时彻底停止呈现：解绑并释放呈现引用，置 deviceLost 供上层重建。
// 只有新的 ML_Init 完整成功才会清除 deviceLost。调用方负责用 decodeLock 串行化重建。
void StopPresentation(const char* reason, bool releaseHostSwap)
{
    g_presentPending = false;
    g.lastPresentOk = false;
    if (g.ctx)
    {
        g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
        g.ctx->Flush();
    }
    if (g.rtv) { g.rtv->Release(); g.rtv = nullptr; }
    if (g.swap) { g.swap->Release(); g.swap = nullptr; }
    if (releaseHostSwap && g_host.swap)
    {
        g_host.swap->Release();
        g_host.swap = nullptr;
    }
    const bool first = !g.deviceLost.exchange(true);
    Log("!!! 呈现已停止并标记 deviceLost：%s（首次标记=%d releaseHostSwap=%d）",
        reason ? reason : "未知", first ? 1 : 0, releaseHostSwap ? 1 : 0);
}

// UI 线程切换交换链时不能无限期阻塞在 decodeLock：渲染线程可能在 PresentFrame → HudDraw
// 同步等待 UI 线程处理窗口消息。优先抢占锁，短暂重试后放弃，避免互相等待成死锁。
static bool TryLockRendererForSwap(std::unique_lock<std::mutex>& lock)
{
    lock = std::unique_lock<std::mutex>(g.decodeLock, std::try_to_lock);
    for (int attempt = 0; !lock.owns_lock() && attempt < 20; ++attempt)
    {
        Sleep(1);
        if (lock.try_lock())
        {
            break;
        }
    }
    return lock.owns_lock();
}

// ---------------------------------------------------------------- 崩溃现场

// 未处理异常兜底：写 decoder.log（异常码/地址/模块）+ 生成 minidump。
// C# 的 UnhandledException 拦不到原生崩溃，而"弹窗开着开着闪退"正是这种，
// 没有 dump 只能靠猜。装了这个之后，下次崩溃能在 exe 目录拿到 crash-*.dmp。
LONG WINAPI CrashHandler(EXCEPTION_POINTERS* info)
{
    const DWORD code = (info && info->ExceptionRecord) ? info->ExceptionRecord->ExceptionCode : 0;
    const void* addr = (info && info->ExceptionRecord) ? info->ExceptionRecord->ExceptionAddress : nullptr;

    char module[MAX_PATH] = "?";
    HMODULE hmod = nullptr;
    if (addr &&
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           (LPCWSTR)addr, &hmod) && hmod)
    {
        char path[MAX_PATH] = {};
        GetModuleFileNameA(hmod, path, MAX_PATH);
        const char* slash = strrchr(path, '\\');
        strcpy_s(module, slash ? slash + 1 : path);
    }

    Log("!!! 崩溃 code=0x%08X addr=%p module=%s", (unsigned)code, addr, module);

    char dump[MAX_PATH] = {};

    SYSTEMTIME st;
    GetLocalTime(&st);
    char name[80] = {};
    sprintf_s(name, "crash-%04d%02d%02d-%02d%02d%02d.dmp",
              st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);

    // dump 跟日志同目录（%LOCALAPPDATA%\MoonlightForPC），安装版也能写
    ML_LogFilePath(dump, sizeof(dump), name);

    HANDLE file = CreateFileA(dump, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file != INVALID_HANDLE_VALUE)
    {
        MINIDUMP_EXCEPTION_INFORMATION mei = {};
        mei.ThreadId = GetCurrentThreadId();
        mei.ExceptionPointers = info;
        mei.ClientPointers = FALSE;
        MiniDumpWriteDump(GetCurrentProcess(), GetCurrentProcessId(), file,
                          MiniDumpNormal, &mei, nullptr, nullptr);
        CloseHandle(file);
        Log("!!! 已写 dump：%s", dump);
    }

    return EXCEPTION_CONTINUE_SEARCH;   // 交回系统，保持默认的崩溃终止流程
}

bool CreateRenderTarget()
{
    if (!g.swap || !g.dev)
    {
        Log("CreateRenderTarget：交换链或设备为空（swap=%p dev=%p）", (void*)g.swap, (void*)g.dev);
        return false;
    }
    if (g.rtv) { g.rtv->Release(); g.rtv = nullptr; }

    ID3D11Texture2D* back = nullptr;
    const HRESULT hrGet = g.swap->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&back);
    if (FAILED(hrGet) || !back)
    {
        Log("CreateRenderTarget：GetBuffer 失败 hr=0x%08X", (unsigned)hrGet);
        if (back) { back->Release(); }
        return false;
    }
    const HRESULT hr = g.dev->CreateRenderTargetView(back, nullptr, &g.rtv);
    back->Release();
    if (FAILED(hr) || !g.rtv)
    {
        Log("CreateRenderTarget：CreateRenderTargetView 失败 hr=0x%08X", (unsigned)hr);
        if (g.rtv) { g.rtv->Release(); g.rtv = nullptr; }
        return false;
    }
    return true;
}

bool CreateShaders()
{
    ID3DBlob* vsBlob = nullptr;
    ID3DBlob* psBlob = nullptr;
    ID3DBlob* err = nullptr;

    if (FAILED(D3DCompile(kShader, strlen(kShader), nullptr, nullptr, nullptr, "VS", "vs_5_0", 0, 0, &vsBlob, &err)))
    {
        if (err) err->Release();
        return false;
    }
    if (err) { err->Release(); err = nullptr; }

    if (FAILED(D3DCompile(kShader, strlen(kShader), nullptr, nullptr, nullptr, "PS", "ps_5_0", 0, 0, &psBlob, &err)))
    {
        if (err) err->Release();
        vsBlob->Release();
        return false;
    }
    if (err) { err->Release(); }

    HRESULT hr = g.dev->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &g.vs);
    if (SUCCEEDED(hr))
    {
        hr = g.dev->CreatePixelShader(psBlob->GetBufferPointer(), psBlob->GetBufferSize(), nullptr, &g.ps);
    }
    vsBlob->Release();
    psBlob->Release();

    // 编译 PyroWave 专用 PS（三张单通道纹理采样）
    ID3DBlob* pyroBlob = nullptr;
    ID3DBlob* pyroErr = nullptr;
    if (SUCCEEDED(D3DCompile(kShaderPyro, strlen(kShaderPyro), nullptr, nullptr, nullptr, "PS", "ps_5_0", 0, 0, &pyroBlob, &pyroErr)))
    {
        g.dev->CreatePixelShader(pyroBlob->GetBufferPointer(), pyroBlob->GetBufferSize(), nullptr, &g.psPyro);
    }
    if (pyroErr) { pyroErr->Release(); }
    if (pyroBlob) { pyroBlob->Release(); }

    // PyroWave 三平面 + HDR 交换链的 PS（内容 SDR/HLG/PQ 三种都转成 PQ 输出）
    ID3DBlob* pyroHdrBlob = nullptr;
    ID3DBlob* pyroHdrErr = nullptr;
    if (SUCCEEDED(D3DCompile(kShaderPyroHdr, strlen(kShaderPyroHdr), nullptr, nullptr, nullptr, "PS", "ps_5_0", 0, 0, &pyroHdrBlob, &pyroHdrErr)))
    {
        g.dev->CreatePixelShader(pyroHdrBlob->GetBufferPointer(), pyroHdrBlob->GetBufferSize(), nullptr, &g.psPyroHdr);
    }
    else if (pyroHdrErr)
    {
        Log("PyroWave HDR PS 编译失败：%s", (const char*)pyroHdrErr->GetBufferPointer());
    }
    if (pyroHdrErr) { pyroHdrErr->Release(); }
    if (pyroHdrBlob) { pyroHdrBlob->Release(); }

    // HDR 专用 PS（BT.2020 矩阵、PQ 域直出到 10-bit 交换链）
    ID3DBlob* hdrBlob = nullptr;
    ID3DBlob* hdrErr = nullptr;
    if (SUCCEEDED(D3DCompile(kShaderHdr, strlen(kShaderHdr), nullptr, nullptr, nullptr, "PS", "ps_5_0", 0, 0, &hdrBlob, &hdrErr)))
    {
        g.dev->CreatePixelShader(hdrBlob->GetBufferPointer(), hdrBlob->GetBufferSize(), nullptr, &g.psHdr);
    }
    else if (hdrErr)
    {
        Log("HDR PS 编译失败：%s", (const char*)hdrErr->GetBufferPointer());
    }
    if (hdrErr) { hdrErr->Release(); }
    if (hdrBlob) { hdrBlob->Release(); }

    // HDR 交换链 + SDR 内容的 PS（SDR→PQ 转换，避免过曝）
    ID3DBlob* sdr2pqBlob = nullptr;
    ID3DBlob* sdr2pqErr = nullptr;
    if (SUCCEEDED(D3DCompile(kShaderHdrFromSdr, strlen(kShaderHdrFromSdr), nullptr, nullptr, nullptr, "PS", "ps_5_0", 0, 0, &sdr2pqBlob, &sdr2pqErr)))
    {
        g.dev->CreatePixelShader(sdr2pqBlob->GetBufferPointer(), sdr2pqBlob->GetBufferSize(), nullptr, &g.psHdrFromSdr);
    }
    else if (sdr2pqErr)
    {
        Log("SDR→PQ PS 编译失败：%s", (const char*)sdr2pqErr->GetBufferPointer());
    }
    if (sdr2pqErr) { sdr2pqErr->Release(); }
    if (sdr2pqBlob) { sdr2pqBlob->Release(); }

    return SUCCEEDED(hr);
}

bool SetupHardwareDecoder()
{
    g.hw = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
    if (!g.hw)
    {
        return false;
    }

    auto* hwctx = (AVHWDeviceContext*)g.hw->data;
    auto* d3d = (AVD3D11VADeviceContext*)hwctx->hwctx;
    d3d->device = g.dev;
    d3d->device->AddRef();
    d3d->device_context = g.ctx;
    d3d->device_context->AddRef();

    if (av_hwdevice_ctx_init(g.hw) < 0)
    {
        return false;
    }

    g.dec->hw_device_ctx = av_buffer_ref(g.hw);
    return g.dec->hw_device_ctx != nullptr;
}

// 换编码器（H.264 / HEVC / AV1）。
// hardware=true 用 d3d11va 硬解（H.264/HEVC）；AV1 走软件解码（dav1d/FFmpeg 自带），
// 解出来的 YUV420P 再经 sws_scale 转 NV12 上传到纹理。
bool OpenDecoder(AVCodecID id, bool hardware = true)
{
    {
        std::lock_guard<std::mutex> lock(g.qmutex);
        g.queue.clear();
        g.queueDepth = 0;
    }

    if (g.dec)
    {
        avcodec_free_context(&g.dec);
    }
    if (g.hw)
    {
        av_buffer_unref(&g.hw);
        g.hw = nullptr;
    }
    if (g.sws)
    {
        sws_freeContext(g.sws);
        g.sws = nullptr;
    }
    g.swW = g.swH = 0;
    g.swFormat = -1;
    g.codecId = AV_CODEC_ID_NONE;

    const AVCodec* codec = nullptr;
    if (hardware && id == AV_CODEC_ID_AV1)
    {
        // AV1 硬解走 FFmpeg 的 av1_d3d11va（原生 AV1 解码器 + D3D11VA 输出）；
        // 本机 FFmpeg 不带这个解码器时返回空，由调用方回退软解。
        codec = avcodec_find_decoder_by_name("av1_d3d11va");
    }
    if (!codec)
    {
        codec = avcodec_find_decoder(id);
    }
    if (!codec)
    {
        Log("avcodec_find_decoder(%d) 失败", (int)id);
        return false;
    }

    g.dec = avcodec_alloc_context3(codec);
    if (!g.dec)
    {
        Log("avcodec_alloc_context3 失败");
        return false;
    }

    if (hardware)
    {
        g.dec->pix_fmt = AV_PIX_FMT_D3D11;
        if (!SetupHardwareDecoder())
        {
            Log("%s：d3d11va 初始化失败", codec->name);
            avcodec_free_context(&g.dec);
            return false;
        }
    }

    if (avcodec_open2(g.dec, codec, nullptr) < 0)
    {
        Log("avcodec_open2(%s) 失败", codec->name);
        avcodec_free_context(&g.dec);
        return false;
    }

    g.codecId = id;
    g.software = !hardware;
    Log("解码器就绪：%s（%s，%s）", codec->name, codec->long_name ? codec->long_name : "",
        hardware ? "d3d11va" : "软件");
    return true;
}

// 把 Annex-B 裸流切成访问单元：遇到 VCL NAL（1/5）就开始一个新 AU。
// 测试流是单 slice，所以"一个 VCL NAL = 一帧"。
std::vector<std::vector<uint8_t>> SplitAccessUnits(const std::vector<uint8_t>& buf)
{
    std::vector<std::vector<uint8_t>> aus;
    std::vector<size_t> starts;

    for (size_t i = 0; i + 3 < buf.size(); ++i)
    {
        if (buf[i] == 0 && buf[i + 1] == 0 && buf[i + 2] == 1)
        {
            starts.push_back(i);
        }
    }
    if (starts.empty())
    {
        return aus;
    }

    std::vector<uint8_t> current;
    for (size_t k = 0; k < starts.size(); ++k)
    {
        size_t begin = starts[k];
        size_t end = (k + 1 < starts.size()) ? starts[k + 1] : buf.size();

        size_t nalStart = begin + 3;
        if (nalStart >= end) { continue; }
        int nalType = buf[nalStart] & 0x1F;
        bool isVcl = (nalType == 1 || nalType == 5);

        if (isVcl && !current.empty())
        {
            aus.push_back(std::move(current));
            current.clear();
        }
        current.insert(current.end(), buf.begin() + begin, buf.begin() + end);
    }
    if (!current.empty())
    {
        aus.push_back(std::move(current));
    }
    return aus;
}

bool ReadWholeFile(const char* path, std::vector<uint8_t>& out)
{
    FILE* f = nullptr;
    if (fopen_s(&f, path, "rb") != 0 || !f)
    {
        return false;
    }
    fseek(f, 0, SEEK_END);
    long size = ftell(f);
    fseek(f, 0, SEEK_SET);
    out.resize((size_t)size);
    size_t got = fread(out.data(), 1, (size_t)size, f);
    fclose(f);
    out.resize(got);
    return got > 0;
}

// 懒创建 NV12 拷贝纹理 + 两个平面 SRV（硬解/软解共用）
bool EnsureCopyTexture(int width, int height, bool tenBit = false)
{
    // 必须同时校验 SRV：DrCleanup 会释放 g.srvY/g.srvUV 却保留 copyTex，
    // 只按尺寸命中缓存就会拿到 nullptr SRV → 采样全 0 → 整屏绿。
    if (g.copyTex && g.srvY && g.srvUV &&
        g.copyW == width && g.copyH == height && g.copyTenBit == tenBit)
    {
        return true;
    }

    if (g.srvY) { g.srvY->Release(); g.srvY = nullptr; }
    if (g.srvUV) { g.srvUV->Release(); g.srvUV = nullptr; }
    if (g.copyTex) { g.copyTex->Release(); g.copyTex = nullptr; }

    D3D11_TEXTURE2D_DESC td = {};
    td.Width = (UINT)width;
    td.Height = (UINT)height;
    td.MipLevels = 1;
    td.ArraySize = 1;
    // HDR（HEVC Main10）用 P010：10-bit 左对齐存进 16-bit，归一化后与 8-bit 值域一致，
    // 现有着色器可直接采样（Y: R16_UNORM，UV: R16G16_UNORM）。
    // 硬解（D3D11VA 纹理本身就是 P010）与软解（sws_scale 输出 P010）共用这一格式，
    // 因为着色器按 P010 码值反量化（sampleKind=1）：软解 10-bit 帧也必须上传成 P010，
    // 否则 10-bit 数据塞进 NV12 会被着色器当成 8-bit 截断（画面发灰、色带）。
    // 两种格式的行距都是"每样本字节数×宽"（NV12=宽，P010=宽×2），UV 平面紧跟 Y 平面。
    td.Format = tenBit ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    if (FAILED(g.dev->CreateTexture2D(&td, nullptr, &g.copyTex)))
    {
        Log("CreateTexture2D(copy) failed (fmt=%s)", tenBit ? "P010" : "NV12");
        return false;
    }

    ID3D11Device3* dev3 = nullptr;
    if (FAILED(g.dev->QueryInterface(__uuidof(ID3D11Device3), (void**)&dev3)) || !dev3)
    {
        Log("QueryInterface(ID3D11Device3) failed");
        return false;
    }

    D3D11_SHADER_RESOURCE_VIEW_DESC1 sd = {};
    sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
    sd.Texture2DArray.MostDetailedMip = 0;
    sd.Texture2DArray.MipLevels = 1;
    sd.Texture2DArray.FirstArraySlice = 0;
    sd.Texture2DArray.ArraySize = 1;

    ID3D11ShaderResourceView1* srv1 = nullptr;

    sd.Format = tenBit ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
    sd.Texture2DArray.PlaneSlice = 0;
    dev3->CreateShaderResourceView1(g.copyTex, &sd, &srv1);
    g.srvY = srv1;
    srv1 = nullptr;

    sd.Format = tenBit ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM;
    sd.Texture2DArray.PlaneSlice = 1;
    dev3->CreateShaderResourceView1(g.copyTex, &sd, &srv1);
    g.srvUV = srv1;

    dev3->Release();

    if (!g.srvY || !g.srvUV)
    {
        Log("CreateShaderResourceView1(copy) failed (fmt=%s)", tenBit ? "P010" : "NV12");
        return false;
    }

    g.copyW = width;
    g.copyH = height;
    g.copyTenBit = tenBit;
    Log("copyTex 重建：%dx%d %s", width, height, tenBit ? "P010(10-bit)" : "NV12");
    return true;
}

// 10-bit 软解帧：HEVC Main10 用 FFmpeg 软解出来是 YUV420P10LE，
// 部分路径（hwdownload / 已转换过的帧）给 P010LE。这两种都必须走 P010 上传，
// 塞进 NV12 纹理会把 10-bit 数据当 8-bit 截断（画面发灰、暗部色带）。
static bool IsTenBitSoftFormat(int fmt)
{
    return fmt == AV_PIX_FMT_YUV420P10LE || fmt == AV_PIX_FMT_P010LE;
}

// 软件解码帧（AV1 / 软解 HEVC）→ 8-bit YUV420P/NV12 → NV12 纹理；
// 10-bit YUV420P10LE/P010LE → sws_scale 出 P010 → P010 纹理（与硬解共用着色器路径）。
bool UploadSoftwareFrame(const AVFrame* frame)
{
    if (!frame || !frame->data[0] || frame->width <= 0 || frame->height <= 0)
    {
        return false;
    }

    const int width = frame->width;
    const int height = frame->height;
    const bool tenBit = IsTenBitSoftFormat(frame->format);
    // 纹理格式必须跟着帧格式走：8-bit 建 NV12，10-bit 建 P010。
    // 建不出目标纹理就直接失败，绝不把 10-bit 数据写进 NV12 纹理。
    if (!EnsureCopyTexture(width, height, tenBit))
    {
        return false;
    }

    // 每样本字节数：8-bit 1 字节（NV12 的 UV 交叠成一个平面），10-bit 2 字节。
    // 行距按目标纹理算，不照抄 frame->linesize —— 解码器的 linesize 常带对齐填充
    // （1366 宽的 10-bit 帧有效行距 2732，FFmpeg 对齐后给 2752），照抄会让 UV 平面整体错位（撕裂/偏色），
    // 也会让 UpdateSubresource 的 RowPitch 大于纹理行距而调用失败。
    const int bytesPerSample = tenBit ? 2 : 1;
    const int stride = width * bytesPerSample;
    const AVPixelFormat dstFormat = tenBit ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;

    if (!g.sws || g.swW != width || g.swH != height || g.swFormat != frame->format)
    {
        if (g.sws) { sws_freeContext(g.sws); g.sws = nullptr; }
        g.sws = sws_getContext(width, height, (AVPixelFormat)frame->format,
                               width, height, dstFormat,
                               SWS_BILINEAR, nullptr, nullptr, nullptr);
        g.swW = width;
        g.swH = height;
        g.swFormat = frame->format;
        if (!g.sws)
        {
            Log("sws_getContext 失败：fmt=%d %dx%d → %s", (int)frame->format, width, height,
                tenBit ? "P010" : "NV12");
            return false;
        }
    }

    // NV12 / P010 布局相同：Y 平面 + 交叠 UV 平面，UV 紧跟 Y 之后，两平面同宽同行距。
    g.nv12.resize((size_t)stride * height * 3 / 2);
    uint8_t* dst[4] = { g.nv12.data(), g.nv12.data() + (size_t)stride * height, nullptr, nullptr };
    int dstStride[4] = { stride, stride, 0, 0 };
    const int scaled = sws_scale(g.sws, frame->data, frame->linesize, 0, height, dst, dstStride);
    if (scaled <= 0)
    {
        static std::atomic<int> swsFail{ 0 };
        const int n = swsFail.fetch_add(1) + 1;
        if (n <= 5 || n % 300 == 0)
        {
            Log("sws_scale 失败：fmt=%d %dx%d → %s（linesize=%d/%d/%d 第 %d 次）",
                (int)frame->format, width, height, tenBit ? "P010" : "NV12",
                frame->linesize[0], frame->linesize[1], frame->linesize[2], n);
        }
        return false;
    }

    // Y 和 UV 一起上传到子资源 0；RowPitch = 平面行距（NV12=宽，P010=宽×2）。
    g.ctx->UpdateSubresource(g.copyTex, 0, nullptr, g.nv12.data(), (UINT)stride, 0);

    // 10-bit 首次上传记一条：一次运行就能确认走了 P010、行距对不对
    static int lastTenBitLog = -1;
    const int tenBitSig = (int)frame->format * 10000 + width;
    if (tenBit && lastTenBitLog != tenBitSig)
    {
        lastTenBitLog = tenBitSig;
        Log("软解 10-bit 上传：fmt=%d %dx%d linesize=%d → P010 stride=%d",
            (int)frame->format, width, height, frame->linesize[0], stride);
    }
    return true;
}

// 诊断：Present 失败节流日志（每秒最多一条），用来定位"首帧之后卡住"
static ULONGLONG g_lastPresentLogTick = 0;
static long long  g_presentFailCount = 0;

static void LogPresentFail(HRESULT hr, const char* where)
{
    g_presentFailCount++;
    const ULONGLONG now = GetTickCount64();
    if (g_lastPresentLogTick != 0 && now - g_lastPresentLogTick < 1000)
    {
        return;
    }
    g_lastPresentLogTick = now;
    const long long sinceFirst = g_firstFrameTick > 0 ? (long long)(now - g_firstFrameTick) : -1;
    Log("present 失败 where=%s hr=0x%08X 累计=%lld 首帧后=%lldms app=%dx%d sw=%dx%d",
        where, (unsigned)hr, g_presentFailCount, sinceFirst,
        (int)g.w, (int)g.h, (int)g.swW, (int)g.swH);
}


// 待提示消息队列：native 各处的降级/回退事件推到这里，C# 轮询后复用 toast 显示
static std::mutex g_noticeLock;
static std::deque<std::string> g_notices;

void Notify(const std::string& text)
{
    if (text.empty())
    {
        return;
    }

    // 诊断：确认事件真的入队了（C# 侧取不到时靠这行区分"没入队"还是"没轮询"）
    Log("Notify 入队：%s", text.c_str());

    std::lock_guard<std::mutex> lock(g_noticeLock);
    // 最多积压 8 条，避免 UI 没轮询时无限增长
    while (g_notices.size() >= 8)
    {
        g_notices.pop_front();
    }
    g_notices.push_back(text);
}

// C# 轮询：取一条待提示消息（空 = 没有）。UTF-8 写入，返回 1 表示有消息。
// 必须 extern "C"：否则导出名会被 C++ 修饰（?ML_PollNotice@@...），
// C# 的 DllImport("ML_PollNotice") 找不到，EntryPointNotFoundException 被
// VideoSurface 静默吞掉 → 所有 native 提示都永远不显示。
extern "C" __declspec(dllexport) int ML_PollNotice(char* buf, int cap)
{
    if (!buf || cap <= 1)
    {
        return 0;
    }

    std::lock_guard<std::mutex> lock(g_noticeLock);
    if (g_notices.empty())
    {
        buf[0] = '\0';
        return 0;
    }

    const std::string next = g_notices.front();
    g_notices.pop_front();

    const int n = (int)next.size();
    const int copy = n < cap - 1 ? n : cap - 1;
    memcpy(buf, next.data(), (size_t)copy);
    buf[copy] = '\0';
    return 1;
}

static std::atomic<bool> g_renderPaused{false};   // 停流时置位：渲染线程立刻空转

static void RecordPresent()
{
    const double now = NowSeconds();
    auto& s = g_presentStats;
    if (!s.last)
    {
        s.start = s.last = now;
        return;
    }
    const double gapMs = (now - s.last) * 1000;
    s.last = now;
    ++s.frames;
    if (gapMs > s.longestMs) { s.longestMs = gapMs; }
    if (gapMs * g_renderThreadFps.load() > 1500) { ++s.late; }
    const double elapsed = now - s.start;
    if (elapsed >= 2.0)
    {
        Log("render-fps: %.1f fps（%d 帧 / %.0fms）gap avg=%.2fms max=%.2fms >1.5x=%d busy=%d",
            s.frames / elapsed, s.frames, elapsed * 1000, elapsed * 1000 / s.frames,
            s.longestMs, s.late, s.busy);
        s = {};
        s.start = s.last = now;
    }
}

void PresentFrame()
{
    // 交换链尺寸还是 0（窗口尚未完成布局）：不要 Present，
    // 否则每帧都是 DXGI_ERROR_WAS_STILL_DRAWING（PyroWave 首进会刷满失败计数）
    if (g.w < 2 || g.h < 2)
    {
        return;
    }

    // deviceLost 后或交换链/RTV 未就绪时绝不碰旧对象：等待新的 ML_Init 成功恢复。
    if (g.deviceLost.load() || !g.swap || !g.ctx || !g.rtv)
    {
        return;
    }

    // 停流中：不碰交换链/共享纹理，让渲染线程尽快退出（否则 join 会卡几秒）
    if (g_renderPaused.load())
    {
        return;
    }

    const double presentStart = NowSeconds();

    // 还没见到关键帧：解码输出是绿/灰块，别上屏；保持黑屏等 IDR
    if ((!g.sawKeyFrame.load() || (!g.hasFrame.load() && !g.hold)) && g.pyrowaveActive.load() != 2)
    {
        static bool loggedWait = false;
        if (!loggedWait)
        {
            loggedWait = true;
            Log("尚未收到可上屏的帧（key=%d hasFrame=%d hold=%d）：保持黑屏", g.sawKeyFrame.load() ? 1 : 0, g.hasFrame.load() ? 1 : 0, g.hold ? 1 : 0);
        }

        const float clearWait[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
        g.ctx->OMSetRenderTargets(1, &g.rtv, nullptr);
        g.ctx->ClearRenderTargetView(g.rtv, clearWait);
        g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
        g.swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
        HudDraw(g.swap, g.w, g.h);
        return;
    }
    D3D11_VIEWPORT vp = { 0, 0, (float)g.w, (float)g.h, 0, 1 };
    g.ctx->OMSetRenderTargets(1, &g.rtv, nullptr);
    g.ctx->RSSetViewports(1, &vp);
    g.ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    g.ctx->VSSetShader(g.vs, nullptr, 0);

    const int hdrFormat = g.hdrFormat.load();
    const int pyroMode = g.pyrowaveActive.load();
    // PyroWave 三平面：SDR 会话为归一化 R8（8-bit 锚点），HDR/10-bit 会话为归一化 R16（10-bit 锚点）。
    const int sampleKind = pyroMode == 2 ? (hdrFormat == 0 ? 0 : 2) : (g.copyTenBit ? 1 : 0);
    int colorFlags = pyroMode == 2 ? g.pyroColorFlags.load() : 0;
    if (colorFlags < 0)
        colorFlags = (hdrFormat == 1 || hdrFormat == 2 || hdrFormat == 3) ? 2 : 0;
    if (sampleKind != 2 && (hdrFormat == 1 || hdrFormat == 2))
        colorFlags |= 2; // HDR10/HLG 码流采用 BT.2020 非恒定亮度 YCbCr 矩阵
    if (!g.swapCb)
    {
        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = 16;
        bd.Usage = D3D11_USAGE_DEFAULT;
        bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        g.dev->CreateBuffer(&bd, nullptr, &g.swapCb);
    }
    if (g.swapCb)
    {
        const float params[4] = { pyroMode == 2 ? 1.0f : 0.0f, (float)hdrFormat,
                                  (float)sampleKind, (float)colorFlags };
        g.ctx->UpdateSubresource(g.swapCb, 0, nullptr, params, 0, 0);
        ID3D11Buffer* cbs[1] = { g.swapCb };
        g.ctx->PSSetConstantBuffers(0, 1, cbs);
    }

    if (pyroMode == 2 && g.psPyro && g.srvCb && g.srvCr)
    {
        // PyroWave GPU 三平面路径：Y / Cb / Cr 各自一张单通道纹理。
        // HDR 交换链下必须换 HDR 版 PS：三平面里是 SDR/HLG 编码值，
        // 用 SDR 版直接画到 PQ 交换链会整屏过曝（PyroWave + HDR 首进过曝的根因）。
        const bool usePyroHdr = g.hdrOutput && g.psPyroHdr;
        {
            // 诊断：记录本条路径的实际条件（一次运行就能判定是否走了 HDR 版 PS）
            static int diagKey = -1;
            const int key = (g.hdrOutput ? 100 : 0) + hdrFormat * 10 + (g.psPyroHdr ? 1 : 0);
            if (diagKey != key)
            {
                diagKey = key;
                Log("Pyro 渲染路径：hdrOutput=%d hdrFormat=%d psPyroHdr=%d → %s",
                    g.hdrOutput ? 1 : 0, hdrFormat, g.psPyroHdr ? 1 : 0,
                    usePyroHdr ? "PyroHdr" : "Pyro");
            }
        }
        if (usePyroHdr)
        {
            static int pyroHdrLogged = -1;
            if (pyroHdrLogged != hdrFormat)
            {
                pyroHdrLogged = hdrFormat;
                Log("PyroWave HDR 输出：PS=PyroHdr 内容格式=%d（0=SDR 1=HDR10 2=HLG）", hdrFormat);
            }
            g.ctx->PSSetShader(g.psPyroHdr, nullptr, 0);
        }
        else
        {
            g.ctx->PSSetShader(g.psPyro, nullptr, 0);
        }
        g.ctx->PSSetShaderResources(0, 1, &g.srvY);
        g.ctx->PSSetShaderResources(1, 1, &g.srvCb);
        g.ctx->PSSetShaderResources(2, 1, &g.srvCr);
        g.ctx->PSSetSamplers(0, 1, &g.samp);
        g.ctx->Draw(3, 0);
        g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
        HudDraw(g.swap, g.w, g.h);
    }
    else
    {
    // HDR 输出时按内容类型选 PS：
    //   内容 HDR（PQ/HLG）→ PQ 直出；内容 SDR → SDR→PQ 转换（否则会过曝）
    // hdrFormat 是本帧开头读取的快照，不再另存 hdrContent 原子（避免两原子错拍）。
    if (g.hdrOutput)
    {
        if ((hdrFormat == 1 || hdrFormat == 2) && g.psHdr) { g.ctx->PSSetShader(g.psHdr, nullptr, 0); }
        else if (g.psHdrFromSdr) { g.ctx->PSSetShader(g.psHdrFromSdr, nullptr, 0); }
        else { g.ctx->PSSetShader(g.ps, nullptr, 0); }
    }
    else
    {
        g.ctx->PSSetShader(g.ps, nullptr, 0);
    }
    g.ctx->PSSetShaderResources(0, 1, &g.srvY);
    g.ctx->PSSetShaderResources(1, 1, &g.srvUV);
    g.ctx->PSSetSamplers(0, 1, &g.samp);

    g.ctx->Draw(3, 0);
    g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
    HudDraw(g.swap, g.w, g.h);
    }

    // 关键：绝对不能用 Present(1, 0)。
    // 这个调用跑在 UI 线程（CompositionTarget.Rendering → ML_Frame → 这里），
    // 而窗口被遮挡 / 最小化 / 被置顶弹窗盖住 / 拖到屏幕外时，同步间隔 >0 的 Present
    // 会一直等垂直同步（DWM 不消费帧就不返回）—— 整条消息循环直接卡死，
    // 表现就是"串流画面卡住"，连弹窗都点不动。
    // 改成「一秒都不等」：忙或被遮挡就丢掉这一帧（反正渲染端本来只保留最后一帧）。
    const HRESULT phr = g.swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
    if (phr == DXGI_STATUS_OCCLUDED)
    {
        // FLIP_DISCARD 下 Present 后内容已被丢弃，不能重试同一个后台缓冲
        // （重放会显示未定义内容 → 不定时闪白）。被遮挡就直接丢这一帧。
        g_presentPending = false;
        g.lastPresentOk = false;
        LogPresentFail(phr, "present");
        return;
    }
    if (phr == DXGI_ERROR_WAS_STILL_DRAWING)
    {
        ++g_presentStats.busy;
        g_presentPending = g.pyrowaveActive.load() == 0;   // 仅 FFmpeg 路径由渲染线程重试
        LogPresentFail(phr, "present");
        static std::atomic<long long> skipped{ 0 };
        const long long n = skipped.fetch_add(1) + 1;
        g.lastPresentOk = false;
        if (n % 600 == 0 && PipeProbe())
        {
            Log("present 跳过累计 %lld（忙=上一帧未消费 / 被遮挡）", n);
        }
        return;
    }

    g.lastPresentMs = (NowSeconds() - presentStart) * 1000.0;

    if (FAILED(phr))
    {
        // 设备丢失（0x887A0005）之后所有 Present 都会失败，画面永久冻结：
        // 置标志让上层知道该重建 D3D 设备，而不是一直干等
        if (phr == DXGI_ERROR_DEVICE_REMOVED || phr == DXGI_ERROR_DEVICE_RESET)
        {
            if (!g.deviceLost.exchange(true))
            {
                Log("!!! D3D 设备丢失（hr=0x%08X），需要重建视频面", (unsigned)phr);
            }
            return;
        }

        static std::atomic<int> logged{ 0 };
        if (logged.fetch_add(1) < 3)
        {
            Log("Present 失败 hr=0x%08X（w=%d h=%d）", (unsigned)phr, g.w, g.h);
        }
        return;
    }

    g_presentPending = false;
    g.lastPresentOk = true;
    if (g.pyrowaveActive.load() == 0) { g.decoded++; }   // PyroWave 由解码单元计数
    RecordPresent();

    if (g_firstFrameTick == 0)
    {
        g_firstFrameTick = GetTickCount64();
        const uint64_t size = g.streamSize.load();
        Log("首帧上屏 t=%llu w=%dx%d stream=%dx%d", (unsigned long long)g_firstFrameTick, (int)g.w, (int)g.h, (int)(size >> 32), (int)size);
    }
}

static void PublishStreamSize(uint32_t width, uint32_t height)
{
    g.streamSize.store((uint64_t(width) << 32) | height);
}

void DrawFrame(AVFrame* frame)
{

    // 绿幕诊断：帧格式/关键帧/尺寸
    {
        static int lastFmt = -1;
        static int logged = 0;
        const int fmtNow = (int)frame->format;
        if (fmtNow != lastFmt || logged < 3)
        {
            lastFmt = fmtNow;
            logged++;
            Log("DrawFrame: fmt=%d %dx%d key=%d hdr=%d hdrFmt=%d copyW=%d copyH=%d",
                fmtNow, frame->width, frame->height,
                (frame->flags & AV_FRAME_FLAG_KEY) ? 1 : 0,
                g.hdrOutput ? 1 : 0, g.hdrFormat.load(), g.copyW, g.copyH);
        }
    }
    if (frame->width > 0 && frame->height > 0)
    {
        PublishStreamSize(frame->width, frame->height);
    }

    if (frame->format == AV_PIX_FMT_D3D11)
    {
        auto* tex = (ID3D11Texture2D*)frame->data[0];
        const int slice = (int)(intptr_t)frame->data[1];
        if (!tex)
        {
            return;
        }

        // 硬解纹理可能是 NV12（8-bit）或 P010（10-bit / HDR），按实际格式建 copyTex
        D3D11_TEXTURE2D_DESC desc = {};
        tex->GetDesc(&desc);
        const bool tenBit = (desc.Format == DXGI_FORMAT_P010 || desc.Format == DXGI_FORMAT_P016);

        // 用解码纹理的**实际尺寸**建 copyTex：DXVA 的 HEVC/AV1 纹理常按 128 对齐
        // （2560x1440 实际可能是 2560x1536）。拿 frame->width/height 建目标纹理会让
        // CopySubresourceRegion 尺寸不匹配而整块失败，copyTex 保持全 0 —— 全 0 NV12 = 绿。
        // 参考 moonlight-qt：Adjust AV1 surface alignment to match FFmpeg behavior
        const int texW = (int)desc.Width;
        const int texH = (int)desc.Height;
        // copyTex 按**显示尺寸**建（viewport/鼠标映射都用它），复制时用 srcBox
        // 限定到有效区域：源/目标尺寸一致才不会静默失败留全 0（绿），
        // 也不会把 128 对齐的 padding 画进画面（底部绿条 + 鼠标错位）。
        const int copyW = frame->width > 0 ? frame->width : texW;
        const int copyH = frame->height > 0 ? frame->height : texH;
        if (!EnsureCopyTexture(copyW, copyH, tenBit))
        {
            return;
        }

        D3D11_BOX srcBox = {};
        srcBox.right = (UINT)copyW;
        srcBox.bottom = (UINT)copyH;
        srcBox.back = 1;
        g.ctx->CopySubresourceRegion(g.copyTex, 0, 0, 0, 0, tex, (UINT)slice, &srcBox);

        static int lastCopySig = -1;
        const int copySig = (int)desc.Format * 1000 + texW + texH;
        if (lastCopySig != copySig)
        {
            lastCopySig = copySig;
            Log("copy 纹理：src=%dx%d(对齐) 有效=%dx%d fmt=%d slice=%d → copy=%dx%d",
                texW, texH, copyW, copyH, (int)desc.Format, slice, g.copyW, g.copyH);
        }

        PresentFrame();
        return;
    }

    // 软件解码出来的 YUV420P / NV12（AV1、软解 HEVC 8-bit），
    // 以及 10-bit 的 YUV420P10LE / P010LE（软解 HEVC Main10，内部按 P010 上传）。
    if (frame->format == AV_PIX_FMT_YUV420P || frame->format == AV_PIX_FMT_NV12 ||
        frame->format == AV_PIX_FMT_YUVJ420P || IsTenBitSoftFormat(frame->format))
    {
        if (UploadSoftwareFrame(frame))
        {
            if (g.pyrowaveActive.load() == 1)
            {
                // PyroWave 是帧内编码，成功上传即可显示，无需等待 FFmpeg 的 IDR 标志。
                g.sawKeyFrame = true;
                g.hasFrame = true;
            }
            PresentFrame();
        }
        else
        {
            static std::atomic<int> upFail{ 0 };
            if (upFail.fetch_add(1) < 5)
            {
                Log("软件帧上传失败：fmt=%d %dx%d", (int)frame->format, frame->width, frame->height);
            }
        }
        return;
    }

    {
        static std::atomic<int> fmtLog{ 0 };
        if (fmtLog.fetch_add(1) < 5)
        {
            Log("未处理的解码帧格式：fmt=%d %dx%d", (int)frame->format, frame->width, frame->height);
        }
    }
    g.hasFrame.store(true);
}

// 演示用"网络源"：按 fps 把访问单元推进队列
void FeedLoop(std::string path, double fps)
{
    std::vector<uint8_t> raw;
    if (!ReadWholeFile(path.c_str(), raw))
    {
        Log("feeder: 读文件失败 %s", path.c_str());
        return;
    }

    auto aus = SplitAccessUnits(raw);
    Log("feeder: %zu 个访问单元, fps=%.0f", aus.size(), fps);
    if (aus.empty())
    {
        return;
    }

    const double interval = 1.0 / fps;
    double next = NowSeconds();
    size_t i = 0;

    while (g.running)
    {
        double now = NowSeconds();
        if (now < next)
        {
            Sleep(1);
            continue;
        }
        next += interval;
        if (now - next > 0.5)
        {
            // 落后太多就重新对齐，避免追帧
            next = now + interval;
        }

        {
            std::lock_guard<std::mutex> lock(g.qmutex);
            g.queue.emplace_back(aus[i % aus.size()], false);   // 测试流：不标记关键帧
            g.pushed++;
            // 队列太深就丢最旧的，模拟实时流的背压
            while (g.queue.size() > 8)
            {
                g.queue.pop_front();
                g.dropped++;
            }
            g.queueDepth = (int)g.queue.size();
        }
        i++;
    }
}

} // namespace

extern "C" {

__declspec(dllexport) int ML_Init(void* device, void* context, void* swapChain, int w, int h)
{
    // 装一次崩溃兜底（写 dump + decoder.log），必须早于任何可能崩的路径
    static bool crashHandlerInstalled = false;
    if (!crashHandlerInstalled)
    {
        SetUnhandledExceptionFilter(CrashHandler);
        crashHandlerInstalled = true;
    }

    if (!device || !context || !swapChain)
    {
        Log("ML_Init 失败：参数为空 device=%p context=%p swapChain=%p", device, context, swapChain);
        StopPresentation("ML_Init 参数无效", false);
        return -1;
    }

    // 初始化完整成功前禁止呈现；失败则保持 deviceLost，等待下一次成功的 ML_Init 重置。
    g.deviceLost.store(true);
    g_presentPending = false;
    g.lastPresentOk = false;

    g.dev = (ID3D11Device*)device;
    g.ctx = (ID3D11DeviceContext*)context;
    g.swap = (IDXGISwapChain1*)swapChain;
    g.w = w;
    g.h = h;

    // 交换链可能被 HDR 固定尺寸接管，此时 g.w/g.h 必须是交换链的实际尺寸，
    // 否则 viewport 按窗口尺寸算 → 画面只画一部分（黑边/错位）。
    if (g.swap)
    {
        DXGI_SWAP_CHAIN_DESC1 swapDesc = {};
        if (SUCCEEDED(g.swap->GetDesc1(&swapDesc)) && swapDesc.Width >= 2 && swapDesc.Height >= 2)
        {
            g.w = (int)swapDesc.Width;
            g.h = (int)swapDesc.Height;
        }
    }

    // 解码在 MLC 视频回调线程做、上屏在 UI 线程做，两条线程都会碰 D3D11 上下文。
    // 打开多线程保护，让驱动自己加锁（否则会随机崩/花屏/设备丢失）。
    {
        ID3D11Multithread* mt = nullptr;
        if (SUCCEEDED(g.ctx->QueryInterface(__uuidof(ID3D11Multithread), (void**)&mt)) && mt)
        {
            mt->SetMultithreadProtected(TRUE);
            mt->Release();
            Log("D3D11 多线程保护已开启（解码线程 + UI 线程共用上下文）");
        }
        else
        {
            Log("!! 无法开启 D3D11 多线程保护（QueryInterface ID3D11Multithread 失败）");
        }
    }

    g.dev->AddRef();
    g.ctx->AddRef();
    g.swap->AddRef();

    if (!CreateRenderTarget())
    {
        Log("ML_Init 失败：RTV 创建失败，停止呈现并标记 deviceLost");
        StopPresentation("ML_Init RTV 创建失败", false);
        return -1;
    }
    if (!CreateShaders())
    {
        Log("ML_Init 失败：着色器创建失败");
        StopPresentation("ML_Init 着色器创建失败", false);
        return -1;
    }

    D3D11_SAMPLER_DESC sd = {};
    sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    const HRESULT hrSampler = g.dev->CreateSamplerState(&sd, &g.samp);
    if (FAILED(hrSampler))
    {
        Log("ML_Init 失败：采样器创建失败 hr=0x%08X", (unsigned)hrSampler);
        StopPresentation("ML_Init 采样器创建失败", false);
        return -1;
    }

    const AVCodec* codec = avcodec_find_decoder(AV_CODEC_ID_H264);
    if (!codec)
    {
        StopPresentation("ML_Init 找不到 H.264 解码器", false);
        return -10;
    }

    if (!OpenDecoder(AV_CODEC_ID_H264))
    {
        StopPresentation("ML_Init 打开解码器失败", false);
        return -12;
    }

    g.pkt = av_packet_alloc();
    g.frame = av_frame_alloc();
    g.hold = av_frame_alloc();
    if (!g.pkt || !g.frame)
    {
        StopPresentation("ML_Init 解码帧分配失败", false);
        return -16;
    }

    g_presentPending = false;
    g.lastPresentOk = true;
    g_pendingResizeW = g_pendingResizeH = 0;
    g_pendingResizeSince = 0;
    g.deviceLost.store(false);
    return 0;
}

// 设内容格式：0=SDR(BT.709)，1=HDR10/PQ，2=HLG，3=10-bit SDR(BT.2020 原色 + SDR 传输)。
// 3 是 Windows 主机 PyroWave 在"请求 HDR"时的实际契约（主机日志：
// encode color contract: colorspace=BT.2020/SDR, bitDepth=10, dynamicRange=1）：
// 值不是 PQ，按 PQ 直出会整屏过曝，必须走 SDR→PQ 转换。
__declspec(dllexport) int ML_SetHdrContent(int mode)
{
    const int next = (mode < 0 || mode > 3) ? 0 : mode;
    const int previous = g.hdrFormat.exchange(next);
    if (previous != next)
    {
        Log("ML_SetHdrContent: %d（内容%s）", next,
            next == 1 ? "HDR10/PQ" : next == 2 ? "HLG" :
            next == 3 ? "10bit SDR/BT.2020" : "SDR");
    }
    return 0;
}

    // 当前内容 HDR 格式：0=SDR 1=HDR10/PQ 2=HLG（性能浮窗显示用）
__declspec(dllexport) int ML_GetHdrFormat(void)
{
    return g.hdrFormat.load();
}

extern "C" __declspec(dllexport) int ML_GetHdrOutput(void)
{
    return g.hdrOutput ? 1 : 0;
}

extern "C" __declspec(dllexport) void ML_SetPyroColorFlags(int flags)
{
    // 只保留 full-range 与 matrix2020 两位；负值恢复默认推断。
    g.pyroColorFlags.store(flags < 0 ? -1 : (flags & 3));
}

extern "C" __declspec(dllexport) int ML_GetPyroColorFlags(void)
{
    return g.pyroColorFlags.load();
}

// D3D 设备是否已丢失（丢了之后 Present 全部失败，上层应重建视频面）
__declspec(dllexport) int ML_IsDeviceLost(void)
{
    return g.deviceLost.load() ? 1 : 0;
}

// 设 HDR 输出：1 = 10-bit 交换链 + BT.2020/PQ；0 = 8-bit SDR。
// 串流窗口是复用的，交换链格式必须跟着变，否则 SDR 内容会画到 10-bit HDR 交换链上（黑屏/错色）。
__declspec(dllexport) int ML_SetHdrOutput(int enabled)
{
    const bool wantHdr = enabled != 0;

    if (!g_host.swap)
    {
        // composition 的交换链由外部创建/管理。宿主设备为空时绝不能调用 CreateHostSwapChain 重建。
        if (!g_host.dev && g.swap)
        {
            std::unique_lock<std::mutex> lock;
            if (!TryLockRendererForSwap(lock))
            {
                Log("ML_SetHdrOutput: %d（渲染线程正忙，composition 输出保持原状态）", enabled);
                return wantHdr ? -1 : 0;
            }
            g_hdrDowngraded = false;
            g.hdrOutput = false;
            Log("ML_SetHdrOutput: %d（composition 交换链由外部管理，不重建宿主输出；仅 SDR）", enabled);
            return wantHdr ? -1 : 0;
        }

        g_hdrDowngraded = false;
        g.hdrOutput = wantHdr;
        Log("ML_SetHdrOutput: %d（%s）窗口未创建，下次按此格式建", enabled,
            wantHdr ? "10-bit + BT.2020/PQ" : "8-bit SDR");
        return 0;
    }

    // 只有活跃宿主交换链才受旧 deviceLost 阻挡；窗口未创建/无交换链时仍可记录下次创建格式，
    // 待新的 ML_Init 完整成功清除 deviceLost 后生效。
    if (g.deviceLost.load())
    {
        Log("ML_SetHdrOutput: %d（deviceLost 已置位，等待新的 ML_Init 成功重置）", enabled);
        return -1;
    }

    // 重建/切换期间与渲染线程及 PyroWave 解码线程串行；用 TryLockRendererForSwap 防 UI 死锁。
    std::unique_lock<std::mutex> lock;
    if (!TryLockRendererForSwap(lock))
    {
        Log("ML_SetHdrOutput: %d（渲染线程正忙，放弃本次交换链切换以避免死锁）", enabled);
        return -1;
    }
    if (g.deviceLost.load())
    {
        Log("ML_SetHdrOutput: %d（deviceLost 已置位，等待新的 ML_Init 成功重置）", enabled);
        return -1;
    }
    g_hdrDowngraded = false;

    if (!g_host.swap || !CanRebuildHostSwapChain())
    {
        Log("ML_SetHdrOutput: %d（宿主设备/窗口/上下文不可用，拒绝重建交换链）", enabled);
        return -1;
    }

    if (wantHdr && !TargetSupportsHdrOutput())
    {
        Log("ML_SetHdrOutput: 目标显示输出未启用 HDR10/PQ，回到 8-bit SDR");
        g.hdrOutput = false;
        g_hdrDowngraded = true;
    }
    else
    {
        g.hdrOutput = wantHdr;
    }

    // 不信标志，直接看交换链实际格式：标志和格式可能不同步
    // （窗口复用 + 之前重建过时会这样，结果是 SDR 内容画到 10-bit 交换链上黑屏）
    DXGI_SWAP_CHAIN_DESC1 desc = {};
    if (FAILED(g_host.swap->GetDesc1(&desc)))
    {
        Log("ML_SetHdrOutput: 读取当前交换链格式失败，停止呈现");
        StopPresentation("ML_SetHdrOutput GetDesc1 失败", true);
        return -1;
    }
    const bool currentHdr = desc.Format == DXGI_FORMAT_R10G10B10A2_UNORM;

    if (currentHdr == g.hdrOutput)
    {
        Log("ML_SetHdrOutput: %d（已经是 %s，无需重建）", enabled, g.hdrOutput ? "10-bit HDR" : "8-bit SDR");
        return g_hdrDowngraded ? 1 : 0;
    }

    Log("ML_SetHdrOutput: %d（%s）→ 重建交换链", enabled, wantHdr ? "10-bit + BT.2020/PQ" : "8-bit SDR");

    // SDR 以真实窗口/视频区尺寸为准；HDR 仍由 TargetSwapSize 按固定尺寸防白闪。
    RECT client = {};
    int targetW = g_host.w;
    int targetH = g_host.h;
    if (GetClientRect(g_host.child, &client) && client.right >= 2 && client.bottom >= 2)
    {
        targetW = client.right;
        targetH = client.bottom;
    }

    if (!RebuildHostSwapChain(targetW, targetH, "HDR 输出切换"))
    {
        Log("HDR 切换：交换链重建失败，呈现已停止并标记 deviceLost");
        return -1;
    }

    Log("交换链已重建：%s（实际 %dx%d%s）", g.hdrOutput ? "10-bit HDR" : "8-bit SDR",
        g.w, g.h, g_hdrDowngraded ? "，已降级 SDR" : "");
    return g_hdrDowngraded ? 1 : 0;
}

// mlsession 在视频协商（setup 回调）里调它切编码器。
// 参数用 MLC 的 VIDEO_FORMAT_* 值：H264=0x0001，H265=0x0100，H265_MAIN10=0x0200，AV1_MAIN8=0x1000。
// Main10 解到 P010；HDR 输出和 SDR 输出共用同一条管线。
__declspec(dllexport) int ML_SetVideoFormat(int mlcFormat)
{
    // 还没 ML_Init（比如控制台探针不建 D3D 设备）时，只报告不切换
    if (!g.dev || !g.ctx)
    {
        Log("ML_SetVideoFormat：还没有 D3D 设备，跳过解码器切换");
        return -3;
    }

    AVCodecID want;
    bool hardware = true;

    switch (mlcFormat)
    {
    case 0x0001:
        want = AV_CODEC_ID_H264;
        break;
    case 0x0100:
    case 0x0200:
        want = AV_CODEC_ID_HEVC;
        break;
    case 0x1000:
        want = AV_CODEC_ID_AV1;
        break;   // 硬解优先（av1_d3d11va），设备不支持时下面回退软解
    default:
        Log("ML_SetVideoFormat：不认识的格式 0x%X", mlcFormat);
        return -2;
    }

    if (g.dec && g.codecId == want && g.mlcFormat == mlcFormat)
    {
        // 重连复用同一个解码器：必须丢掉上一会话的参考帧(DPB)，
        // 否则新流的 IDR 会与旧 poc/frame_num 冲突，解出全 0 帧（绿）。
        avcodec_flush_buffers(g.dec);
        g.sawKeyFrame.store(false);
        g.hasFrame.store(false);
        return 0; // 已经是这个编码器
    }

    std::lock_guard<std::mutex> decodeLock(g.decodeLock);
    g.sawKeyFrame.store(false);
    g.hasFrame.store(false);   // 换解码器后旧参考帧作废，重新等 IDR
    bool ok = OpenDecoder(want, hardware);

    // 硬解失败：AV1 回退软解；其它编码器也尽量回退，别让整场会话直接黑屏
    if (!ok && hardware)
    {
        const char* codecName = want == AV_CODEC_ID_AV1 ? "AV1" :
                                want == AV_CODEC_ID_HEVC ? "HEVC" : "H.264";
        Log("%s 硬解不可用，回退软解", codecName);
        Notify(std::string(codecName) + " 硬件解码器不可用，本次串流使用软件解码");
        ok = OpenDecoder(want, false);
    }
    if (ok)
    {
        // 换解码器后必须等关键帧，否则画面会一直停住直到主机周期 IDR
        RequestIdrSoon();
    }

    return ok ? 0 : -1;
}

// 从队列里把包解出来（调用方必须持 decodeLock）。
// 解出的帧只保留最后一帧到 g.hold，由 ML_Frame 负责上屏。
// 解码放在 MLC 的视频回调线程做（和官方客户端一致），UI 线程只 Present：
// 否则 60Hz 的 UI 节流会让 MLC 的包序号窗口跑在前面，IDR 补发包被当成"落后"拒收。
bool DecodeQueuedPacketsLocked()
{
    if (!g.dec || !g.pkt || !g.frame)
    {
        return false;
    }

    const double t0 = NowSeconds();
    bool decoded = false;

    for (;;)
    {
        // 单次最多解码 12ms，剩下的包留给下一次回调，避免把网络线程堵死
        if (NowSeconds() - t0 > 0.012)
        {
            break;
        }

        std::vector<uint8_t> au;
        bool isKey = false;
        {
            std::lock_guard<std::mutex> lock(g.qmutex);
            if (g.queue.empty())
            {
                break;
            }
            au = std::move(g.queue.front().first);
            isKey = g.queue.front().second;
            g.queue.pop_front();
            g.queueDepth = (int)g.queue.size();
        }

        av_packet_unref(g.pkt);
        if (av_new_packet(g.pkt, (int)au.size()) < 0)
        {
            break;
        }
        memcpy(g.pkt->data, au.data(), au.size());
        g.pkt->flags = isKey ? AV_PKT_FLAG_KEY : 0;
        // 没见过关键帧时，P/B 帧解出来就是绿/灰块：直接丢掉，等 IDR
        if (!g.sawKeyFrame.load() && (g.pkt->flags & AV_PKT_FLAG_KEY) == 0)
        {
            static std::atomic<long long> droppedBeforeIdr{0};
            const long long n = droppedBeforeIdr.fetch_add(1) + 1;
            if (n == 1 || n % 200 == 0)
            {
                Log("等待关键帧：已丢弃 %lld 个非关键帧包", (long long)n);
            }
            continue;
        }

        const int sendRet = avcodec_send_packet(g.dec, g.pkt);

        // 只有真正喂进解码器才算「有关键帧」：send 失败时解出的绿帧不能被放行
        if (sendRet >= 0 && (g.pkt->flags & AV_PKT_FLAG_KEY) != 0 && !g.sawKeyFrame.load())
        {
            g.sawKeyFrame.store(true);
            Log("收到关键帧，恢复上屏");
        }
        else if (sendRet < 0 && sendRet != AVERROR(EAGAIN))
        {
            static std::atomic<int> sendErr{ 0 };
            if (sendErr.fetch_add(1) < 5)
            {
                Log("!! send_packet 失败 %d（codec=%d key=%d）", sendRet, (int)g.codecId,
                    (g.pkt->flags & AV_PKT_FLAG_KEY) ? 1 : 0);
            }
        }

        // 解码器缓冲满时 send 返回 EAGAIN，这一包并没有被消费：先取干净再重送一次
        if (sendRet == AVERROR(EAGAIN))
        {
            while (avcodec_receive_frame(g.dec, g.frame) == 0)
            {
                if (g.hold)
                {
                    av_frame_unref(g.hold);
                    av_frame_ref(g.hold, g.frame);
                }
                av_frame_unref(g.frame);
                decoded = true;
            }
            avcodec_send_packet(g.dec, g.pkt);
        }

        int ret = 0;
        while ((ret = avcodec_receive_frame(g.dec, g.frame)) == 0)
        {
            if (g.hold)
            {
                av_frame_unref(g.hold);
                av_frame_ref(g.hold, g.frame);
            }
            av_frame_unref(g.frame);
            decoded = true;
        }
    }

    return decoded;
}

// 真实串流时，这个函数就是 moonlight-common-c 的解码回调。
// 在这里立刻解码（而不是排进队列等 UI 线程拍），和官方客户端结构一致。
__declspec(dllexport) void ML_PushPacketEx(const void* data, int len, int isKey);   // 定义在下方

__declspec(dllexport) void ML_PushPacket(const void* data, int len)
{
    ML_PushPacketEx(data, len, 0);
}

// isKey：由 session 侧根据 DECODE_UNIT.frameType 给出（1 = IDR）
__declspec(dllexport) void ML_PushPacketEx(const void* data, int len, int isKey)
{
    if (!data || len <= 0)
    {
        return;
    }

    {
        std::lock_guard<std::mutex> lock(g.qmutex);
        g.queue.emplace_back(std::vector<uint8_t>((const uint8_t*)data, (const uint8_t*)data + len), isKey != 0);
        g.pushed++;
        // 只有解码严重落后（>32 帧）才丢最旧的，正常情况都给解码器
        while (g.queue.size() > 32)
        {
            g.queue.pop_front();
            g.dropped++;
        }
        g.queueDepth = (int)g.queue.size();
    }

    {
        std::lock_guard<std::mutex> decodeLock(g.decodeLock);
        DecodeQueuedPacketsLocked();
    }

    if (g.pushed % 120 == 0)
    {
        if (PipeProbe())
        {
            Log("push=%llu dropped=%llu queue=%d", (unsigned long long)g.pushed, (unsigned long long)g.dropped, (int)g.queueDepth);
        }
    }
}

__declspec(dllexport) int ML_StartFile(const char* path, double fps)
{
    if (g.running)
    {
        return 0;
    }
    g.running = true;
    g.feeder = std::thread(FeedLoop, std::string(path), fps);
    return 0;
}

// 切到真串流前先停掉演示用的"文件喂包"线程；解码器不动，后面照样 ML_Frame
__declspec(dllexport) void ML_StopFile(void)
{
    g.running = false;
    if (g.feeder.joinable())
    {
        g.feeder.join();
    }

    std::lock_guard<std::mutex> lock(g.qmutex);
    g.queue.clear();
    g.queueDepth = 0;
}

// 尺寸稳定后才真正 ResizeBuffers（防抖，由 ML_Frame 驱动；定义在 ML_Resize 附近）
static void ApplyPendingResize();

__declspec(dllexport) int ML_Frame(void)
{
    ApplyPendingResize();

    {
        static std::atomic<uint64_t> frameTick{ 0 };
        const uint64_t n = ++frameTick;
        if (n % 120 == 0)
        {
            // 无条件打一条：判断 Render 到底有没有进到 native 这一层
            Log("frame=%llu queue=%d dec=%d", (unsigned long long)n, (int)g.queueDepth, g.dec ? 1 : 0);
        }
    }
    {
    // PyroWave submits directly; still run ApplyPendingResize above on every tick.
    if (g.pyrowaveActive.load() != 0 || g_renderPaused.load()) { return 0; }
    std::lock_guard<std::mutex> decodeLock(g.decodeLock);
    if (!g.dec || !g.pkt || !g.frame)
    {
        return 0;
    }

    // 上一帧还没被 DWM 消费（窗口被遮挡/置顶弹窗盖住）：先重试 Present，
    // 成功之前不解码新帧 —— 否则每拍都丢帧，画面就一直定格。
    // 非 PyroWave 才由渲染线程补救 Present：PyroWave 的 Present 由解码线程发起，
    // 在这里再补一次会重复计数（设定 100 显示 170）。
    if (g_presentPending && g.swap && g.pyrowaveActive.load() == 0)
    {
        const HRESULT r = g.swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
        if (r == DXGI_ERROR_WAS_STILL_DRAWING)
        {
            ++g_presentStats.busy;
            LogPresentFail(r, "retry");
            return 0;
        }
        if (r == DXGI_STATUS_OCCLUDED)
        {
            // Discard 语义下不能重放已丢弃的内容，直接放弃
            g_presentPending = false;
        }
        else if (SUCCEEDED(r))
        {
            g_presentPending = false;
            g.lastPresentOk = true;
            RecordPresent();
            if (g.pyrowaveActive.load() == 0) { g.decoded++; }   // PyroWave 由解码单元计数
        }
        else
        {
            g_presentPending = false;
        }
    }

    const double t0 = NowSeconds();
    // 解码已经在网络回调线程（ML_PushPacket）里完成，这里只做兜底：
    // 正常情况下队列已空、返回 false，但 g.hold 里有待上屏的最新帧。
    bool decoded = DecodeQueuedPacketsLocked();
#if 0
    bool decodedUnused = false;

    for (;;)
    {
        // 一次渲染最多花 8ms 解码，剩下的留给下一个 tick，别把 UI 线程堵住
        if (NowSeconds() - t0 > 0.008)
        {
            break;
        }

        std::vector<uint8_t> au;
        bool isKey = false;
        {
            std::lock_guard<std::mutex> lock(g.qmutex);
            if (g.queue.empty())
            {
                break;
            }
            au = std::move(g.queue.front().first);
            isKey = g.queue.front().second;
            g.queue.pop_front();
            g.queueDepth = (int)g.queue.size();
        }

        av_packet_unref(g.pkt);
        if (av_new_packet(g.pkt, (int)au.size()) < 0)
        {
            break;
        }
        memcpy(g.pkt->data, au.data(), au.size());
        // 没见过关键帧时，P/B 帧解出来就是绿/灰块：直接丢掉，等 IDR
        if (!g.sawKeyFrame.load() && (g.pkt->flags & AV_PKT_FLAG_KEY) == 0)
        {
            static std::atomic<long long> droppedBeforeIdr{0};
            const long long n = droppedBeforeIdr.fetch_add(1) + 1;
            if (n == 1 || n % 200 == 0)
            {
                Log("等待关键帧：已丢弃 %lld 个非关键帧包", (long long)n);
            }
            continue;
        }

        const int sendRet = avcodec_send_packet(g.dec, g.pkt);

        // 只有真正喂进解码器才算「有关键帧」：send 失败时解出的绿帧不能被放行
        if (sendRet >= 0 && (g.pkt->flags & AV_PKT_FLAG_KEY) != 0 && !g.sawKeyFrame.load())
        {
            g.sawKeyFrame.store(true);
            Log("收到关键帧，恢复上屏");
        }
        else if (sendRet < 0 && sendRet != AVERROR(EAGAIN))
        {
            static std::atomic<int> sendErr{ 0 };
            if (sendErr.fetch_add(1) < 5)
            {
                Log("!! send_packet 失败 %d（codec=%d key=%d）", sendRet, (int)g.codecId,
                    (g.pkt->flags & AV_PKT_FLAG_KEY) ? 1 : 0);
            }
        }

        // 解码器缓冲满时 send 会返回 EAGAIN，而这一包并没有被消费。
        // 以前直接忽略就等于丢了整帧（丢到 IDR 的话画面会一直停在上一帧，
        // 直到主机下一帧关键帧才恢复）。这里先取干净再重送一次。
        if (sendRet == AVERROR(EAGAIN))
        {
            while (avcodec_receive_frame(g.dec, g.frame) == 0)
            {
                if (g.hold)
                {
                    av_frame_unref(g.hold);
                    av_frame_ref(g.hold, g.frame);
                }
                av_frame_unref(g.frame);
                decoded = true;
            }
            avcodec_send_packet(g.dec, g.pkt);
        }

        {
            static std::atomic<uint64_t> sendTick{ 0 };
            if (++sendTick % 120 == 0)
            {
                if (PipeProbe()) Log("send=%d packets=%llu queue=%d", sendRet, (unsigned long long)sendTick, (int)g.queueDepth);
            }
        }

        int ret = 0;
        while ((ret = avcodec_receive_frame(g.dec, g.frame)) == 0)
        {
            // 只保留最后一帧：队列里还有帧时，中间帧没必要上屏（一轮只上屏一次就够）
            if (g.hold)
            {
                av_frame_unref(g.hold);
                av_frame_ref(g.hold, g.frame);
            }

            av_frame_unref(g.frame);
            decoded = true;
        }
    }
#endif

    // 卡顿取证：还有包排队、却一直解不出帧 → 问题在解码/上屏这一侧（不是网络）
    {
        static std::atomic<double> lastFrameSec{ 0.0 };
        static std::atomic<double> lastWarnSec{ 0.0 };
        const double now = NowSeconds();
        if (decoded)
        {
            lastFrameSec.store(now);
        }
        else if (g.queueDepth > 0)
        {
            const double last = lastFrameSec.load();
            if (last > 0.0 && now - last > 3.0 && now - lastWarnSec.load() > 5.0)
            {
                lastWarnSec.store(now);
                Log("!! 解码停滞：%.1f 秒没解出帧（队列 %d / 已推 %lld / 已丢 %lld）",
                    now - last, (int)g.queueDepth,
                    (long long)g.pushed.load(), (long long)g.dropped.load());
            }
        }
    }

    // 上屏取证：解码还在跑、但 Present 连续被跳过（遮挡/忙）超过 2 秒
    {
        static std::atomic<double> lastOkSec{ 0.0 };
        static std::atomic<double> lastWarnSec{ 0.0 };
        const double nowOk = NowSeconds();
        if (g.lastPresentOk.load())
        {
            lastOkSec.store(nowOk);
        }
        else if (decoded)
        {
            const double lastOk = lastOkSec.load();
            if (lastOk > 0.0 && nowOk - lastOk > 2.0 && nowOk - lastWarnSec.load() > 5.0)
            {
                lastWarnSec.store(nowOk);
                Log("!! 上屏停滞：%.1f 秒没能真正 Present（遮挡/忙跳过），解码仍在进行", nowOk - lastOk);
            }
        }
    }

    // 解码在网络线程做完，这里只要 g.hold 里有帧就上屏（decoded 常常是 false）
    bool drew = false;
    if (g.hold && g.hold->data[0])
    {
        static std::atomic<uint64_t> drawTick{ 0 };
        const uint64_t dn = ++drawTick;
        DrawFrame(g.hold);
        drew = true;
        if (dn % 120 == 0)
        {
            Log("present: dn=%llu key=%d hdr=%d hdrFmt=%d copy=%dx%d",
                (unsigned long long)dn, g.sawKeyFrame.load() ? 1 : 0,
                g.hdrOutput ? 1 : 0, g.hdrFormat.load(), g.copyW, g.copyH);
            // 无条件打一条：软解不出画面时用它区分"没到上屏这一层"还是"上传/格式不对"
            Log("draw=%llu queue=%d fmt=%d %dx%d",
                (unsigned long long)dn, (int)g.queueDepth,
                (int)g.hold->format, g.hold->width, g.hold->height);
        }
        av_frame_unref(g.hold);
    }

    if (drew)
    {
        // 这一 tick 里真正把一帧送上屏花的时间
        g.lastFrameLatencyMs = (NowSeconds() - t0) * 1000.0;
    }
    return drew ? 1 : 0;
    }
}

// ML_Resize 只登记目标尺寸；这里在尺寸稳定 150ms 后真正执行一次（失败则走统一宿主重建）。
static void ApplyPendingResize()
{
    if (g_pendingResizeW <= 0 || g_pendingResizeH <= 0 || !g.swap)
    {
        return;
    }

    if (g.deviceLost.load())
    {
        g_pendingResizeW = g_pendingResizeH = 0;
        return;
    }

    const int w = g_pendingResizeW;
    const int h = g_pendingResizeH;
    if (w == g.w && h == g.h)
    {
        g_pendingResizeW = g_pendingResizeH = 0;
        return;
    }

    // 尺寸还在变化（窗口动画中）就别动交换链
    if (GetTickCount64() - g_pendingResizeSince < 150)
    {
        return;
    }

    g_pendingResizeW = g_pendingResizeH = 0;

    std::lock_guard<std::mutex> lock(g.decodeLock);
    if (g.deviceLost.load() || !g.swap || !g.ctx)
    {
        return;
    }
    // 进入实际 resize（已在 decodeLock 内、任何释放/格式修改之前）先记录原始输出语义。
    // 运行中的 HDR 流主机持续发送 PQ/HLG 码值，SDR shader 不做 tone map，不能静默降级成 SDR 继续上屏。
    const bool resizeWasHdr = g.hdrOutput;
    // 必须用交换链**实际**格式去 resize：HDR 是 R10G10B10A2，
    // 之前硬编码 B8G8R8A8 会让 ResizeBuffers 直接失败（窗口↔全屏切换尺寸不跟、HDR 色彩空间失效发灰）。
    // 对齐 moonlight-qt：传 DXGI_FORMAT_UNKNOWN 表示“沿用现有格式”，
    // 不会因为格式写错而失败（HDR 是 R10G10B10A2）。
    DXGI_SWAP_CHAIN_DESC1 swapDesc = {};
    DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
    if (SUCCEEDED(g.swap->GetDesc1(&swapDesc)))
    {
        format = swapDesc.Format;   // 只用于日志
    }

    g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
    if (g.rtv) { g.rtv->Release(); g.rtv = nullptr; }
    g.ctx->Flush();

    const HRESULT hr = g.swap->ResizeBuffers(0, (UINT)w, (UINT)h, DXGI_FORMAT_UNKNOWN, 0);
    if (SUCCEEDED(hr))
    {
        // 成功也必须回读实际尺寸，不能把请求值当作交换链真实尺寸。
        DXGI_SWAP_CHAIN_DESC1 actualDesc = {};
        if (FAILED(g.swap->GetDesc1(&actualDesc)) || actualDesc.Width < 2 || actualDesc.Height < 2)
        {
            Log("交换链 resize 成功但读取实际尺寸失败（目标 %dx%d fmt=%d）", w, h, (int)format);
            StopPresentation("resize 后读取实际尺寸失败", g_host.swap != nullptr);
            return;
        }
        g.w = (int)actualDesc.Width;
        g.h = (int)actualDesc.Height;

        if (!CreateRenderTarget())
        {
            Log("交换链 resize 后 RTV 重建失败（实际 %dx%d fmt=%d）", g.w, g.h, (int)actualDesc.Format);
            StopPresentation("resize 后 RTV 重建失败", g_host.swap != nullptr);
            return;
        }

        // resize 之后重设 HDR 色彩空间：否则全屏会发灰（窗口模式正常）。
        // 运行中原为 HDR：主机仍在发送 PQ/HLG 码值，SDR shader 又不做 tone map；
        // 重设失败绝不能降级重建 SDR 后继续提交，直接安全停呈并标记 deviceLost。
        if (g.hdrOutput && !ApplyHostHdrColorSpace())
        {
            Log("交换链 resize 后 PQ 色彩空间重设失败（实际 %dx%d，原 HDR=%d）：运行中禁止降级 SDR，停止呈现并标记 deviceLost",
                g.w, g.h, resizeWasHdr ? 1 : 0);
            StopPresentation("resize 后 HDR PQ 重设失败（运行中禁止降级 SDR）", g_host.swap != nullptr);
            return;
        }

        // resize 之后立刻把**现有画面**重绘一帧：重排瞬间窗口已有有效内容，
        // 不会出现一帧空/白/黑（清黑只能把白闪换成黑闪，治标不治本）。
        // GPU PyroWave 的纹理可能正在由 Vulkan 写入，等解码线程同步后上屏。
        if (g.pyrowaveActive.load() != 2 && g.rtv && g.ctx)
        {
            if (g.copyTex && g.srvY)
            {
                PresentFrame();
            }
            else
            {
                const float clear[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
                g.ctx->OMSetRenderTargets(1, &g.rtv, nullptr);
                g.ctx->ClearRenderTargetView(g.rtv, clear);
                g.swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
            }
        }
        Log("交换链 resize：%dx%d fmt=%d hdr=%d", g.w, g.h, (int)actualDesc.Format, g.hdrOutput ? 1 : 0);
        return;
    }

    // 兜底：整条重建（统一入口会重新释放旧引用、CreateHostSwapChain、AddRef 绑定 g.swap、建 RTV 并回读实际尺寸）。
    Log("交换链 resize 失败 hr=0x%08X（%dx%d fmt=%d），重建交换链",
        (unsigned)hr, w, h, (int)format);

    if (!CanRebuildHostSwapChain())
    {
        Log("交换链 resize 失败：composition（g_host.dev 为空）不可重建宿主交换链，停止呈现");
        StopPresentation("resize 失败且无宿主可重建", false);
        return;
    }
    if (!RebuildHostSwapChain(w, h, "resize 失败重建"))
    {
        Log("交换链 resize 失败后的统一重建失败，呈现保持停止并标记 deviceLost");
        return;
    }
    // 原为 HDR 的活跃流若重建结果已降级为 SDR：主机仍在发送 PQ/HLG，SDR shader 无 tone map。
    // 不进入重绘/PresentFrame，立即停止呈现并标记 deviceLost，等待新的 ML_Init/会话。
    if (resizeWasHdr && !g.hdrOutput)
    {
        Log("交换链 resize 失败重建后变成 8-bit SDR（原 HDR=1）：运行中禁止降级继续输出 PQ/HLG，停止呈现并标记 deviceLost");
        StopPresentation("resize 重建由 HDR 变为 SDR（运行中禁止降级）", g_host.swap != nullptr);
        return;
    }
    Log("交换链 resize 失败后已重建：实际 %dx%d hdr=%d downgraded=%d",
        g.w, g.h, g.hdrOutput ? 1 : 0, g_hdrDowngraded ? 1 : 0);
}

// 亮度探针与 HDR 能力判断共用同一输出选择：有真实宿主窗口就查它当前所在输出；
// 只有没有宿主窗口的探针/待建路径才退回枚举第一个可用输出。
static bool QueryHostOutputDesc1(DXGI_OUTPUT_DESC1* outDesc)
{
    if (!outDesc) return false;

    HWND host = g_host.child;
    HMONITOR target = nullptr;
    if (host)
    {
        target = MonitorFromWindow(host, MONITOR_DEFAULTTONEAREST);
        if (!target) return false;
    }

    IDXGIFactory1* factory = nullptr;
    if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), (void**)&factory)) || !factory)
    {
        return false;
    }

    bool found = false;
    for (UINT ai = 0; !found; ++ai)
    {
        IDXGIAdapter1* adapter = nullptr;
        if (factory->EnumAdapters1(ai, &adapter) == DXGI_ERROR_NOT_FOUND || !adapter)
        {
            break;
        }

        for (UINT oi = 0; !found; ++oi)
        {
            IDXGIOutput* output = nullptr;
            if (adapter->EnumOutputs(oi, &output) == DXGI_ERROR_NOT_FOUND || !output)
            {
                break;
            }

            IDXGIOutput6* out6 = nullptr;
            if (SUCCEEDED(output->QueryInterface(__uuidof(IDXGIOutput6), (void**)&out6)) && out6)
            {
                DXGI_OUTPUT_DESC1 desc = {};
                if (SUCCEEDED(out6->GetDesc1(&desc)) && (!target || desc.Monitor == target))
                {
                    *outDesc = desc;
                    found = true;
                }
                out6->Release();
            }
            output->Release();
        }
        adapter->Release();
    }
    factory->Release();
    return found;
}

// 查询真实串流窗口所在显示的 HDR 亮度能力，供 launch 时上报给主机做亮度校准。
// Sunshine 用 launch 的 maxBrightness/minBrightness/maxAverageBrightness 设置 HDR 亮度目标；
// 不传会退回 safe_defaults（1000/0.001/1000 nits），显示器峰值不匹配时画面发灰/偏暗。
extern "C" __declspec(dllexport) int ML_GetMonitorHdrNits(float* maxNits, float* minNits, float* maxFullNits)
{
    if (!maxNits || !minNits || !maxFullNits)
    {
        return 0;
    }

    DXGI_OUTPUT_DESC1 desc = {};
    if (!QueryHostOutputDesc1(&desc))
    {
        return 0;
    }
    *maxNits = desc.MaxLuminance;
    *minNits = desc.MinLuminance;
    *maxFullNits = desc.MaxFullFrameLuminance;
    return 1;
}

// ---- 渲染线程（把 ML_Frame 从 WinUI UI 线程搬到专用线程，稳定泵帧）----
// 背景：Win32 串流窗口是隐藏的，CompositionTarget.Rendering 不来送帧，
// 原先靠 UI 线程 8ms 定时器兜底，但 UI 线程还要跑 XAML/面板/日志，
// 实测被拖到 ~11.8ms/帧（≈85fps），100fps 串流跑不满。
static std::thread g_renderThread;
static std::atomic<bool> g_renderThreadRun{ false };

// 停流时置位：渲染线程立刻空转返回，避免 join 卡在 Present/共享纹理等贵路径上


// PyroWave 的 GPU 路径不走 DrawFrame：这里补一个帧计数入口，
// 否则 ML_Stats 的 decoded 不增长 → MS_Perf fps 恒 0 → UI 的 _firstFrameShown 永不置位
// → 断线看门狗整条失效（表现：PyroWave 断连后无遮罩、不重连、干等）。
extern "C" __declspec(dllexport) void ML_ReportDecodedFrame(void)
{
    g.decoded++;   // 无条件：调用方就是 PyroWave 路径（pyrowaveActive==2），加 ==0 判断会让 fps 恒 0
}

extern "C" __declspec(dllexport) void ML_SetRenderPaused(int paused)
{
    g_renderPaused.store(paused != 0);
}

static void RenderThreadProc()
{
    timeBeginPeriod(1);
    using clock = std::chrono::steady_clock;
    FrameTimer timer;

    auto next = clock::now();
    while (g_renderThreadRun.load(std::memory_order_relaxed))
    {
        int fps = g_renderThreadFps.load(std::memory_order_relaxed);
        if (fps < 30) { fps = 30; }
        if (fps > 500) { fps = 500; }
        const auto step = std::chrono::nanoseconds(1000000000 / fps);


        // 渲染线程每拍必须驱动 ML_Frame：ApplyPendingResize（全屏缩放）与
        // 非 PyroWave 的 DrawFrame/PresentFrame 都在里面。
        // 1.1.79.43 误把这一整块删掉，导致全屏发糊、HEVC/H.264 不上屏。
        ML_Frame();

        next += step;
        const auto now = clock::now();
        if (now < next)
        {
            if (g.pyrowaveActive.load() || !timer.WaitUntil(next))
            {
                std::this_thread::sleep_until(next);
            }
        }
        else
        {
            next = now;   // 落后就不追帧，避免堆积
        }
    }

    timeEndPeriod(1);
}

extern "C" __declspec(dllexport) void ML_SetRenderThread(int enable, int fps)
{
    if (enable)
    {
        g_renderThreadFps.store(fps > 0 ? fps : 100);
        if (g_renderThreadRun.exchange(true))
        {
            return;   // 已在跑，只更新目标 fps
        }

        if (g_renderThread.joinable())
        {
            g_renderThread.join();
        }

        g_renderThread = std::thread(RenderThreadProc);
        Log("渲染线程启动：目标 %d fps", g_renderThreadFps.load());
        return;
    }

    g_renderPaused.store(true);   // 先空转再 join，避免卡在 Present/共享纹理
    if (g_renderThreadRun.exchange(false))
    {
        if (g_renderThread.joinable())
        {
            g_renderThread.join();
        }

        Log("渲染线程已停止");
    }
}

__declspec(dllexport) void ML_Resize(int w, int h)
{
    if (!g.swap || w < 2 || h < 2)
    {
        return;
    }

    // HDR 固定尺寸：窗口尺寸变化（全屏/最大化/还原/拖动）只影响 DWM 缩放，
    // 绝不进 ResizeBuffers —— 那条路径正是白闪的来源。
    if (g.hdrOutput && g_fixedSwapW >= 2 && g_fixedSwapH >= 2)
    {
        static int lastWinW = -1;
        static int lastWinH = -1;
        if (w != lastWinW || h != lastWinH)
        {
            lastWinW = w;
            lastWinH = h;
            Log("HDR 固定交换链 %dx%d：窗口视频区 %dx%d（不重建交换链）",
                g_fixedSwapW, g_fixedSwapH, w, h);
        }
        w = g_fixedSwapW;
        h = g_fixedSwapH;
    }

    if (w == g.w && h == g.h)
    {
        g_pendingResizeW = g_pendingResizeH = 0;
        return;
    }

    if (w != g_pendingResizeW || h != g_pendingResizeH)
    {
        g_pendingResizeW = w;
        g_pendingResizeH = h;
        g_pendingResizeSince = GetTickCount64();
    }
}

// streamwin 在流比例/显示器已知后下发「全屏视频区域尺寸」。
// HDR 会话拿它当固定交换链尺寸；SDR 会话忽略（保持动态 resize）。
extern "C" __declspec(dllexport) void ML_SetFixedSwapSize(int w, int h)
{
    if (w < 2 || h < 2)
    {
        if (g_fixedSwapW != 0 || g_fixedSwapH != 0)
        {
            Log("HDR 固定交换链尺寸：清除（%dx%d → 动态 resize）", g_fixedSwapW, g_fixedSwapH);
        }
        g_fixedSwapW = 0;
        g_fixedSwapH = 0;
        return;
    }

    if (w == g_fixedSwapW && h == g_fixedSwapH)
    {
        return;
    }

    const bool changed = (g_fixedSwapW != 0);
    g_fixedSwapW = w;
    g_fixedSwapH = h;
    Log("HDR 固定交换链尺寸：%dx%d（hdr=%d%s）", w, h, g.hdrOutput ? 1 : 0,
        changed ? "，尺寸变化" : "");

    if (!g.swap || !g.hdrOutput)
    {
        return;
    }

    // 只在尺寸不一致时登记一次，真正的 ResizeBuffers 交给 ML_Frame 的防抖路径。
    // 这里绝不能在 SUI_Create 的调用栈里同步 ResizeBuffers/Present：那是窗口刚建、
    // D3D 设备刚初始化的时刻，同步 GPU 调用会把 UI 线程卡住（表现为"点恢复串流就卡死"）。
    if (w != g.w || h != g.h)
    {
        g_pendingResizeW = w;
        g_pendingResizeH = h;
        g_pendingResizeSince = GetTickCount64() - 1000;   // 跳过 150ms 防抖，下一帧执行
    }
}

__declspec(dllexport) void ML_DecoderInfo(char* buf, int cap)
{
    if (!buf || cap <= 0)
    {
        return;
    }

    // 只在状态变化时打日志（这个函数每 0.5s 被 UI 调一次）
    static int lastPyroLogged = -1;
    const int pyroNow = g.pyrowaveActive.load();
    if (pyroNow != lastPyroLogged)
    {
        lastPyroLogged = pyroNow;
        Log("ML_DecoderInfo: pyro=%d codecId=%d", pyroNow, (int)g.codecId);
    }

    if (g.pyrowaveActive.load())
    {
        strncpy_s(buf, (size_t)cap, "PyroWave", _TRUNCATE);
        return;
    }

    const char* codec = "未知";
    switch (g.codecId)
    {
    case AV_CODEC_ID_H264: codec = "H.264"; break;
    case AV_CODEC_ID_HEVC: codec = "HEVC"; break;
    case AV_CODEC_ID_AV1: codec = "AV1"; break;
    default: break;
    }

    snprintf(buf, (size_t)cap, "%s·%s", codec, g.software ? "软解" : "硬解");
}

__declspec(dllexport) void ML_Size(int* width, int* height)
{
    if (width) { *width = g.dec ? g.dec->width : 0; }
    if (height) { *height = g.dec ? g.dec->height : 0; }
}

// 流的分辨率（最近一帧解码出来的尺寸）；还没解到帧时返回 0。
// 注意别和 ML_Size 混：那个是解码器/交换链的尺寸，不是流的分辨率。
__declspec(dllexport) void ML_StreamSize(int* width, int* height)
{
    const uint64_t size = g.streamSize.load();
    if (width) { *width = (int)(size >> 32); }
    if (height) { *height = (int)(uint32_t)size; }
}

__declspec(dllexport) void ML_Stats(int* decodedFrames, double* lastDecodeMs, double* lastPresentMs)
{
    if (decodedFrames) { *decodedFrames = (int)g.decoded.load(); }
    if (lastDecodeMs) { *lastDecodeMs = g.lastDecodeMs.load(); }
    if (lastPresentMs) { *lastPresentMs = g.lastPresentMs.load(); }
}

__declspec(dllexport) void ML_Queue(int* depth, long long* pushed, long long* dropped)
{
    if (depth) { *depth = g.queueDepth.load(); }
    if (pushed) { *pushed = g.pushed.load(); }
    if (dropped) { *dropped = g.dropped.load(); }
}

// 清黑并 Present 一次：重连/停流后不要停留在上一帧（可能是缺参考帧解出的绿帧）
extern "C" __declspec(dllexport) void ML_ClearToBlack(void)
{
    if (!g.ctx || !g.rtv || !g.swap)
    {
        return;
    }
    const float clear[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
    g.ctx->OMSetRenderTargets(1, &g.rtv, nullptr);
    g.ctx->ClearRenderTargetView(g.rtv, clear);
    g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
    g.swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
    g.sawKeyFrame.store(false);
    g.hasFrame.store(false);
}

__declspec(dllexport) void ML_Close(void)
{
    std::lock_guard<std::mutex> decodeLock(g.decodeLock);

    g.sawKeyFrame.store(false);
    g.hasFrame.store(false);   // 下次会话必须重新等关键帧

    g.running = false;
    if (g.feeder.joinable())
    {
        g.feeder.join();
    }

    {
        std::lock_guard<std::mutex> lock(g.qmutex);
        g.queue.clear();
    }

    if (g.hold) { av_frame_free(&g.hold); g.hold = nullptr; }
    if (g.frame) { av_frame_free(&g.frame); g.frame = nullptr; }
    if (g.pkt) { av_packet_free(&g.pkt); g.pkt = nullptr; }
    if (g.dec) { avcodec_free_context(&g.dec); g.dec = nullptr; }
    if (g.hw) { av_buffer_unref(&g.hw); g.hw = nullptr; }
    if (g.sws) { sws_freeContext(g.sws); g.sws = nullptr; }
    g.nv12.clear();
    g.copyW = g.copyH = 0;

    if (g.srvUV) { g.srvUV->Release(); g.srvUV = nullptr; }
    if (g.srvY) { g.srvY->Release(); g.srvY = nullptr; }
    if (g.copyTex) { g.copyTex->Release(); g.copyTex = nullptr; }
    if (g.samp) { g.samp->Release(); g.samp = nullptr; }
    if (g.ps) { g.ps->Release(); g.ps = nullptr; }
    if (g.psHdr) { g.psHdr->Release(); g.psHdr = nullptr; }
    if (g.psHdrFromSdr) { g.psHdrFromSdr->Release(); g.psHdrFromSdr = nullptr; }
    if (g.psPyro) { g.psPyro->Release(); g.psPyro = nullptr; }
    if (g.psPyroHdr) { g.psPyroHdr->Release(); g.psPyroHdr = nullptr; }
    if (g.swapCb) { g.swapCb->Release(); g.swapCb = nullptr; }
    if (g.vs) { g.vs->Release(); g.vs = nullptr; }
    if (g.rtv) { g.rtv->Release(); g.rtv = nullptr; }
    if (g.swap) { g.swap->Release(); g.swap = nullptr; }
    if (g.ctx) { g.ctx->Release(); g.ctx = nullptr; }
    if (g.dev) { g.dev->Release(); g.dev = nullptr; }
}

} // extern "C"

// ===================================================================
// 原生子窗口宿主：视频 + 光标都由这个 HWND 负责。
// 为什么：WinUI 3 不允许应用改系统指针（SetCursor / ProtectedCursor 都被拦），
// 而普通 Win32 窗口在 WM_SETCURSOR 里 SetCursor 是有效的，所以把视频面搬到一个
// 嵌进 WinUI 窗口的子 HWND 上，就能做"隐藏远程光标 + 本地渲染"。
// ===================================================================
#include <windowsx.h>

extern "C" {
int  HudInit(void* d3dDevice);
void HudSetOwner(void* videoHwnd);
void HudSetVisible(int visible);
void HudSetText(const wchar_t* text, float opacity, float x, float y);
void HudSetGear(int x, int y, int visible);
int  HudTakeGearClick(void);
int  HudHitGear(int x, int y);
void HudGetGear(int* x, int* y);
void HudSetGearVisible(int visible);
void HudSetGear(int x, int y, int visible);
void HudDraw(void* swapChain, int width, int height);
}
#include <dwmapi.h>

extern "C" {
int MS_SendMousePosition(int x, int y, int width, int height);
int MS_SendMouseMove(int dx, int dy);
int MS_SendMouseButton(int button, int down);
int MS_SendMouseScroll(int clicks);
int MS_SendMouseHScroll(int clicks);
int MS_CursorInfo(int* visible, int* shapeId, int* width, int* height, int* hotX, int* hotY);
int MS_CursorShape(unsigned char* buffer, int capacity, int* shapeId);
int MS_SendKey(int vk, int down, int modifiers);
}

namespace {

// 键盘修饰键
static int KeyModifiers();

static ULONGLONG g_lastBtnUpTick = 0;

static HHOOK g_kbHook = nullptr;
static HWND g_kbRoot = nullptr;
static bool g_kbSwallow = false;

static LRESULT CALLBACK KeyboardHookProc(int code, WPARAM wp, LPARAM lp)
{
    if (code != HC_ACTION || !g_kbSwallow)
    {
        return CallNextHookEx(g_kbHook, code, wp, lp);
    }

    // 只在串流窗口是前台时接管键盘，否则放行（不然整个系统都被吞键）
    {
        if (!g_kbRoot || GetForegroundWindow() != g_kbRoot)
        {
            return CallNextHookEx(g_kbHook, code, wp, lp);
        }
    }

    const KBDLLHOOKSTRUCT* kb = (const KBDLLHOOKSTRUCT*)lp;
    const int vk = (int)kb->vkCode;

    const bool down = (wp == WM_KEYDOWN || wp == WM_SYSKEYDOWN);
    MS_SendKey(vk, down ? 1 : 0, KeyModifiers());
    return 1;   // 吞掉，不让本地系统处理（否则 Win 键会弹开始菜单且收不到抬键）
}

static void EnsureKeyboardHook()
{
    if (g_kbHook)
    {
        return;
    }

    g_kbHook = SetWindowsHookExW(WH_KEYBOARD_LL, KeyboardHookProc, GetModuleHandleW(nullptr), 0);
}

static int KeyModifiers()
{
    int mods = 0;
    if (GetKeyState(VK_SHIFT) & 0x8000) { mods |= 0x01; }
    if (GetKeyState(VK_CONTROL) & 0x8000) { mods |= 0x02; }
    if (GetKeyState(VK_MENU) & 0x8000) { mods |= 0x04; }
    if ((GetKeyState(VK_LWIN) & 0x8000) || (GetKeyState(VK_RWIN) & 0x8000)) { mods |= 0x08; }
    return mods;
}

// 指针锁定（游戏内）：WM_MOUSEMOVE 改发相对位移，不再发绝对坐标。
// C# 侧负责 ClipCursor + 把指针钉在中心 + 藏光标；这里只把"位置变化"翻译成相对移动。
bool  g_pointerLocked = false;
POINT g_lastMouse = {};
bool  g_hasLastMouse = false;
double g_mouseSensitivity = 1.0;   // 锁定模式相对位移倍率（1.0 = 原始）

// 把系统指针钉回画面中心：不归中的话鼠标顶到 ClipCursor 边界就再也
// 产生不了 WM_MOUSEMOVE（表现就是"视角到边界就停住"）。
// 锁定期间每 16ms 执行：读真实光标位置 → 把这段时间的位移发给主机 → 指针钉回中心。
// 关键：位移必须"先发再归中"。之前归中事件被丢弃，快速移动时会丢一段位移，画面就会抽动。
void LockedMouseSendAndCenter()
{
    if (!g_pointerLocked || !g_host.child)
    {
        return;
    }

    RECT rc = {};
    GetClientRect(g_host.child, &rc);
    const int cw = rc.right > 0 ? rc.right : 1;
    const int ch = rc.bottom > 0 ? rc.bottom : 1;

    POINT center = { cw / 2, ch / 2 };   // 客户区坐标
    POINT centerScreen = center;
    ClientToScreen(g_host.child, &centerScreen);

    POINT cur = {};
    if (GetCursorPos(&cur))
    {
        POINT cli = cur;
        ScreenToClient(g_host.child, &cli);

        if (g_hasLastMouse)
        {
            const int dx = cli.x - g_lastMouse.x;
            const int dy = cli.y - g_lastMouse.y;
            if (dx != 0 || dy != 0)
            {
                // 必须用窗口客户区尺寸做基准，不能用交换链尺寸 g.w/g.h：
                // HDR 固定交换链时 g.w 是“全屏尺寸”，拿它换算会把位移放大（视角跑快）。
                const int vw = cw;
                const int vh = ch;
                const int hx = (int)llround(dx * (double)vw / cw * g_mouseSensitivity);
                const int hy = (int)llround(dy * (double)vh / ch * g_mouseSensitivity);
                if (hx != 0 || hy != 0)
                {
                    MS_SendMouseMove(hx, hy);
                }
            }
        }
    }

    SetCursorPos(centerScreen.x, centerScreen.y);
    g_lastMouse = center;
    g_hasLastMouse = true;
}

bool g_gearEnabled = true;
int  g_gearDockSide = 0;      // 0=右 1=左 2=上 3=下
bool g_gearShown = false;
ULONGLONG g_gearLastHover = 0;

void GearShow(bool show)
{
    if (!g_gearEnabled) { return; }
    if (g_gearShown == show)
    {
        return;
    }

    g_gearShown = show;
    HudSetGearVisible(show ? 1 : 0);
}

bool GearNear(int mx, int my, int w, int h)
{
    if (!g_gearEnabled) { return false; }
    const int zone = 70;
    switch (g_gearDockSide)
    {
    case 1: if (mx < zone) return true; break;
    case 2: if (my < zone) return true; break;
    case 3: if (my > h - zone) return true; break;
    default: if (mx > w - zone) return true; break;
    }

    int gx = 0, gy = 0;
    HudGetGear(&gx, &gy);
    return mx >= gx - 12 && mx <= gx + 56 && my >= gy - 12 && my <= gy + 56;
}

bool g_leftDown = false;
bool g_rightDown = false;
bool g_midDown = false;

void ReleaseAllButtons()
{
    if (g_leftDown) { MS_SendMouseButton(1, 0); g_leftDown = false; }
    if (g_rightDown) { MS_SendMouseButton(3, 0); g_rightDown = false; }
    if (g_midDown) { MS_SendMouseButton(2, 0); g_midDown = false; }
}

bool g_gearDragging = false;
bool g_gearMoved = false;
POINT g_gearDragStart = {};
POINT g_gearPos = {};

HCURSOR BuildCursorFromHost(int* outId)
{
    int visible = 1, id = 0, w = 0, h = 0, hx = 0, hy = 0;
    MS_CursorInfo(&visible, &id, &w, &h, &hx, &hy);
    if (outId) { *outId = id; }
    if (!visible || w <= 0 || h <= 0) { return nullptr; }

    int shapeId = 0;
    int need = MS_CursorShape(nullptr, 0, &shapeId);
    if (need <= 0) { return nullptr; }

    // 关键：w/h 来自 MS_CursorInfo，need 来自 MS_CursorShape，是两次独立加锁取到的快照。
    // 主机在这中间换了光标形状时两者会对不上，下面的 memcpy 就会按旧的 w*h*4 去读更小的 buffer
    // —— 越界读，正好发生在"打开菜单/切换焦点"这种光标形状集中更新的时刻。
    // 对不上就这一帧不换光标（下次 WM_SETCURSOR 再来），别拿越界的数据去建图标。
    if (need != w * h * 4)
    {
        Log("光标快照不一致：info %dx%d（%d 字节）vs shape %d 字节，跳过本次",
            w, h, w * h * 4, need);
        return nullptr;
    }

    std::vector<unsigned char> px((size_t)need);
    if (MS_CursorShape(px.data(), need, &shapeId) != need)
    {
        return nullptr;
    }

    BITMAPV5HEADER bi = {};
    bi.bV5Size = sizeof(bi);
    bi.bV5Width = w;
    bi.bV5Height = -h;   // 自上而下
    bi.bV5Planes = 1;
    bi.bV5BitCount = 32;
    bi.bV5Compression = BI_BITFIELDS;
    bi.bV5RedMask = 0x00FF0000;
    bi.bV5GreenMask = 0x0000FF00;
    bi.bV5BlueMask = 0x000000FF;
    bi.bV5AlphaMask = 0xFF000000;

    void* bits = nullptr;
    HDC screen = GetDC(nullptr);
    HBITMAP color = CreateDIBSection(screen, (BITMAPINFO*)&bi, DIB_RGB_COLORS, &bits, nullptr, 0);
    ReleaseDC(nullptr, screen);
    if (!color || !bits) { if (color) { DeleteObject(color); } return nullptr; }
    memcpy(bits, px.data(), (size_t)(w * h * 4));

    const int maskStride = ((w + 31) / 32) * 4;
    std::vector<unsigned char> maskBits((size_t)(maskStride * h), 0);
    HBITMAP mask = CreateBitmap(w, h, 1, 1, maskBits.data());

    ICONINFO ii = {};
    ii.fIcon = FALSE;
    ii.xHotspot = (DWORD)hx;
    ii.yHotspot = (DWORD)hy;
    ii.hbmMask = mask;
    ii.hbmColor = color;
    HCURSOR cur = CreateIconIndirect(&ii);

    DeleteObject(color);
    DeleteObject(mask);
    return cur;
}

// mlsession 里的触摸导出（多点触控）
// 触摸诊断（写 decoder.log，和 streamwin 的 Diag 同一个文件）
static void SLogTouch(const char* fmt, ...)
{
    char line[512] = {};
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(line, sizeof(line), fmt, ap);
    va_end(ap);

    SYSTEMTIME st;
    GetLocalTime(&st);
    FILE* f = ML_OpenLogFile("decoder.log");
    if (f)
    {
        fprintf(f, "%02d:%02d:%02d.%03d [touch] %s\n", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, line);
        fclose(f);
    }
}

// 判断某个鼠标消息是不是"触摸模拟"出来的（Windows 会给这类消息打 0xFF5157xx 的签名）。
// 我们已经在 WM_TOUCH 里把触摸发给主机了，再发一次鼠标就会变成单击两次。
static bool IsTouchSimulatedMouse()
{
    const ULONG_PTR info = GetMessageExtraInfo();
    return (info & 0xFFFFFF00u) == 0xFF515700u;
}

extern "C" int MS_TouchSupported(void);
extern "C" int MS_SendTouch(int type, unsigned int pointerId, float x, float y);

// 最近一次收到 WM_TOUCH 的时刻：用来判断触摸是否真的走 WM_TOUCH 路径。
// WinUI 3 进程可能启用 mouse-in-pointer，触摸改走 WM_POINTER*，此时 WM_TOUCH 一次都不来。
static DWORD g_lastWmTouchTick = 0;
// 进入串流时刻：预热窗口内丢弃系统为“第一次触摸”合成的鼠标（不合成触摸），
// 让串流从第一次接触就是纯触控，不会先拖出一个远程光标。
static DWORD g_touchPrewarmTick = 0;
static bool g_touchPrewarmArmed = false;

LRESULT CALLBACK HostWndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp)
{
    // 触摸屏会同时产生 WM_TOUCH 和"模拟鼠标消息"。主机支持触摸时，
    // 触摸已经单独发过，这里把鼠标复制品丢掉，否则单击会触发两次。
    // 只过滤"触摸模拟出来的鼠标消息"：WM_TOUCH 绝不能被丢，否则多点触摸只剩单点。
    const bool isMouseMsg = msg == WM_MOUSEMOVE || msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP ||
                            msg == WM_RBUTTONDOWN || msg == WM_RBUTTONUP ||
                            msg == WM_MBUTTONDOWN || msg == WM_MBUTTONUP ||
                            msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP;
    if (isMouseMsg && IsTouchSimulatedMouse() && MS_TouchSupported())
    {
        const DWORD now = GetTickCount();
        if (g_lastWmTouchTick != 0 && now - g_lastWmTouchTick < 500)
        {
            return 0;   // WM_TOUCH 路径在正常工作：丢弃模拟鼠标，避免单击两次
        }

        // 刚进串流：系统对第一次触摸还会先合成一次鼠标（拖动会把远程光标带出来）。
        // 这里直接丢弃且不合成触摸 —— 让首个触摸只走 WM_TOUCH / WM_POINTER。
        if (g_touchPrewarmArmed && now - g_touchPrewarmTick < 3000)
        {
            if (msg == WM_LBUTTONDOWN)
            {
                g_touchPrewarmArmed = false;   // 第一次点击过后不再预暖
            }

            SLogTouch("prewarm: drop synthetic mouse msg=0x%x", (unsigned)msg);
            return 0;
        }

        // 兜底：近期没收到 WM_TOUCH（触摸被 pointer 消息接管的进程）→ 用鼠标消息合成触摸。
        // 否则模拟鼠标被丢掉、触摸又没发，画面会完全没反应。
        POINT pt = {};
        GetCursorPos(&pt);
        ScreenToClient(hwnd, &pt);
        RECT rc = {};
        GetClientRect(hwnd, &rc);
        const float cw = (float)(rc.right > 0 ? rc.right : 1);
        const float ch = (float)(rc.bottom > 0 ? rc.bottom : 1);
        const float x = (float)pt.x / cw;
        const float y = (float)pt.y / ch;

        static bool synthDown = false;
        int type = 3;
        if (msg == WM_LBUTTONDOWN) { type = 1; synthDown = true; }
        else if (msg == WM_LBUTTONUP) { type = 2; synthDown = false; }
        else if (!synthDown) { return 0; }

        SLogTouch("synth touch from mouse msg=0x%x type=%d at %.4f,%.4f client=%dx%d",
                  (unsigned)msg, type, x, y, (int)cw, (int)ch);
        MS_SendTouch(type, 9001u, x, y);
        return 0;
    }
    switch (msg)
    {
    case WM_SETCURSOR:
    {
        // 先看形状有没有变，再决定要不要重建。
        // BuildCursorFromHost 每次都会 CreateIconIndirect 出一个新 HCURSOR；
        // 旧代码在 id 没变时把新建的那个直接丢掉（既不复用也不 DestroyCursor）——
        // 鼠标一动就漏一个 USER 句柄，漏到进程上限后 SetCursor / CreateIconIndirect
        // 全部失败，整个窗口就跟着卡死了。
        int visible = 1, id = -1, w = 0, h = 0, hx = 0, hy = 0;
        MS_CursorInfo(&visible, &id, &w, &h, &hx, &hy);

        if (visible && id != g_host.cursorId)
        {
            int built = -1;
            HCURSOR cur = BuildCursorFromHost(&built);
            if (cur)
            {
                if (g_host.cursor) { DestroyCursor(g_host.cursor); }
                g_host.cursor = cur;
                g_host.cursorId = built;
            }
        }

        if (!g_host.cursor)
        {
            return FALSE;   // 主机没有可用形状：交给系统，别 SetCursor(nullptr) 造成闪烁
        }

        if (g_host.cursor != g_host.lastCursor)
        {
            SetCursor(g_host.cursor);
            g_host.lastCursor = g_host.cursor;
        }
        return TRUE;
    }
    case WM_TOUCH:
    {
        // 主机不支持触摸就别吞消息：让 Windows 把它当鼠标，触屏至少还能点。
        // （仍然解析一遍并记日志，方便排查坐标问题；只是不发送）
        const bool hostTouch = MS_TouchSupported() != 0;
        if (!hostTouch)
        {
            static std::atomic<int> noTouchTick{ 0 };
            if ((++noTouchTick % 20) == 0) { SLogTouch("主机不支持触摸，本次忽略（已收到 WM_TOUCH）"); }
        }

        const UINT rawCount = LOWORD(lp);
        TOUCHINPUT inputs[10] = {};
        const UINT count = rawCount < 10 ? rawCount : 10;
        if (GetTouchInputInfo((HTOUCHINPUT)lp, count, inputs, sizeof(TOUCHINPUT)))
        {
            g_lastWmTouchTick = GetTickCount();
            SLogTouch("WM_TOUCH count=%u rawCount=%u hwnd=%p", count, rawCount, (void*)hwnd);
            RECT rc = {};
            GetClientRect(hwnd, &rc);
            const float cw = (float)(rc.right > 0 ? rc.right : 1);
            const float ch = (float)(rc.bottom > 0 ? rc.bottom : 1);

            POINT touchOrigin = { 0, 0 };
            ClientToScreen(hwnd, &touchOrigin);

            // 每个触点缓存最后位置：部分驱动/合成器在 UP 事件里给的坐标是 0,0，
            // 直接用会让主机把触点"甩"到左上角（表现为拖动末端位置漂移）。
            static float lastX[64] = {};
            static float lastY[64] = {};
            static bool lastValid[64] = {};
            for (UINT i = 0; i < count; i++)
            {
                const TOUCHINPUT& t = inputs[i];
                const int rawPx = (int)(t.x / 100);   // TOUCHINPUT 是 1/100 像素
                const int rawPy = (int)(t.y / 100);

                // 一般是"相对窗口客户区"的坐标；但部分合成器/注入路径给的是屏幕坐标。
                // 判别：减去窗口原点后仍落在客户区内 → 按屏幕坐标处理（否则会越往右下偏得越多）。
                int px = rawPx;
                int py = rawPy;
                int screenCoords = 0;
                if (rawPx >= (int)touchOrigin.x && rawPy >= (int)touchOrigin.y &&
                    rawPx - (int)touchOrigin.x <= (int)cw && rawPy - (int)touchOrigin.y <= (int)ch)
                {
                    px = rawPx - (int)touchOrigin.x;
                    py = rawPy - (int)touchOrigin.y;
                    screenCoords = 1;
                }

                float x = (float)px / cw;
                float y = (float)py / ch;

                SLogTouch("  pt id=%u flags=0x%x raw=%d,%d primary=%d palm=%d",
                         (unsigned)t.dwID, (unsigned)t.dwFlags, rawPx, rawPy,
                         (t.dwFlags & TOUCHEVENTF_PRIMARY) ? 1 : 0, (t.dwFlags & TOUCHEVENTF_PALM) ? 1 : 0);
                const unsigned slot = (unsigned)t.dwID & 63u;

                // 1=DOWN 2=UP 3=MOVE
                int type = 3;
                if (t.dwFlags & TOUCHEVENTF_DOWN) { type = 1; }
                else if (t.dwFlags & TOUCHEVENTF_UP) { type = 2; }

                if (type == 2 && lastValid[slot] && t.x == 0 && t.y == 0)
                {
                    x = lastX[slot];   // UP 没带有效坐标：沿用最后一次位置，避免跳变
                    y = lastY[slot];
                }
                else if (type != 2)
                {
                    lastX[slot] = x;
                    lastY[slot] = y;
                    lastValid[slot] = true;
                }

                if (type == 2)
                {
                    lastValid[slot] = false;
                }

                if (hostTouch) { MS_SendTouch(type, (unsigned)t.dwID, x, y); }

                static std::atomic<int> touchLogTick{ 0 };
                if (type == 1 || (++touchLogTick % 10) == 0)
                {
                    SLogTouch("touch type=%d id=%u raw=%d,%d client=%dx%d origin=%d,%d screen=%d norm=%.4f,%.4f",
                             type, (unsigned)t.dwID, rawPx, rawPy, (int)cw, (int)ch,
                             (int)touchOrigin.x, (int)touchOrigin.y, screenCoords, x, y);
                }
            }

            CloseTouchInputHandle((HTOUCHINPUT)lp);
            return 0;
        }
        break;
    }

    case WM_POINTERDOWN:
    case WM_POINTERUPDATE:
    case WM_POINTERUP:
    {
        // 部分 WinUI 3 进程启用 mouse-in-pointer：触摸只发 WM_POINTER*，不再发 WM_TOUCH。
        // 这里把触摸/笔转给主机；鼠标类型交给原有鼠标路径（DefWindowProc 会合成鼠标消息）。
        const bool hostTouch = MS_TouchSupported() != 0;
        const UINT32 pid = GET_POINTERID_WPARAM(wp);
        POINTER_INFO pi = {};
        if (!GetPointerInfo(pid, &pi))
        {
            break;
        }

        if (pi.pointerType != PT_TOUCH && pi.pointerType != PT_PEN)
        {
            break;
        }

        if (msg == WM_POINTERUPDATE && (pi.pointerFlags & POINTER_FLAG_INCONTACT) == 0)
        {
            break;   // 悬停的笔不当作拖动
        }

        RECT rc = {};
        GetClientRect(hwnd, &rc);
        const float cw = (float)(rc.right > 0 ? rc.right : 1);
        const float ch = (float)(rc.bottom > 0 ? rc.bottom : 1);
        POINT pt = pi.ptPixelLocation;
        ScreenToClient(hwnd, &pt);
        float x = (float)pt.x / cw;
        float y = (float)pt.y / ch;
        if (x < 0.0f) { x = 0.0f; } else if (x > 1.0f) { x = 1.0f; }
        if (y < 0.0f) { y = 0.0f; } else if (y > 1.0f) { y = 1.0f; }

        int type = 3;
        if (msg == WM_POINTERDOWN) { type = 1; }
        else if (msg == WM_POINTERUP) { type = 2; }

        static std::atomic<int> pointerLogTick{ 0 };
        if (type != 3 || (++pointerLogTick % 20) == 0)
        {
            SLogTouch("WM_POINTER msg=0x%x type=%d pid=%u raw=%ld,%ld norm=%.4f,%.4f client=%dx%d hostTouch=%d",
                      (unsigned)msg, type, (unsigned)pid, (long)pi.ptPixelLocation.x, (long)pi.ptPixelLocation.y,
                      x, y, (int)cw, (int)ch, (int)hostTouch);
        }

        if (hostTouch)
        {
            MS_SendTouch(type, (unsigned)pid, x, y);
            return 0;   // 触摸已发送，别再让系统合成鼠标（否则单击两次）
        }
        break;
    }

    case WM_MOUSEMOVE:
    {
        // 归一化/坐标基准必须取「视频子窗口当前的客户区」：
        // 纯 Win32 串流窗口路径下视频区是 streamwin 的 ResizeVideo 直接 SetWindowPos 摆的，
        // 不经过 ML_MoveChild，所以 g_host.w/h 会停在建窗时的尺寸；
        // 全屏后视频区变成整屏，用旧尺寸归一化会让鼠标整体错位（旧的 g.w 恰好跟着交换链走，所以以前没暴露）。
        RECT mouseClient = {};
        GetClientRect(hwnd, &mouseClient);
        const int mouseW = mouseClient.right > 0 ? mouseClient.right : 1;
        const int mouseH = mouseClient.bottom > 0 ? mouseClient.bottom : 1;

        if (g_pointerLocked)
        {
            // 锁定期间的位移统一由 LockedMouseSendAndCenter（16ms 定时器）读取发送。
            // 这里只吞掉消息，绝不再走绝对坐标路径。
            return 0;
        }

        if (g_gearDragging)
        {
            const int dx = GET_X_LPARAM(lp) - g_gearDragStart.x;
            const int dy = GET_Y_LPARAM(lp) - g_gearDragStart.y;
            if (abs(dx) + abs(dy) > 4) { g_gearMoved = true; }

            int nx = g_gearPos.x + dx;
            int ny = g_gearPos.y + dy;
            nx = max(0, min(nx, mouseW - 44));
            ny = max(0, min(ny, mouseH - 44));
            HudSetGear(nx, ny, 1);
            return 0;
        }
        // 鼠标离开窗口时把按下的键全部补发抬起
        {
            TRACKMOUSEEVENT tme = {};
            tme.cbSize = sizeof(TRACKMOUSEEVENT);
            tme.dwFlags = TME_LEAVE;
            tme.hwndTrack = hwnd;
            TrackMouseEvent(&tme);
        }

        if (GearNear(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), mouseW, mouseH))
        {
            g_gearLastHover = GetTickCount64();
            GearShow(true);
        }

        MS_SendMousePosition(GET_X_LPARAM(lp), GET_Y_LPARAM(lp), mouseW, mouseH);
        return 0;
    }
    case WM_LBUTTONDOWN:
        if (HudHitGear(GET_X_LPARAM(lp), GET_Y_LPARAM(lp)))
        {
            g_gearDragging = true;
            g_gearMoved = false;
            g_gearDragStart.x = GET_X_LPARAM(lp);
            g_gearDragStart.y = GET_Y_LPARAM(lp);
            g_gearPos = g_gearDragStart;
            SetCapture(hwnd);
            return 0;
        }
        MS_SendMouseButton(1, 1);
        g_leftDown = true;
        return 0;

    case WM_LBUTTONUP:
        MS_SendMouseButton(1, 0);
        g_leftDown = false;
        g_lastBtnUpTick = GetTickCount64();
        return 0;

    case WM_RBUTTONDOWN:
        MS_SendMouseButton(3, 1);
        g_rightDown = true;
        return 0;

    case WM_RBUTTONUP:
        MS_SendMouseButton(3, 0);
        g_rightDown = false;
        g_lastBtnUpTick = GetTickCount64();
        return 0;

    case WM_MBUTTONDOWN:
        MS_SendMouseButton(2, 1);
        g_midDown = true;
        return 0;

    case WM_MBUTTONUP:
        MS_SendMouseButton(2, 0);
        g_midDown = false;
        g_lastBtnUpTick = GetTickCount64();
        return 0;

    case WM_MOUSEWHEEL:  MS_SendMouseScroll(GET_WHEEL_DELTA_WPARAM(wp) / WHEEL_DELTA); return 0;
    case WM_MOUSEHWHEEL: MS_SendMouseHScroll(-GET_WHEEL_DELTA_WPARAM(wp) / WHEEL_DELTA); return 0;
    case WM_MOUSELEAVE:
        ReleaseAllButtons();
        g_host.lastCursor = nullptr;   // 离开画面后别的窗口会改光标，回来必须重新设置
        return 0;

    case WM_CAPTURECHANGED:
    case WM_KILLFOCUS:
        ReleaseAllButtons();
        break;

    case WM_TIMER:
        // 指针锁定：周期性归中，保证鼠标永远有移动空间
        if (wp == 3 && g_pointerLocked)
        {
            LockedMouseSendAndCenter();
        }

        if (wp == 1 && !g_gearDragging && g_gearShown &&
            GetTickCount64() - g_gearLastHover > 1500)
        {
            GearShow(false);
        }

        // 兜底：物理键已松开但主机仍认为按着（消息丢失/焦点切换）→ 补发抬起
        if (wp == 1)
        {
            const bool l = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            const bool r = (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;
            const bool m = (GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0;

            if (g_leftDown && !l) { MS_SendMouseButton(1, 0); g_leftDown = false; }
            if (g_rightDown && !r) { MS_SendMouseButton(3, 0); g_rightDown = false; }
            if (g_midDown && !m) { MS_SendMouseButton(2, 0); g_midDown = false; }
        }
        return 0;

    case WM_ERASEBKGND:
    {
        // 用黑色填充而不是跳过擦除：窗口首次显示/重排（起流、进出全屏）时
        // 后台缓冲还没有内容，不填就是白色闪一下（moonlight-qt 也是这么处理的）。
        HDC hdc = (HDC)wp;
        RECT rc = {};
        GetClientRect(hwnd, &rc);
        FillRect(hdc, &rc, (HBRUSH)GetStockObject(BLACK_BRUSH));
        return 1;
    }
    default: break;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

// 与 ML_GetMonitorHdrNits 共用同一输出选择：有宿主按真实窗口所在输出，不拿第一台顶替。
bool TargetSupportsHdrOutput()
{
    DXGI_OUTPUT_DESC1 desc = {};
    if (!QueryHostOutputDesc1(&desc))
    {
        return false;
    }
    return desc.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
}

// 给交换链应用 HDR10 色彩空间。创建后、以及每次 ResizeBuffers 之后都必须调用：
// 部分驱动在 resize 后会重置色彩空间，而窗口↔全屏切换正是走 resize 这条路，
// 不重设就会出现「全屏发灰、切回窗口正常」。
bool ApplyHostHdrColorSpace()
{
    if (!g_host.swap || !g.hdrOutput)
    {
        return false;
    }

    IDXGISwapChain3* sc3 = nullptr;
    const HRESULT hrQi = g_host.swap->QueryInterface(__uuidof(IDXGISwapChain3), (void**)&sc3);
    if (FAILED(hrQi) || !sc3)
    {
        Log("HDR 交换链：SetColorSpace1 不可用（QueryInterface IDXGISwapChain3 失败 hr=0x%08X）", (unsigned)hrQi);
        Notify("显示器无法切换到 HDR 输出，本次串流使用 SDR");
        return false;
    }

    UINT support = 0;
    const HRESULT hrCheck = sc3->CheckColorSpaceSupport(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020, &support);
    if (FAILED(hrCheck) || (support & DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT) == 0)
    {
        Log("HDR 交换链：CheckColorSpaceSupport(PQ) 不支持 hr=0x%08X support=0x%X", (unsigned)hrCheck, (unsigned)support);
        sc3->Release();
        Notify("显示器无法切换到 HDR 输出，本次串流使用 SDR");
        return false;
    }

    const HRESULT hrcs = sc3->SetColorSpace1(DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020);
    sc3->Release();
    if (FAILED(hrcs))
    {
        Log("HDR 交换链：SetColorSpace1(PQ) 失败 hr=0x%08X（support=0x%X）", (unsigned)hrcs, (unsigned)support);
        Notify("显示器无法切换到 HDR 输出，本次串流使用 SDR");
        return false;
    }
    // 不用伪造的静态母版/CLL 元数据：当前流仅有帧级传输格式，没有可信的 HDR10 母版信息。
    // 对齐 moonlight-qt，仅将交换链标记为 BT.2020/PQ，由 DWM 按显示器能力映射。
    Log("HDR 交换链：10-bit + BT.2020/PQ（CheckColorSpaceSupport hr=0x%08X support=0x%X SetColorSpace1 hr=0x%08X 内容格式=%d）",
        (unsigned)hrCheck, (unsigned)support, (unsigned)hrcs, g.hdrFormat.load());
    return true;
}

bool CreateHostSwapChain()
{
    if (!g_host.dev || !g_host.child)
    {
        Log("交换链创建：宿主设备或窗口未就绪（dev=%p child=%p）", (void*)g_host.dev, (void*)g_host.child);
        return false;
    }

    IDXGIDevice* dxgiDev = nullptr;
    const HRESULT hrQi = g_host.dev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev);
    if (FAILED(hrQi) || !dxgiDev)
    {
        Log("交换链创建：QueryInterface(IDXGIDevice) 失败 hr=0x%08X", (unsigned)hrQi);
        return false;
    }

    IDXGIAdapter* adapter = nullptr;
    dxgiDev->GetAdapter(&adapter);
    IDXGIFactory2* factory = nullptr;
    bool ok = false;
    if (adapter && SUCCEEDED(adapter->GetParent(__uuidof(IDXGIFactory2), (void**)&factory)) && factory)
    {
        DXGI_SWAP_CHAIN_DESC1 desc = {};
        // HDR 输出必须是 10-bit 交换链（DXGI 不会把 8-bit 交换链当 HDR）
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        // 对齐 moonlight-qt：5 个缓冲（3 前置 + 1 back + 1 给 DWM）。
        // 2 个缓冲在 AMD 上会出现 buffer starvation（周期性卡顿/白帧）。
        desc.BufferCount = 5;
        // 用 FLIP_SEQUENTIAL 而不是 FLIP_DISCARD：我们全屏是 WS_POPUP 无边框（不是独占全屏），
        // 会走 DWM DirectFlip；Discard 语义下 Present 过的内容被丢弃，全屏时偶发闪白帧。
        // Sequential 保留翻转队列，DWM 任何时刻取用都有效，全屏/窗口都稳。
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED;

        const bool requestedHdr = g.hdrOutput;
        bool tryHdr = requestedHdr;
        if (tryHdr && !TargetSupportsHdrOutput())
        {
            Log("HDR 输出：目标显示器未启用 HDR10/PQ，降级为 8-bit SDR");
            tryHdr = false;
        }
        for (int attempt = 0; attempt < 2; ++attempt)
        {
            // 每次尝试按本次格式重算尺寸：HDR 用固定防白闪尺寸；HDR→SDR 回退用真实窗口/视频区尺寸。
            int swapW = 0;
            int swapH = 0;
            TargetSwapSizeFor(tryHdr, &swapW, &swapH);
            desc.Width = (UINT)swapW;
            desc.Height = (UINT)swapH;
            desc.Format = tryHdr ? DXGI_FORMAT_R10G10B10A2_UNORM : DXGI_FORMAT_R8G8B8A8_UNORM;
            IDXGISwapChain1* created = nullptr;
            const HRESULT hrCreate = factory->CreateSwapChainForHwnd(
                g_host.dev, g_host.child, &desc, nullptr, nullptr, &created);
            if (FAILED(hrCreate) || !created)
            {
                Log("交换链创建失败：%s fmt=%d hr=0x%08X（%dx%d）",
                    tryHdr ? "10-bit HDR" : "8-bit SDR", (int)desc.Format,
                    (unsigned)hrCreate, swapW, swapH);
                if (created) { created->Release(); }
                if (!tryHdr)
                {
                    break;
                }
                Log("10-bit 交换链创建失败，尝试回退 8-bit SDR");
                tryHdr = false;
                continue;
            }

            g_host.swap = created;
            // 别让 DXGI 自动切全屏，绕过应用状态机。
            factory->MakeWindowAssociation(g_host.child, DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER);
            if (tryHdr && !ApplyHostHdrColorSpace())
            {
                Log("HDR 交换链创建：PQ 色彩空间标记失败，尝试回退 8-bit SDR");
                g_host.swap->Release();
                g_host.swap = nullptr;
                tryHdr = false;
                continue;
            }
            ok = true;
            break;
        }

        if (ok)
        {
            g.hdrOutput = tryHdr;
            if (requestedHdr && !tryHdr)
            {
                g_hdrDowngraded = true;
            }
        }
        else
        {
            g.hdrOutput = false;
        }
        factory->Release();
    }
    else
    {
        Log("交换链创建：无法取得 IDXGIFactory2（adapter=%p）", (void*)adapter);
    }

    if (adapter) { adapter->Release(); }
    dxgiDev->Release();
    return ok;
}

// composition 路径没有 g_host.dev / ctx / child：外部交换链由调用方持有，不能走宿主重建。
bool CanRebuildHostSwapChain()
{
    return g_host.dev != nullptr && g_host.ctx != nullptr && g_host.child != nullptr;
}

// 统一宿主交换链重建入口（调用方必须持有 g.decodeLock；仅用于非 composition 的自建宿主）。
// 顺序固定：解绑 → 释放旧 RTV/旧 swap（含 g_host.swap 的引用）→ CreateHostSwapChain →
// g.swap = g_host.swap + AddRef → CreateRenderTarget → 回读交换链实际尺寸。
// swap/RTV 创建失败：解绑并释放全部呈现引用、置 deviceLost，直到新的 ML_Init 成功。
bool RebuildHostSwapChain(int targetW, int targetH, const char* reason)
{
    if (!g_host.dev || !g_host.ctx || !g_host.child)
    {
        Log("交换链重建跳过：%s（composition/无宿主设备，禁止直接重建宿主；target=%dx%d dev=%p ctx=%p child=%p）",
            reason ? reason : "未知", targetW, targetH, (void*)g_host.dev, (void*)g_host.ctx, (void*)g_host.child);
        return false;
    }
    if (targetW < 2 || targetH < 2)
    {
        StopPresentation("交换链重建目标尺寸无效", true);
        return false;
    }

    if (g.ctx)
    {
        g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
        g.ctx->Flush();
    }
    if (g.rtv) { g.rtv->Release(); g.rtv = nullptr; }
    if (g.swap) { g.swap->Release(); g.swap = nullptr; }
    if (g_host.swap) { g_host.swap->Release(); g_host.swap = nullptr; }
    g_presentPending = false;
    g.lastPresentOk = false;
    // 目标尺寸以真实子窗口客户区为准（Win32 全屏时 g_host.w/h 可能落后）；
    // GetClientRect 不可用时才使用调用方传入的目标尺寸。HDR 固定尺寸由 TargetSwapSizeFor 单独接管。
    int windowW = targetW;
    int windowH = targetH;
    RECT client = {};
    if (GetClientRect(g_host.child, &client) && client.right >= 2 && client.bottom >= 2)
    {
        windowW = client.right;
        windowH = client.bottom;
    }
    g_host.w = windowW;
    g_host.h = windowH;

    if (!CreateHostSwapChain())
    {
        StopPresentation("交换链重建失败（CreateSwapChain/颜色空间）", true);
        return false;
    }

    g.swap = g_host.swap;
    g.swap->AddRef();

    if (!CreateRenderTarget())
    {
        StopPresentation("交换链重建后 RTV 创建失败", true);
        return false;
    }

    DXGI_SWAP_CHAIN_DESC1 actual = {};
    if (FAILED(g_host.swap->GetDesc1(&actual)) || actual.Width < 2 || actual.Height < 2)
    {
        StopPresentation("交换链重建后读取实际尺寸失败", true);
        return false;
    }
    g.w = (int)actual.Width;
    g.h = (int)actual.Height;

    // 新 back buffer 内容未定义（常见绿/白）：先解绑、清黑并提交一帧，避免切换或重建时露出白屏/绿幕。
    if (g.ctx && g.rtv)
    {
        const float clear[4] = { 0.0f, 0.0f, 0.0f, 1.0f };
        g.ctx->OMSetRenderTargets(1, &g.rtv, nullptr);
        g.ctx->ClearRenderTargetView(g.rtv, clear);
        g.ctx->OMSetRenderTargets(0, nullptr, nullptr);
        const HRESULT hrPresent = g.swap->Present(0, DXGI_PRESENT_DO_NOT_WAIT);
        if (hrPresent == DXGI_ERROR_DEVICE_REMOVED || hrPresent == DXGI_ERROR_DEVICE_RESET)
        {
            StopPresentation("交换链重建后的首次 Present 遇到设备丢失", true);
            return false;
        }
    }

    Log("交换链已重建（%s）：实际 %dx%d fmt=%d hdr=%d downgraded=%d",
        reason ? reason : "未知", g.w, g.h, (int)actual.Format,
        g.hdrOutput ? 1 : 0, g_hdrDowngraded ? 1 : 0);
    return true;
}

}  // namespace

extern "C" __declspec(dllexport) int ML_HostChild(void* parent, int x, int y, int w, int h)
{
    if (!parent || w < 2 || h < 2)
    {
        return -1;
    }

    if (g_host.child)
    {
        return 0;
    }

    static bool classRegistered = false;
    if (!classRegistered)
    {
        WNDCLASSEXW wc = {};
        wc.cbSize = sizeof(wc);
        wc.style = CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = HostWndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = nullptr;           // 光标完全由 WM_SETCURSOR 决定
        wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);   // 黑底：避免首帧前/重排时闪白（对齐 moonlight-qt）
        wc.lpszClassName = L"MoonlightChildVideo";
        RegisterClassExW(&wc);
        classRegistered = true;
    }

    g_host.parent = (HWND)parent;
    g_host.x = x; g_host.y = y; g_host.w = w; g_host.h = h;

    // 顶层弹窗 + owner 关系：一定在主窗口之上，又不会抢焦点/进任务栏
    g_host.child = CreateWindowExW(
        WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
        L"MoonlightChildVideo", L"",
        WS_POPUP,
        x, y, w, h, g_host.parent, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (g_host.child)
    {
        ShowWindow(g_host.child, SW_SHOWNOACTIVATE);
        UpdateWindow(g_host.child);
        SetTimer(g_host.child, 1, 200, nullptr);
    }
    if (!g_host.child)
    {
        return -2;
    }

    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    const ULONGLONG d3dStart = GetTickCount64();
    const HRESULT d3dHr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                                            levels, 2, D3D11_SDK_VERSION,
                                            &g_host.dev, nullptr, &g_host.ctx);
    Log("D3D11CreateDevice hr=0x%08X 耗时 %llu ms", (unsigned)d3dHr, (unsigned long long)(GetTickCount64() - d3dStart));
    if (FAILED(d3dHr))
    {
        return -3;
    }

    if (!CreateHostSwapChain())
    {
        StopPresentation("宿主初始交换链创建失败", true);
        return -4;
    }

    HudInit(g_host.dev);
    HudSetOwner(g_host.child);

    if (ML_Init(g_host.dev, g_host.ctx, g_host.swap, w, h) != 0)
    {
        return -5;
    }

    return 0;
}

extern "C" __declspec(dllexport) void ML_MoveChild(int x, int y, int w, int h)
{
    if (!g_host.child || w < 2 || h < 2)
    {
        return;
    }

    const int oldW = g_host.w;
    const int oldH = g_host.h;

    g_host.x = x; g_host.y = y; g_host.w = w; g_host.h = h;
    SetWindowPos(g_host.child, nullptr, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);

    // 尺寸变了要重建 render target（否则 rtv 指向旧的 back buffer，画面全黑）
    if (w != oldW || h != oldH)
    {
        ML_Resize(w, h);
    }
}

extern "C" __declspec(dllexport) void ML_ShowChild(int visible)
{
    if (g_host.child)
    {
        ShowWindow(g_host.child, visible ? SW_SHOWNOACTIVATE : SW_HIDE);
    }
}

extern "C" __declspec(dllexport) void ML_DetachChild(void)
{
    if (g_host.child)
    {
        DestroyWindow(g_host.child);
        g_host.child = nullptr;
    }

    if (g_host.cursor) { DestroyCursor(g_host.cursor); g_host.cursor = nullptr; }
    if (g_host.swap) { g_host.swap->Release(); g_host.swap = nullptr; }
    if (g_host.ctx) { g_host.ctx->Release(); g_host.ctx = nullptr; }
    if (g_host.dev) { g_host.dev->Release(); g_host.dev = nullptr; }
    g_host.cursorId = -1;
}

// ---------------- 齿轮弹出菜单（Win32 TrackPopupMenu，天然在视频弹窗之上） ----------------
extern "C" __declspec(dllexport) int ML_ShowGearMenu(int* outWidth, int* outHeight, int* outKbps, int* outFullScreenToggle)
{
    static const struct { const wchar_t* label; int w; int h; } resolutions[] = {
        { L"1280 × 720",  1280, 720 },
        { L"1600 × 900",  1600, 900 },
        { L"1920 × 1080", 1920, 1080 },
        { L"2560 × 1440", 2560, 1440 },
        { L"3840 × 2160", 3840, 2160 },
    };

    static const int bitrates[] = { 10000, 20000, 30000, 50000, 80000 };

    if (outWidth) { *outWidth = 0; }
    if (outHeight) { *outHeight = 0; }
    if (outKbps) { *outKbps = 0; }
    if (outFullScreenToggle) { *outFullScreenToggle = 0; }

    HMENU root = CreatePopupMenu();

    HMENU resMenu = CreatePopupMenu();
    for (int i = 0; i < (int)(sizeof(resolutions) / sizeof(resolutions[0])); i++)
    {
        AppendMenuW(resMenu, MF_STRING, 100 + i, resolutions[i].label);
    }
    AppendMenuW(root, MF_POPUP, (UINT_PTR)resMenu, L"分辨率");

    HMENU brMenu = CreatePopupMenu();
    for (int i = 0; i < (int)(sizeof(bitrates) / sizeof(bitrates[0])); i++)
    {
        wchar_t label[64];
        swprintf_s(label, L"%d Mbps", bitrates[i] / 1000);
        AppendMenuW(brMenu, MF_STRING, 200 + i, label);
    }
    AppendMenuW(root, MF_POPUP, (UINT_PTR)brMenu, L"码率");

    AppendMenuW(root, MF_SEPARATOR, 0, nullptr);
    AppendMenuW(root, MF_STRING, 300, L"切换全屏 / 窗口");

    HWND menuOwner = GetAncestor(g_host.child, GA_ROOT);
    if (!menuOwner) { menuOwner = g_host.child; }
    SetForegroundWindow(menuOwner);

    POINT pt = {};
    GetCursorPos(&pt);

    int cmd = (int)TrackPopupMenu(root, TPM_RETURNCMD | TPM_NONOTIFY | TPM_LEFTALIGN | TPM_TOPALIGN,
                                  pt.x, pt.y, 0, menuOwner, nullptr);

    DestroyMenu(root);

    if (cmd >= 100 && cmd < 200)
    {
        const int i = cmd - 100;
        if (outWidth) { *outWidth = resolutions[i].w; }
        if (outHeight) { *outHeight = resolutions[i].h; }
        return 1;
    }

    if (cmd >= 200 && cmd < 300)
    {
        if (outKbps) { *outKbps = bitrates[cmd - 200]; }
        return 2;
    }

    if (cmd == 300)
    {
        if (outFullScreenToggle) { *outFullScreenToggle = 1; }
        return 3;
    }

    return 0;
}

// ---------------- Win32 版串流窗口用的子窗口（WS_CHILD，父窗口是纯 Win32 窗口） ----------------
extern "C" __declspec(dllexport) int ML_HostChildWin32(void* parent, int w, int h)
{
    if (!parent || w < 2 || h < 2)
    {
        return -1;
    }

    if (g_host.child)
    {
        return 0;
    }

    static bool classRegistered2 = false;
    if (!classRegistered2)
    {
        WNDCLASSEXW wc = {};
        wc.cbSize = sizeof(wc);
        wc.style = CS_HREDRAW | CS_VREDRAW;
        wc.lpfnWndProc = HostWndProc;
        wc.hInstance = GetModuleHandleW(nullptr);
        wc.hCursor = nullptr;
        wc.hbrBackground = (HBRUSH)GetStockObject(BLACK_BRUSH);   // 黑底：避免首帧前/重排时闪白（对齐 moonlight-qt）
        wc.lpszClassName = L"MoonlightChildVideoWin32";
        RegisterClassExW(&wc);
        classRegistered2 = true;
    }

    g_host.parent = (HWND)parent;
    g_host.x = 0; g_host.y = 0; g_host.w = w; g_host.h = h;

    g_host.child = CreateWindowExW(
        0,
        L"MoonlightChildVideoWin32", L"",
        WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
        0, 0, w, h, g_host.parent, nullptr, GetModuleHandleW(nullptr), nullptr);
    if (!g_host.child)
    {
        return -2;
    }

    ShowWindow(g_host.child, SW_SHOW);
    // TWF_FINETOUCH（不是 TWF_WANTPALM）：不做手掌拒绝，否则第二根手指会被当手掌剔掉，多点只剩单点
    BOOL touchOk = RegisterTouchWindow(g_host.child, TWF_FINETOUCH);

    // 关掉本机的触摸视觉反馈（触点圆点、长按圆环、点击方框）：
    // 否则手指按住时本地画一个、远程光标再画一个，看起来就是"两个指示标"。
    {
        BOOL off = FALSE;
        const FEEDBACK_TYPE kFeedback[] = {
            FEEDBACK_TOUCH_CONTACTVISUALIZATION,
            FEEDBACK_TOUCH_TAP,
            FEEDBACK_TOUCH_DOUBLETAP,
            FEEDBACK_TOUCH_PRESSANDHOLD,
            FEEDBACK_TOUCH_RIGHTTAP,
            FEEDBACK_GESTURE_PRESSANDTAP,
        };
        for (auto type : kFeedback)
        {
            SetWindowFeedbackSetting(g_host.child, type, 0, sizeof(off), &off);
        }
    }
    // 记录进入串流时刻：第一次触摸系统会先合成鼠标，预热窗口内丢弃它（见 HostWndProc）
    g_touchPrewarmTick = GetTickCount();
    g_touchPrewarmArmed = true;
    SLogTouch("RegisterTouchWindow=%d IsTouchWindow=%d hwnd=%p", (int)touchOk, (int)IsTouchWindow(g_host.child, nullptr), (void*)g_host.child);
    SetTimer(g_host.child, 1, 200, nullptr);

    // 键盘：低级钩子（能拿到 Win 键的按下与抬起，并吞掉本地系统动作）
    g_kbRoot = GetAncestor((HWND)parent, GA_ROOT);
    g_kbSwallow = true;
    EnsureKeyboardHook();

    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    const ULONGLONG d3dStart = GetTickCount64();
    const HRESULT d3dHr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags,
                                            levels, 2, D3D11_SDK_VERSION,
                                            &g_host.dev, nullptr, &g_host.ctx);
    Log("D3D11CreateDevice hr=0x%08X 耗时 %llu ms", (unsigned)d3dHr, (unsigned long long)(GetTickCount64() - d3dStart));
    if (FAILED(d3dHr))
    {
        return -3;
    }

    if (!CreateHostSwapChain())
    {
        StopPresentation("宿主初始交换链创建失败", true);
        return -4;
    }

    HudInit(g_host.dev);
    HudSetOwner(g_host.child);

    if (ML_Init(g_host.dev, g_host.ctx, g_host.swap, w, h) != 0)
    {
        return -5;
    }

    return 0;
}
// 让外层窗口也能用同一套主机光标（避免鼠标移到标题栏/边框时指针跳回系统箭头）
extern "C" __declspec(dllexport) int ML_GetMouseButtons(void)
{
    int mask = 0;
    if (g_leftDown)  { mask |= 1; }
    if (g_rightDown) { mask |= 2; }
    if (g_midDown)   { mask |= 4; }
    return mask;
}

extern "C" __declspec(dllexport) void ML_SetMouseSensitivity(double value)
{
    if (value < 0.1)
    {
        value = 0.1;
    }
    if (value > 4.0)
    {
        value = 4.0;
    }
    g_mouseSensitivity = value;
}

extern "C" __declspec(dllexport) void ML_SetPointerLock(int locked)
{
    const bool on = locked != 0;
    if (on == g_pointerLocked)
    {
        return;
    }

    g_pointerLocked = on;
    g_hasLastMouse = false;   // 切换后第一帧只当锚点

    if (g_host.child)
    {
        if (on)
        {
            SetTimer(g_host.child, 3, 16, nullptr);   // 16ms：发位移 + 归中
            LockedMouseSendAndCenter();
        }
        else
        {
            KillTimer(g_host.child, 3);
        }
    }
}

extern "C" __declspec(dllexport) void ML_SetGearEnabled(int enabled)
{
    g_gearEnabled = enabled != 0;
    if (!g_gearEnabled)
    {
        HudSetGearVisible(0);
    }
}
extern "C" __declspec(dllexport) int ML_GetVideoInfo(int* outCodec, int* outHardware)
{
    if (g.pyrowaveActive.load() != 0)
    {
        if (outCodec) { *outCodec = 4; }   // 4 = PyroWave（实验性帧内编码）
        if (outHardware) { *outHardware = g.pyrowaveActive.load() == 2 ? 1 : 0; }
        return 0;
    }

    if (outCodec)
    {
        // g.codecId 是 AVCodecID（H264=27 / HEVC=173 / AV1=226），归一化成 1/2/3
        switch (g.codecId)
        {
        case AV_CODEC_ID_H264: *outCodec = 1; break;
        case AV_CODEC_ID_HEVC: *outCodec = 2; break;
        case AV_CODEC_ID_AV1:  *outCodec = 3; break;
        default:               *outCodec = 0; break;
        }
    }

    if (outHardware)
    {
        *outHardware = g.software ? 0 : 1;
    }

    return 0;
}

// PyroWave 活动标志（mlsession 在解码器创建/销毁时调用），供 ML_GetVideoInfo 与 UI 查询
extern "C" __declspec(dllexport) void ML_SetPyrowaveMode(int active)
{
    // 0=关；1=CPU readback；2=GPU 零拷贝（共享纹理）
    g.pyrowaveActive = active >= 0 && active <= 2 ? active : 1;
    Log("PyroWave mode=%d", (int)(g.pyrowaveActive.load()));
}

// PyroWave：外部解码器上报解码耗时（喂给性能浮层的"解码"项）
extern "C" __declspec(dllexport) void ML_ReportDecodeMs(double ms)
{
    if (ms >= 0.0)
    {
        g.lastDecodeMs = ms;
    }
}

// PyroWave：解码器输出的 YUV420P 平面直接上屏（sws → NV12 纹理 → Present）。
// mlsession 在同一 DLL 内调用；PyroWave 模式下 mlrender 的解码队列是空的，不会并发 DrawFrame。
extern "C" __declspec(dllexport) int ML_PushYuvFrame(const void* y, const void* u, const void* v,
                                                      int yStride, int uStride, int vStride,
                                                      int width, int height)
{
    if (!y || !u || !v || width <= 0 || height <= 0)
    {
        return -1;
    }

    AVFrame frame = {};
    frame.width = width;
    frame.height = height;
    frame.format = AV_PIX_FMT_YUV420P;
    frame.data[0] = (uint8_t*)y;
    frame.data[1] = (uint8_t*)u;
    frame.data[2] = (uint8_t*)v;
    frame.linesize[0] = yStride;
    frame.linesize[1] = uStride;
    frame.linesize[2] = vStride;

    std::lock_guard<std::mutex> lock(g.decodeLock);
    if (!g.dev || !g.ctx)
    {
        return -1;
    }
    DrawFrame(&frame);
    return 0;
}

// ---------------- PyroWave GPU 互操作：D3D11 共享 NV12 纹理 ----------------
// mlsession 用 pyrowave_image_create 导入这块纹理的 NT handle，Vulkan 直接解码进同一块显存，
// 解完再把它拷到上屏纹理（零拷贝，不需要 GPU→CPU 回读）。
static ID3D11Texture2D* g_pyroSharedTex = nullptr;
static HANDLE g_pyroSharedHandle = nullptr;
static ID3D11Texture2D* g_pyroStagingTex = nullptr;

extern "C" __declspec(dllexport) void ML_PyroDestroyShared(void)
{
    std::lock_guard<std::mutex> lock(g.decodeLock);
    // SRV 先释放（它们引用纹理）
    if (g.srvY) { g.srvY->Release(); g.srvY = nullptr; }
    if (g.srvUV) { g.srvUV->Release(); g.srvUV = nullptr; }
    if (g.srvCb) { g.srvCb->Release(); g.srvCb = nullptr; }
    if (g.srvCr) { g.srvCr->Release(); g.srvCr = nullptr; }
    g.pyroSrv3Ready = false;

    // 关键：SRV 被清掉了，必须让 copyTex 缓存失效，否则重连后 EnsureCopyTexture
    // 命中缓存不重建 SRV，PresentFrame 绑 nullptr 采样 → YUV(0,0,0) 整屏绿。
    g.copyW = g.copyH = 0;
    g.copyTenBit = false;

    if (g_pyroStagingTex)
    {
        g_pyroStagingTex->Release();
        g_pyroStagingTex = nullptr;
    }
    if (g_pyroSharedTex)
    {
        g_pyroSharedTex->Release();
        g_pyroSharedTex = nullptr;
    }
    if (g_pyroSharedHandle)
    {
        CloseHandle(g_pyroSharedHandle);
        g_pyroSharedHandle = nullptr;
    }
}

// 取上屏 D3D11 设备所在适配器的 LUID（给 PyroWave 选同一块 GPU）
extern "C" __declspec(dllexport) void ML_GetAdapterLuid(unsigned char* out8)
{
    if (!out8 || !g.dev)
    {
        return;
    }

    IDXGIDevice* dxgiDev = nullptr;
    if (SUCCEEDED(g.dev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev)) && dxgiDev)
    {
        IDXGIAdapter* adapter = nullptr;
        if (SUCCEEDED(dxgiDev->GetAdapter(&adapter)) && adapter)
        {
            DXGI_ADAPTER_DESC desc = {};
            if (SUCCEEDED(adapter->GetDesc(&desc)))
            {
                memcpy(out8, &desc.AdapterLuid, 8);
            }
            adapter->Release();
        }
        dxgiDev->Release();
    }
}

extern "C" __declspec(dllexport) void* ML_PyroCreateShared(int width, int height)
{
    if (!g.dev || width <= 0 || height <= 0)
    {
        return nullptr;
    }

    ML_PyroDestroyShared();

    std::lock_guard<std::mutex> lock(g.decodeLock);
    if (!EnsureCopyTexture(width, height))
    {
        Log("PyroWave: 上屏纹理准备失败");
        return nullptr;
    }

    // 诊断：NV12 共享纹理需要驱动显式支持（D3D11.4 的 ExtendedNV12SharedTextureSupported）
    D3D11_FEATURE_DATA_D3D11_OPTIONS4 options4 = {};
    if (SUCCEEDED(g.dev->CheckFeatureSupport(D3D11_FEATURE_D3D11_OPTIONS4, &options4, sizeof(options4))))
    {
        Log("PyroWave: ExtendedNV12SharedTextureSupported=%d", (int)options4.ExtendedNV12SharedTextureSupported);
    }
    else
    {
        Log("PyroWave: 查询 D3D11_OPTIONS4 失败");
    }

    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width = (UINT)width;
    desc.Height = (UINT)height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_NV12;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;

    ID3D11Texture2D* tex = nullptr;
    HRESULT hr = g.dev->CreateTexture2D(&desc, nullptr, &tex);
    if (FAILED(hr) || !tex)
    {
        Log("PyroWave: 创建共享 NV12 纹理失败 0x%08X", (unsigned)hr);
        return nullptr;
    }

    IDXGIResource1* res = nullptr;
    hr = tex->QueryInterface(__uuidof(IDXGIResource1), (void**)&res);
    if (FAILED(hr) || !res)
    {
        Log("PyroWave: QueryInterface(IDXGIResource1) 失败 0x%08X", (unsigned)hr);
        tex->Release();
        return nullptr;
    }

    HANDLE handle = nullptr;
    hr = res->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &handle);
    res->Release();
    if (FAILED(hr) || !handle)
    {
        Log("PyroWave: CreateSharedHandle 失败 0x%08X", (unsigned)hr);
        tex->Release();
        return nullptr;
    }

    g_pyroSharedTex = tex;
    g_pyroSharedHandle = handle;
    Log("PyroWave: 共享纹理就绪 %dx%d（handle=%p）", width, height, handle);
    return handle;
}

// 方案 B：拆成单平面共享纹理（R8 的 Y / R8 的 Cb / R8 的 Cr），
// 避免"整张 NV12 跨 API 导入"在 NVIDIA 上的平面布局不一致问题。
static ID3D11Texture2D* g_pyroSharedTexY = nullptr;
static HANDLE g_pyroSharedHandleY = nullptr;

static HANDLE CreateSharedPlane(int width, int height, DXGI_FORMAT format, ID3D11Texture2D** outTex)
{
    D3D11_TEXTURE2D_DESC desc = {};
    desc.Width = (UINT)width;
    desc.Height = (UINT)height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = format;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    desc.MiscFlags = D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED;

    ID3D11Texture2D* tex = nullptr;
    HRESULT hr = g.dev->CreateTexture2D(&desc, nullptr, &tex);
    if (FAILED(hr) || !tex)
    {
        Log("PyroWave: 创建共享平面纹理失败 fmt=%d 0x%08X", (int)format, (unsigned)hr);
        return nullptr;
    }

    IDXGIResource1* res = nullptr;
    hr = tex->QueryInterface(__uuidof(IDXGIResource1), (void**)&res);
    if (FAILED(hr) || !res)
    {
        tex->Release();
        return nullptr;
    }

    HANDLE handle = nullptr;
    hr = res->CreateSharedHandle(nullptr, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, nullptr, &handle);
    res->Release();
    if (FAILED(hr) || !handle)
    {
        tex->Release();
        return nullptr;
    }

    *outTex = tex;
    Log("PyroWave: 共享平面纹理就绪 fmt=%d %dx%d（handle=%p）", (int)format, width, height, handle);
    return handle;
}

extern "C" __declspec(dllexport) void* ML_PyroCreateSharedY(int width, int height)
{
    std::lock_guard<std::mutex> lock(g.decodeLock);
    if (!g.dev || width <= 0 || height <= 0)
    {
        return nullptr;
    }

    if (!EnsureCopyTexture(width, height))
    {
        return nullptr;
    }

    if (g_pyroSharedTexY) { g_pyroSharedTexY->Release(); g_pyroSharedTexY = nullptr; }
    if (g_pyroSharedHandleY) { CloseHandle(g_pyroSharedHandleY); g_pyroSharedHandleY = nullptr; }
    // HDR 会话用 R16_UNORM：pyrowave.h 明确 R16 “more or less required for HDR10”，
    // 而 R8 会走 dithering（纯色区出现噪点/杂色）。
    const DXGI_FORMAT planeFormat = (g.hdrFormat.load() != 0) ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
    g_pyroSharedHandleY = CreateSharedPlane(width, height, planeFormat, &g_pyroSharedTexY);
    return g_pyroSharedHandleY;
}

static ID3D11Texture2D* g_pyroTexCb = nullptr;
static ID3D11Texture2D* g_pyroTexCr = nullptr;
static HANDLE g_pyroSharedHandleCb = nullptr;
static HANDLE g_pyroSharedHandleCr = nullptr;

extern "C" __declspec(dllexport) void* ML_PyroCreateSharedCb(int width, int height)
{
    if (!g.dev || width <= 0 || height <= 0)
    {
        return nullptr;
    }

    if (g_pyroTexCb) { g_pyroTexCb->Release(); g_pyroTexCb = nullptr; }
    if (g_pyroSharedHandleCb) { CloseHandle(g_pyroSharedHandleCb); }
    const DXGI_FORMAT chromaFormat = (g.hdrFormat.load() != 0) ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
    g_pyroSharedHandleCb = CreateSharedPlane((width + 1) / 2, (height + 1) / 2, chromaFormat, &g_pyroTexCb);
    return g_pyroSharedHandleCb;
}

extern "C" __declspec(dllexport) void* ML_PyroCreateSharedCr(int width, int height)
{
    if (!g.dev || width <= 0 || height <= 0)
    {
        return nullptr;
    }

    if (g_pyroTexCr) { g_pyroTexCr->Release(); g_pyroTexCr = nullptr; }
    if (g_pyroSharedHandleCr) { CloseHandle(g_pyroSharedHandleCr); }
    const DXGI_FORMAT chromaFormatCr = (g.hdrFormat.load() != 0) ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM;
    g_pyroSharedHandleCr = CreateSharedPlane((width + 1) / 2, (height + 1) / 2, chromaFormatCr, &g_pyroTexCr);
    return g_pyroSharedHandleCr;
}

extern "C" __declspec(dllexport) int ML_PyroPresentShared3(void)
{
    std::lock_guard<std::mutex> lock(g.decodeLock);
    if (!g.dev || !g.ctx || !g_pyroSharedTexY || !g_pyroTexCb || !g_pyroTexCr)
    {
        return -1;
    }

    D3D11_TEXTURE2D_DESC planeDesc = {};
    g_pyroSharedTexY->GetDesc(&planeDesc);
    if (!g.pyroSrv3Ready.load())
    {
        if (g.srvY) { g.srvY->Release(); g.srvY = nullptr; }
        if (g.srvUV) { g.srvUV->Release(); g.srvUV = nullptr; }
        if (g.srvCb) { g.srvCb->Release(); g.srvCb = nullptr; }
        if (g.srvCr) { g.srvCr->Release(); g.srvCr = nullptr; }

        D3D11_SHADER_RESOURCE_VIEW_DESC sd = {};
        sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        sd.Texture2D.MostDetailedMip = 0;
        sd.Texture2D.MipLevels = 1;
        // SRV 格式必须和纹理实际格式一致：HDR 是 R16_UNORM，
        // 写死 R8_UNORM 会让 CreateShaderResourceView 失败 → 采样全 0 → 绿屏。
        sd.Format = planeDesc.Format;

        HRESULT srvHr = g.dev->CreateShaderResourceView(g_pyroSharedTexY, &sd, &g.srvY);
        HRESULT srvHr2 = g.dev->CreateShaderResourceView(g_pyroTexCb, &sd, &g.srvCb);
        HRESULT srvHr3 = g.dev->CreateShaderResourceView(g_pyroTexCr, &sd, &g.srvCr);

        if (FAILED(srvHr) || FAILED(srvHr2) || FAILED(srvHr3))
        {
            Log("PyroWave: present3 SRV 创建失败 fmt=%d hr=0x%08X/0x%08X/0x%08X",
                (int)planeDesc.Format, (unsigned)srvHr, (unsigned)srvHr2, (unsigned)srvHr3);
            return -2;
        }

        g.pyroSrv3Ready = true;
        Log("PyroWave: present3 SRV 就绪 Y=%p Cb=%p Cr=%p fmt=%d",
            (void*)g.srvY, (void*)g.srvCb, (void*)g.srvCr, (int)planeDesc.Format);
    }

    PublishStreamSize(planeDesc.Width, planeDesc.Height);
    PresentFrame();
    return 0;
}

// 释放三平面共享纹理（每次重建串流都要调用，否则第二次串流 SRV 指向已销毁纹理 → 绿屏）
extern "C" __declspec(dllexport) void ML_PyroDestroyPlanes(void)
{
    std::lock_guard<std::mutex> lock(g.decodeLock);
    // SRV 必须一起释放并把 ready 标志清掉：否则新会话沿用旧 SRV（指向已销毁纹理）→ 绿屏
    if (g.srvY) { g.srvY->Release(); g.srvY = nullptr; }
    if (g.srvCb) { g.srvCb->Release(); g.srvCb = nullptr; }
    if (g.srvCr) { g.srvCr->Release(); g.srvCr = nullptr; }
    g.pyroSrv3Ready = false;

    g.copyW = g.copyH = 0;   // 同 ML_PyroDestroyShared：SRV 没了就别再命中 copyTex 缓存
    g.copyTenBit = false;

    if (g_pyroSharedTexY) { g_pyroSharedTexY->Release(); g_pyroSharedTexY = nullptr; }
    if (g_pyroSharedHandleY) { CloseHandle(g_pyroSharedHandleY); g_pyroSharedHandleY = nullptr; }
    if (g_pyroTexCb) { g_pyroTexCb->Release(); g_pyroTexCb = nullptr; }
    if (g_pyroTexCr) { g_pyroTexCr->Release(); g_pyroTexCr = nullptr; }
    if (g_pyroSharedHandleCb) { CloseHandle(g_pyroSharedHandleCb); g_pyroSharedHandleCb = nullptr; }
    if (g_pyroSharedHandleCr) { CloseHandle(g_pyroSharedHandleCr); g_pyroSharedHandleCr = nullptr; }
}

extern "C" __declspec(dllexport) int ML_PyroPresentShared(void)
{
    std::lock_guard<std::mutex> lock(g.decodeLock);
    if (!g.dev || !g.ctx || !g_pyroSharedTex)
    {
        return -1;
    }

    D3D11_TEXTURE2D_DESC desc = {};
    g_pyroSharedTex->GetDesc(&desc);
    const int w = (int)desc.Width;
    const int h = (int)desc.Height;
    if (!EnsureCopyTexture(w, h))
    {
        return -1;
    }

    // 诊断路径：staging 读回共享纹理（Vulkan 解码结果）→ CPU 上传 → 上屏。
    // 用来区分"Vulkan 写入的平面布局问题"和"D3D11 GPU 拷贝的跨 API 同步问题"。
    if (!g_pyroStagingTex)
    {
        desc.Usage = D3D11_USAGE_STAGING;
        desc.BindFlags = 0;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        desc.MiscFlags = 0;
        if (FAILED(g.dev->CreateTexture2D(&desc, nullptr, &g_pyroStagingTex)) || !g_pyroStagingTex)
        {
            Log("PyroWave: staging 纹理创建失败");
            return -1;
        }
        Log("PyroWave: staging 读回路径启用（%dx%d）", w, h);
    }

    g.ctx->CopyResource(g_pyroStagingTex, g_pyroSharedTex);
    // D3D11 的 NV12 两个平面共用同一子资源，UV 紧接 RowPitch * Height 字节的 Y。
    D3D11_MAPPED_SUBRESOURCE mapped = {};
    const HRESULT mapHr = g.ctx->Map(g_pyroStagingTex, 0, D3D11_MAP_READ, 0, &mapped);
    if (FAILED(mapHr))
    {
        Log("PyroWave: staging Map(NV12) 失败 hr=0x%08X（%dx%d）", (unsigned)mapHr, w, h);
        return -1;
    }

    g.ctx->UpdateSubresource(g.copyTex, 0, nullptr, mapped.pData, mapped.RowPitch, 0);
    g.ctx->Unmap(g_pyroStagingTex, 0);
    PublishStreamSize(desc.Width, desc.Height);
    PresentFrame();
    return 0;
}
