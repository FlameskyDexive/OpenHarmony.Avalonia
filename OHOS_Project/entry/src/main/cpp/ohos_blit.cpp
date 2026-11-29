/*
 * Software-render presentation for the Avalonia OpenHarmony backend.
 *
 * Avalonia composites into a CPU framebuffer (RGBA8888, top-down rows). This unit uploads it to the
 * XComponent surface with EGL/GLES and is deliberately implemented in the native host library:
 * the backend used to resolve EGL through eglGetProcAddress at run time, and on HarmonyOS those entry
 * points do not share state with the public, link-time-bound EGL symbols. Its eglMakeCurrent "succeeded"
 * while the real EGL had no current context, so nothing ever reached the screen.
 * Functions here are bound at link time, exactly like a plain NDK XComponent app.
 */
#include "ohos_blit.h"

#include <egl/egl.h>
#include <gles3/gl3.h>
#include <hilog/log.h>
#include <native_window/external_window.h>
#include <cstdint>
#include <cstdio>
#include <cstring>

namespace {
constexpr uint32_t BLIT_DOMAIN = 0xE001;
constexpr const char *BLIT_TAG = "OhosBlit";

// GLSL ES 1.00: accepted by both ES 2 and ES 3 contexts, so one shader serves either fallback.
// The framebuffer's first row is the top of the window, so texture row 0 is mapped to the top edge.
const char *kVertexSource = "attribute vec3 aPosition;\n"
                            "attribute vec2 aTexCoord;\n"
                            "varying vec2 vTexCoord;\n"
                            "void main() {\n"
                            "    vTexCoord = aTexCoord;\n"
                            "    gl_Position = vec4(aPosition, 1.0);\n"
                            "}\n";
const char *kFragmentSource = "precision mediump float;\n"
                              "varying vec2 vTexCoord;\n"
                              "uniform sampler2D uFramebuffer;\n"
                              "void main() {\n"
                              "    gl_FragColor = texture2D(uFramebuffer, vTexCoord);\n"
                              "}\n";

// clip-space quad: x, y, unused z, u, v
const GLfloat kVertices[] = {
    -1.0F, 1.0F, 0.0F, 0.0F, 0.0F, // top-left
    -1.0F, -1.0F, 0.0F, 0.0F, 1.0F, // bottom-left
    1.0F, -1.0F, 0.0F, 1.0F, 1.0F, // bottom-right
    1.0F, 1.0F, 0.0F, 1.0F, 0.0F // top-right
};
const GLuint kIndices[] = { 0, 1, 2, 2, 3, 0 };

struct BlitState {
    EGLDisplay display = EGL_NO_DISPLAY;
    EGLSurface surface = EGL_NO_SURFACE;
    EGLContext context = EGL_NO_CONTEXT;
    GLuint program = 0;
    GLuint buffer = 0;
    GLuint indexBuffer = 0;
    GLuint texture = 0;
    GLint textureLocation = -1;
    int32_t textureWidth = 0;
    int32_t textureHeight = 0;
    int contextVersion = 0;
    bool ready = false;
};

BlitState g_state;

void LogError(const char *message, int32_t code)
{
    OH_LOG_Print(LOG_APP, LOG_ERROR, BLIT_DOMAIN, BLIT_TAG, "%{public}s (code %{public}d, eglError 0x%{public}x)", message,
                 code, eglGetError());
}

GLuint CompileShader(GLenum type, const char *source)
{
    GLuint shader = glCreateShader(type);
    glShaderSource(shader, 1, &source, nullptr);
    glCompileShader(shader);
    GLint compiled = GL_FALSE;
    glGetShaderiv(shader, GL_COMPILE_STATUS, &compiled);
    if (compiled != GL_TRUE) {
        char log[512];
        glGetShaderInfoLog(shader, sizeof(log), nullptr, log);
        OH_LOG_Print(LOG_APP, LOG_ERROR, BLIT_DOMAIN, BLIT_TAG, "shader compile failed: %{public}s", log);
        glDeleteShader(shader);
        return 0;
    }
    return shader;
}

bool BuildProgram()
{
    GLuint vertex = CompileShader(GL_VERTEX_SHADER, kVertexSource);
    GLuint fragment = CompileShader(GL_FRAGMENT_SHADER, kFragmentSource);
    if (vertex == 0 || fragment == 0) {
        if (vertex != 0) {
            glDeleteShader(vertex);
        }
        if (fragment != 0) {
            glDeleteShader(fragment);
        }
        return false;
    }
    GLuint program = glCreateProgram();
    glAttachShader(program, vertex);
    glAttachShader(program, fragment);
    // Never rely on implicit attribute numbering: GLSL ES 1.00 leaves it to the compiler, and on HarmonyOS
    // (Mali / DGLES) the order came out reversed, which swapped position and texture coordinates and
    // squeezed the picture into one quadrant.
    glBindAttribLocation(program, 0, "aPosition");
    glBindAttribLocation(program, 1, "aTexCoord");
    glLinkProgram(program);
    GLint linked = GL_FALSE;
    glGetProgramiv(program, GL_LINK_STATUS, &linked);
    glDeleteShader(vertex);
    glDeleteShader(fragment);
    if (linked != GL_TRUE) {
        char log[512];
        glGetProgramInfoLog(program, sizeof(log), nullptr, log);
        OH_LOG_Print(LOG_APP, LOG_ERROR, BLIT_DOMAIN, BLIT_TAG, "program link failed: %{public}s", log);
        glDeleteProgram(program);
        return false;
    }
    g_state.program = program;
    g_state.textureLocation = glGetUniformLocation(program, "uFramebuffer");
    return true;
}
} // namespace

