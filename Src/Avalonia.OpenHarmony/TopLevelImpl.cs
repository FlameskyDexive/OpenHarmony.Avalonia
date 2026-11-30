using System.Runtime.InteropServices;

using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Input.TextInput;
using Avalonia.OpenGL.Egl;
using Avalonia.OpenGL.Surfaces;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;

using OpenHarmony.NDK.Bindings.Native;

namespace Avalonia.OpenHarmony;

public class TopLevelImpl : ITopLevelImpl, EglGlPlatformSurface.IEglWindowGlPlatformSurfaceInfo
{
    public readonly ClipboardImpl _clipboard = new();

    private readonly OpenHarmonyInputPane _openHarmonyInputPane;

    private readonly OpenHarmonyInputMethod _textInputMethod;

    public IGlPlatformSurface _gl;

    private WindowTransparencyLevel _transparencyLevel;

    /// <summary>CPU framebuffer of the software renderer (RGBA8888, top-down rows).</summary>
    public nint Address;

    private nuint framebufferBytes;
    private long uploadedSerial = -1;

    /// <summary>Bumped every time the compositor finishes a frame into the CPU framebuffer.</summary>
    public long FrameSerial;

    /// <summary>When true, a vsync with no new frame is skipped instead of re-presenting the old one.</summary>
    public bool PresentOnDemand;

    private readonly OpenHarmonyStorageProvider _openHarmonyStorageProvider;

    /// <summary>The view's top level: what the windows made over it (EmbeddedWindowImpl) take the scale and the features of.</summary>
    internal static TopLevelImpl? Main { get; private set; }

    public unsafe TopLevelImpl(IntPtr xcomponent, IntPtr window)
    {
        Main ??= this;
        Window = window;
        XComponent = xcomponent;
        ulong width = 0, height = 0;
        Ace.OH_NativeXComponent_GetXComponentSize((OH_NativeXComponent*)xcomponent, (void*)window, &width, &height);
        float density = 1;
        display_manager.OH_NativeDisplayManager_GetDefaultDisplayScaledDensity(&density);
        Size = new PixelSize((int)width, (int)height);
        Scaling = density;
        _gl = new EglGlPlatformSurface(this);
        Surfaces = [_gl, new FramebufferManager(this)];
        AllocateFramebuffer();

        RenderTimer = AvaloniaLocator.Current.GetService<IRenderTimer>() as OpenHarmonyRenderTimer;
        OpenHarmonyPlatformThreading = AvaloniaLocator.Current.GetService<OpenHarmonyPlatformThreading>();
        _textInputMethod = new OpenHarmonyInputMethod(this);
        _openHarmonyInputPane = new OpenHarmonyInputPane(this);
        _openHarmonyStorageProvider = new OpenHarmonyStorageProvider();
    }

    public IntPtr Window { get; }
    public IntPtr XComponent { get; }

    public OpenHarmonyRenderTimer? RenderTimer { get; }

    public OpenHarmonyPlatformThreading? OpenHarmonyPlatformThreading { get; }

    public Size? FrameSize => null;


    public IInputRoot? InputRoot { get; private set; }
    public nint Handle => Window;

    public PixelSize Size { get; private set; }

    public double Scaling { get; private set; }


    public Size ClientSize => new Size(Size.Width, Size.Height) / Scaling;

    public double RenderScaling => Scaling;


    public IPlatformRenderSurface[] Surfaces { get; }

    public Action<RawInputEventArgs>? Input { get; set; }
    public Action<Rect>? Paint { get; set; }
    public Action<Size, WindowResizeReason>? Resized { get; set; }
    public Action<double>? ScalingChanged { get; set; }
    public Action<WindowTransparencyLevel>? TransparencyLevelChanged { get; set; }

    public Compositor Compositor => AvaloniaLocator.CurrentMutable.GetService<Compositor>() ??
                                    throw new InvalidOperationException(
                                        "OpenHarmony backend wasn't initialized. Make sure .UseOpenHarmony() was executed.");

    public Action? Closed { get; set; }
    public Action? LostFocus { get; set; }

    public WindowTransparencyLevel TransparencyLevel
    {
        get => _transparencyLevel;
        private set
        {
            if (_transparencyLevel != value)
            {
                _transparencyLevel = value;
                TransparencyLevelChanged?.Invoke(value);
            }
        }
    }

    public AcrylicPlatformCompensationLevels AcrylicCompensationLevels => new(1, 1, 1);

