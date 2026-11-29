using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Avalonia.OpenHarmony;

using AvaloniaApp;

using OpenHarmony.NDK.Bindings.Native;

namespace Entry;

public static unsafe class XComponentEntry
{
    public static Dictionary<IntPtr, XComponent> XComponents = [];

    private static long _frameProbe;
    private static int _frameErrors;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnSurfaceCreated(OH_NativeXComponent* component, void* window)
    {
        try
        {
            Ace.OH_NativeXComponent_RegisterOnFrameCallback(component, &OnSurfaceRendered);
            if (XComponents.TryGetValue((nint)component, out var xComponent))
                return;
            xComponent = new AvaloniaXComponent<App>((nint)component, (nint)window);
            XComponents.Add((nint)component, xComponent);
            xComponent.OnSurfaceCreated();
        }
        catch (Exception ex)
        {
            // ERROR on purpose: a failure here means the app has no UI at all. Logged at debug it was invisible.
            Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", "OnSurfaceCreated failed: " + ex);
        }
    }


    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnSurfaceRendered(OH_NativeXComponent* component, ulong timestamp, ulong targetTimestamp)
    {
        try
        {
            _frameProbe++;
            if (_frameProbe % 60 == 1)
                Hilog.OH_LOG_DEBUG(LogType.LOG_APP, "csharp", $"frame#{_frameProbe} OnSurfaceRendered");
            if (XComponents.TryGetValue((nint)component, out var xComponent) == false)
                return;
            xComponent.OnSurfaceRendered(timestamp, targetTimestamp);
        }
        catch (Exception ex)
        {
            // Rate limited: this runs on every vsync.
            if (++_frameErrors <= 5)
                Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", "OnSurfaceRendered failed: " + ex);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnSurfaceChanged(OH_NativeXComponent* component, void* window)
    {
        if (XComponents.TryGetValue((nint)component, out var xComponent) == false)
            return;
        xComponent.OnSurfaceChanged();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void OnSurfaceDestroyed(OH_NativeXComponent* component, void* window)
    {
        if (XComponents.TryGetValue((nint)component, out var xComponent) == false)
            return;
        xComponent.OnSurfaceDestroyed();
        XComponents.Remove((nint)component);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void DispatchTouchEvent(OH_NativeXComponent* component, void* window)
    {
        if (XComponents.TryGetValue((nint)component, out var xComponent) == false)
            return;
        xComponent.DispatchTouchEvent();
    }
}
