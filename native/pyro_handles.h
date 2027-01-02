#pragma once
#include <windows.h>

// CreateSharedHandle returns an owned NT handle. Granite closes it on successful
// import. Track each slot independently: Windows can immediately reuse its value.
struct PyroHandles {
    enum Plane { Y, Cb, Cr, Packed, Count };
    HANDLE slots[Count]{};
    void imported(int plane) { slots[plane] = nullptr; }
    void release(int plane) {
        HANDLE h = slots[plane];
        slots[plane] = nullptr;
        if (h) CloseHandle(h);
    }
};