    public double DesktopScaling => Scaling;

    IPlatformHandle? ITopLevelImpl.Handle => new PlatformHandle(Window, "OH_NativeXComponent");

    public void SetInputRoot(IInputRoot inputRoot)
    {
        InputRoot = inputRoot;
    }

    public Point PointToClient(PixelPoint point)
    {
        return point.ToPoint(RenderScaling);
    }

    public PixelPoint PointToScreen(Point point)
    {
        return PixelPoint.FromPoint(point, RenderScaling);
    }

    public void SetCursor(ICursorImpl? cursor)
    {
    }

    public IPopupImpl? CreatePopup()
    {
        // null makes Avalonia host popups in the OverlayPopupHost inside this view instead of a native window.
        return null;
    }

    public void SetTransparencyLevelHint(IReadOnlyList<WindowTransparencyLevel> transparencyLevels)
    {
        // todo
    }

    public void SetFrameThemeVariant(PlatformThemeVariant? themeVariant)
    {
        // todo
    }

    public object? TryGetFeature(Type featureType)
    {
        if (featureType == typeof(ITextInputMethodImpl)) return _textInputMethod;

        if (featureType == typeof(IClipboard)) return _clipboard;

        if (featureType == typeof(IInputPane)) return _openHarmonyInputPane;

        if (featureType == typeof(IStorageProvider)) return _openHarmonyStorageProvider;

        if (featureType == typeof(IScreenImpl)) return ViewScreenImpl.Instance;

        // todo
        return null;
    }

    public void Dispose()
    {
        if (Address != 0)
        {
            Marshal.FreeHGlobal(Address);
            Address = 0;
        }
    }

    /// <summary>Pump Avalonia: raise a render tick and drain the dispatcher.</summary>
    public void Render()
    {
        try
        {
            RenderTimer?.Render();
            // Avalonia 12: compositor 由 render loop（IRenderLoop←我们的手动泵 timer）自行绘制并提交；
            // 在帧回调线程直调 Paint 会与渲染线程同步互等（死锁→vsync 超时→拖垮系统合成器），不再手动触发。
            OpenHarmonyPlatformThreading?.Tick();
        }
        catch (Exception e)
        {
            Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", e.Message);
            if (e.StackTrace != null) Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", e.StackTrace);

            if (e.InnerException != null)
            {
                Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", e.InnerException.Message);
                if (e.InnerException.StackTrace != null)
                    Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", e.InnerException.StackTrace);
            }

            throw;
        }
    }

    // CPU framebuffer for the software renderer, reallocated on resize: the compositor writes
    // Size.Width * Size.Height * 4 bytes into it.
    private unsafe void AllocateFramebuffer()
    {
        var bytes = (nuint)(4 * Size.Width * Size.Height);
        if (Address != 0 && framebufferBytes == bytes) return;
        if (Address != 0) Marshal.FreeHGlobal(Address);
        Address = Marshal.AllocHGlobal((nint)bytes);
        framebufferBytes = bytes;
        new Span<byte>((void*)Address, (int)bytes).Fill(255);
    }

    /// <summary>
    /// Hand the CPU framebuffer to the native blit. Returns false when nothing was presented,
    /// i.e. on-demand mode with no new frame since the previous present.
    /// </summary>
    public unsafe bool TryPresent()
    {
        var fresh = FrameSerial != uploadedSerial;
        if (!fresh && PresentOnDemand)
            return false;

        uploadedSerial = FrameSerial;
        return OhosBlit.OhosBlit_Present((void*)Address, Size.Width, Size.Height) == 0;
    }

    public unsafe void Resize()
    {
        ulong width = 0, height = 0;
        Ace.OH_NativeXComponent_GetXComponentSize((OH_NativeXComponent*)XComponent, (void*)Window, &width, &height);
        float density = 1;
        display_manager.OH_NativeDisplayManager_GetDefaultDisplayScaledDensity(&density);
        var size = new PixelSize((int)width, (int)height);
        if (size == Size && density == Scaling)
            return;
        Size = size;
        Scaling = density;
        AllocateFramebuffer();

        Resized(Size.ToSize(Scaling), WindowResizeReason.User);
    }

    internal void TextInput(string text)
    {
        if (Input != null)
        {
            var args = new RawTextInputEventArgs(
                OpenHarmonyKeyboardDevice.Instance,
                (ulong)DateTime.Now.Ticks,
                InputRoot!, text);

            Input(args);
        }
    }
}
