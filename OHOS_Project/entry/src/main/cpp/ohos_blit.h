#ifndef OHOS_BLIT_H
#define OHOS_BLIT_H

#include <cstdint>

// See ohos_blit.cpp. All functions return 0 on success and a negative code on failure,
// and must be called from the XComponent callback thread.
extern "C" {
int32_t OhosBlit_Create(void *nativeWindow, int32_t width, int32_t height);
int32_t OhosBlit_Clear(float red, float green, float blue, float alpha);
int32_t OhosBlit_Present(const void *rgba, int32_t width, int32_t height);
int32_t OhosBlit_Swap();
int32_t OhosBlit_Query(char *out, int32_t capacity);
void OhosBlit_Destroy();
}

#endif // OHOS_BLIT_H
