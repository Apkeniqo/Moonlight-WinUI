#pragma once
#include <windows.h>
#include <chrono>
#include <cstdint>

// One handle per worker; never spin or block the window message pump.
class FrameTimer final
{
    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                                         TIMER_MODIFY_STATE | SYNCHRONIZE);
    int wakeOverheadUs = 0;
public:
    using Clock = std::chrono::steady_clock;
    FrameTimer() = default;
    FrameTimer(const FrameTimer&) = delete;
    FrameTimer& operator=(const FrameTimer&) = delete;
    ~FrameTimer() { if (timer) { CloseHandle(timer); } }

    bool WaitUntil(Clock::time_point deadline)
    {
        if (!timer) { return false; }
        const auto us = std::chrono::duration_cast<std::chrono::microseconds>(deadline - Clock::now()).count();
        if (us <= 0) { return true; }
        LARGE_INTEGER due{};
        due.QuadPart = -10 * us;
        if (!SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE)) { return false; }
        return WaitForSingleObject(timer, static_cast<DWORD>(us / 1000 + 2)) == WAIT_OBJECT_0;
    }

    // A sub-millisecond wait can overshoot by more than the jitter it is
    // meant to remove. Account for measured scheduler overhead on this worker.
    void SmoothUntil(Clock::time_point deadline)
    {
        using namespace std::chrono;
        const auto target = deadline - microseconds(wakeOverheadUs);
        if (target - Clock::now() < microseconds(150) || !WaitUntil(target)) { return; }
        const auto late = duration_cast<microseconds>(Clock::now() - target).count();
        if (late >= 0 && late < 1000) { wakeOverheadUs = (wakeOverheadUs * 7 + static_cast<int>(late)) / 8; }
    }
};

// PyroWave presents directly on VideoDec. Track actual cadence rather than
// accumulating delay when Sunshine sends faster or slower than requested.
class FrameCadence final
{
    double previousUs = 0, periodUs = 0, phaseUs = 0;
    uint32_t previousFrame = 0;
public:
    int DelayUs(double readyUs, uint32_t frame, int fps, bool queued)
    {
        const double dt = readyUs - previousUs;
        const bool reset = !periodUs || frame != previousFrame + 1u || queued ||
                           dt <= 0 || dt > 1.75 * periodUs;
        previousUs = readyUs;
        previousFrame = frame;
        if (reset)
        {
            phaseUs = readyUs;
            periodUs = fps > 0 ? 1e6 / fps : 0;
            return 0;
        }
        // Use the unpaced ready times, not timer wakeup times, for feedback.
        const double expected = phaseUs + periodUs;
        periodUs += (dt - periodUs) / 16;
        phaseUs = expected + (readyUs - expected) / 4;
        const double early = phaseUs - readyUs;
        if (early < 150) { return 0; }
        const double budget = periodUs < 6000 ? periodUs / 4 : 1500;
        return static_cast<int>(early < budget ? early : budget);
    }
};