int32_t OhosBlit_Create(void *nativeWindow, int32_t width, int32_t height)
{
    OhosBlit_Destroy();

    // The EGL window surface takes the native window's buffer geometry, which is not guaranteed to match
    // the XComponent size (a mismatch makes the compositor scale the surface and shrinks the picture).
    auto *native = static_cast<OHNativeWindow *>(nativeWindow);
    int32_t geometryWidth = 0;
    int32_t geometryHeight = 0;
    OH_NativeWindow_NativeWindowHandleOpt(native, GET_BUFFER_GEOMETRY, &geometryWidth, &geometryHeight);
    OH_LOG_Print(LOG_APP, LOG_INFO, BLIT_DOMAIN, BLIT_TAG, "buffer geometry before: %{public}dx%{public}d, xcomponent %{public}dx%{public}d",
                 geometryWidth, geometryHeight, width, height);
    OH_NativeWindow_NativeWindowHandleOpt(native, SET_BUFFER_GEOMETRY, width, height);

    g_state.display = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    EGLint major = 0;
    EGLint minor = 0;
    if (!eglInitialize(g_state.display, &major, &minor)) {
        LogError("eglInitialize failed", -1);
        return -1;
    }

    const EGLint configAttributes[] = { EGL_SURFACE_TYPE, EGL_WINDOW_BIT, EGL_RED_SIZE, 8, EGL_GREEN_SIZE, 8,
                                        EGL_BLUE_SIZE, 8, EGL_ALPHA_SIZE, 8, EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT,
                                        EGL_NONE };
    EGLConfig config = nullptr;
    EGLint configCount = 0;
    if (!eglChooseConfig(g_state.display, configAttributes, &config, 1, &configCount) || configCount < 1) {
        LogError("eglChooseConfig failed", -2);
        return -2;
    }

    g_state.surface = eglCreateWindowSurface(g_state.display, config, reinterpret_cast<EGLNativeWindowType>(nativeWindow),
                                             nullptr);
    if (g_state.surface == EGL_NO_SURFACE) {
        LogError("eglCreateWindowSurface failed", -3);
        return -3;
    }

    const EGLint es3Attributes[] = { EGL_CONTEXT_CLIENT_VERSION, 3, EGL_NONE };
    const EGLint es2Attributes[] = { EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE };
    g_state.context = eglCreateContext(g_state.display, config, EGL_NO_CONTEXT, es3Attributes);
    g_state.contextVersion = 3;
    if (g_state.context == EGL_NO_CONTEXT) {
        eglGetError();
        g_state.context = eglCreateContext(g_state.display, config, EGL_NO_CONTEXT, es2Attributes);
        g_state.contextVersion = 2;
    }
    if (g_state.context == EGL_NO_CONTEXT) {
        LogError("eglCreateContext failed", -4);
        return -4;
    }

    if (!eglMakeCurrent(g_state.display, g_state.surface, g_state.surface, g_state.context)) {
        LogError("eglMakeCurrent failed", -5);
        return -5;
    }

    if (!BuildProgram()) {
        return -6;
    }

    glGenBuffers(1, &g_state.buffer);
    glBindBuffer(GL_ARRAY_BUFFER, g_state.buffer);
    glBufferData(GL_ARRAY_BUFFER, sizeof(kVertices), kVertices, GL_STATIC_DRAW);
    glGenBuffers(1, &g_state.indexBuffer);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, g_state.indexBuffer);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, sizeof(kIndices), kIndices, GL_STATIC_DRAW);
    glGenTextures(1, &g_state.texture);

    EGLint surfaceWidth = 0;
    EGLint surfaceHeight = 0;
    eglQuerySurface(g_state.display, g_state.surface, EGL_WIDTH, &surfaceWidth);
    eglQuerySurface(g_state.display, g_state.surface, EGL_HEIGHT, &surfaceHeight);
    glViewport(0, 0, surfaceWidth, surfaceHeight);

    g_state.ready = true;
    OH_LOG_Print(LOG_APP, LOG_INFO, BLIT_DOMAIN, BLIT_TAG,
                 "ready: egl %{public}d.%{public}d, GLES %{public}d context, surface %{public}dx%{public}d, %{public}s",
                 major, minor, g_state.contextVersion, surfaceWidth, surfaceHeight,
                 reinterpret_cast<const char *>(glGetString(GL_VERSION)));
    return 0;
}

