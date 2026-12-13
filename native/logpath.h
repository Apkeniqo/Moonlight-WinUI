#pragma once
// 统一的日志文件选择：和 C# 侧 DiagLog / AppDataStore 保持同一套候选顺序
//   %LOCALAPPDATA%\MoonlightForPC  →  %TEMP%\MoonlightForPC  →  exe 目录
//
// 为什么不能直接写 exe 目录：安装版在 C:\Program Files，普通权限用户写不进去。
// 以前 decoder.log 等直接拼 GetModuleFileNameA 的目录，在安装版上 fopen 静默失败，
// 日志全丢（更糟的是 C# 侧有未保护的写入会抛异常，见 HANDOFF §4 #30）。
// 这里写失败只返回 nullptr，调用方静默跳过——日志绝不允许影响串流。
//
// 编译：所有 native/*.cpp 都在 native 目录下编译，直接 #include "logpath.h"。

#include <windows.h>
#include <cstdio>
#include <cstring>

/// 以追加方式打开日志文件；目录逐级降级，全失败返回 nullptr。
inline FILE* ML_OpenLogFile(const char* fileName)
{
    // 镜像目录：客户端设置里指定后（C# 通过 ML_LOG_DIR 环境变量传进来），
    // 日志优先写到这里。远程排障时把它设成对方机器可读的共享路径即可拿到客户端日志。
    char mirror[MAX_PATH] = {};
    if (GetEnvironmentVariableA("ML_LOG_DIR", mirror, MAX_PATH) > 0 && mirror[0])
    {
        char mpath[MAX_PATH] = {};
        CreateDirectoryA(mirror, nullptr);
        sprintf_s(mpath, sizeof(mpath), "%s\\%s", mirror, fileName);
        FILE* mf = nullptr;
        if (fopen_s(&mf, mpath, "a") == 0 && mf)
        {
            return mf;
        }
    }

    char path[MAX_PATH] = {};

    char la[MAX_PATH] = {};
    if (GetEnvironmentVariableA("LOCALAPPDATA", la, MAX_PATH) > 0 && la[0])
    {
        sprintf_s(path, sizeof(path), "%s\\MoonlightForPC", la);
        CreateDirectoryA(path, nullptr);
        sprintf_s(path, sizeof(path), "%s\\MoonlightForPC\\%s", la, fileName);

        FILE* f = nullptr;
        if (fopen_s(&f, path, "a") == 0 && f)
        {
            return f;
        }
    }

    char tmp[MAX_PATH] = {};
    if (GetTempPathA(MAX_PATH, tmp) > 0 && tmp[0])
    {
        sprintf_s(path, sizeof(path), "%sMoonlightForPC", tmp);
        CreateDirectoryA(path, nullptr);
        sprintf_s(path, sizeof(path), "%sMoonlightForPC\\%s", tmp, fileName);

        FILE* f = nullptr;
        if (fopen_s(&f, path, "a") == 0 && f)
        {
            return f;
        }
    }

    // 最后兜底：exe 目录（安装版大概率也写不进，但保留旧行为）
    GetModuleFileNameA(nullptr, path, MAX_PATH);
    char* slash = strrchr(path, '\\');
    if (slash)
    {
        *(slash + 1) = 0;
    }
    strcat_s(path, fileName);

    FILE* f = nullptr;
    if (fopen_s(&f, path, "a") == 0 && f)
    {
        return f;
    }

    return nullptr;
}

/// 拼出某个文件的完整路径（dump 等不能用 FILE* 的通道）。返回 true = 在可写目录里。
inline bool ML_LogFilePath(char* out, size_t cap, const char* fileName)
{
    if (!out || cap == 0)
    {
        return false;
    }

    out[0] = 0;

    char la[MAX_PATH] = {};
    if (GetEnvironmentVariableA("LOCALAPPDATA", la, MAX_PATH) > 0 && la[0])
    {
        sprintf_s(out, cap, "%s\\MoonlightForPC", la);
        CreateDirectoryA(out, nullptr);
        sprintf_s(out, cap, "%s\\MoonlightForPC\\%s", la, fileName);
        return true;
    }

    char tmp[MAX_PATH] = {};
    if (GetTempPathA(MAX_PATH, tmp) > 0 && tmp[0])
    {
        sprintf_s(out, cap, "%sMoonlightForPC", tmp);
        CreateDirectoryA(out, nullptr);
        sprintf_s(out, cap, "%sMoonlightForPC\\%s", tmp, fileName);
        return true;
    }

    GetModuleFileNameA(nullptr, out, (DWORD)cap);
    char* slash = strrchr(out, '\\');
    if (slash)
    {
        *(slash + 1) = 0;
    }
    strcat_s(out, cap, fileName);
    return false;
}
