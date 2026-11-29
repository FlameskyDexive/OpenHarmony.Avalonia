using System.Runtime.InteropServices;

namespace Avalonia.OpenHarmony;

/// <summary>
/// Presentation of the CPU framebuffer, implemented in the native host library (ohos_blit.cpp).
///
/// The EGL/GLES work must live in the host library, which links those libraries at build time. This
/// backend used to call into them through entry points obtained from eglGetProcAddress at run time, and
/// on HarmonyOS those do not share state with the public EGL symbols: eglMakeCurrent reported success
/// while the real EGL had no current context, so no frame ever reached the XComponent surface.
/// </summary>
internal static unsafe class OhosBlit
{
    private const string HostLibrary = "libentry.so";

    /// <summary>
    /// Creates the EGL surface/context and GL resources for the XComponent's native window, sizing the
    /// native window's buffers to the XComponent. 0 on success. Called again after a size change.
    /// </summary>
    [DllImport(HostLibrary)]
    internal static extern int OhosBlit_Create(void* nativeWindow, int width, int height);

    [DllImport(HostLibrary)]
    internal static extern int OhosBlit_Clear(float red, float green, float blue, float alpha);

    /// <summary>Uploads the RGBA8888 framebuffer and draws it. Returns 0 when something was drawn.</summary>
    [DllImport(HostLibrary)]
    internal static extern int OhosBlit_Present(void* rgba, int width, int height);

    [DllImport(HostLibrary)]
    internal static extern int OhosBlit_Swap();

    /// <summary>Diagnostic summary (context version, renderer, pending errors) for the device log.</summary>
    [DllImport(HostLibrary)]
    internal static extern int OhosBlit_Query(byte* outBuffer, int capacity);

    [DllImport(HostLibrary)]
    internal static extern void OhosBlit_Destroy();

    internal static string Query()
    {
        var buffer = new byte[512];
        fixed (byte* p = buffer)
        {
            var written = OhosBlit_Query(p, buffer.Length);
            if (written <= 0)
                return "query failed";
        }

        var end = Array.IndexOf(buffer, (byte)0);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }
}