int32_t OhosBlit_Clear(float red, float green, float blue, float alpha)
{
    if (!g_state.ready) {
        return -1;
    }
    glClearColor(red, green, blue, alpha);
    glClear(GL_COLOR_BUFFER_BIT);
    return 0;
}

int32_t OhosBlit_Present(const void *rgba, int32_t width, int32_t height)
{
    if (!g_state.ready || rgba == nullptr || width <= 0 || height <= 0) {
        return -1;
    }
    // All calls arrive on the XComponent callback thread, where the context was made current.
    // Re-assert it so a stray release elsewhere on this thread degrades one frame instead of every frame.
    eglMakeCurrent(g_state.display, g_state.surface, g_state.surface, g_state.context);

    glActiveTexture(GL_TEXTURE0);
    glBindTexture(GL_TEXTURE_2D, g_state.texture);
    if (g_state.textureWidth != width || g_state.textureHeight != height) {
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        g_state.textureWidth = width;
        g_state.textureHeight = height;
    } else {
        glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
    }

    glClear(GL_COLOR_BUFFER_BIT);
    glUseProgram(g_state.program);
    glUniform1i(g_state.textureLocation, 0);
    glBindBuffer(GL_ARRAY_BUFFER, g_state.buffer);
    const GLsizei stride = 5 * static_cast<GLsizei>(sizeof(GLfloat));
    glEnableVertexAttribArray(0);
    glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, stride, nullptr);
    glEnableVertexAttribArray(1);
    glVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, stride, reinterpret_cast<const void *>(3 * sizeof(GLfloat)));
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, g_state.indexBuffer);
    glDrawElements(GL_TRIANGLES, 6, GL_UNSIGNED_INT, nullptr);
    return 0;
}

int32_t OhosBlit_Swap()
{
    if (!g_state.ready) {
        return -1;
    }
    return eglSwapBuffers(g_state.display, g_state.surface) ? 0 : -1;
}

int32_t OhosBlit_Query(char *out, int32_t capacity)
{
    if (out == nullptr || capacity <= 0) {
        return -1;
    }
    const char *renderer = g_state.ready ? reinterpret_cast<const char *>(glGetString(GL_RENDERER)) : "not ready";
    int written = snprintf(out, static_cast<size_t>(capacity), "ctx=%d renderer=%s glError=0x%04x eglError=0x%04x current=%p",
                           g_state.contextVersion, renderer ? renderer : "?", glGetError(), eglGetError(),
                           eglGetCurrentContext());
    return written > 0 ? written : 0;
}

void OhosBlit_Destroy()
{
    if (g_state.display == EGL_NO_DISPLAY) {
        return;
    }
    if (g_state.ready) {
        eglMakeCurrent(g_state.display, g_state.surface, g_state.surface, g_state.context);
        if (g_state.texture != 0) {
            glDeleteTextures(1, &g_state.texture);
        }
        if (g_state.buffer != 0) {
            glDeleteBuffers(1, &g_state.buffer);
        }
        if (g_state.indexBuffer != 0) {
            glDeleteBuffers(1, &g_state.indexBuffer);
        }
        if (g_state.program != 0) {
            glDeleteProgram(g_state.program);
        }
    }
    eglMakeCurrent(g_state.display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    if (g_state.surface != EGL_NO_SURFACE) {
        eglDestroySurface(g_state.display, g_state.surface);
    }
    if (g_state.context != EGL_NO_CONTEXT) {
        eglDestroyContext(g_state.display, g_state.context);
    }
    eglTerminate(g_state.display);
    g_state = BlitState();
}
