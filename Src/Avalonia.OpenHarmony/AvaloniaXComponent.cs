using System.Runtime.InteropServices;

using Avalonia.Controls.Embedding;
using Avalonia.Input;
using Avalonia.Input.Raw;

using OpenHarmony.NDK.Bindings.Native;

namespace Avalonia.OpenHarmony;

public partial class AvaloniaXComponent<TApp> : XComponent where TApp : Application, new()
{
    private readonly MouseDevice _mouseDevice;
    private readonly PenDevice _penDevice;

    private readonly TouchDevice _touchDevice;
    public EmbeddableControlRoot? Root;
    public SingleViewLifetime? SingleViewLifetime;
    public TopLevelImpl? TopLevelImpl;

    // Render-mode knob (sticky; EntryAbility writes it from the launch parameter `ava_mode`), no rebuild needed.
    // Used to isolate fault domains when the picture is wrong, so keep it:
    //   ""          default: software render + native blit (new frames only) on emulators,
    //               Avalonia's compositor GL on devices
    //   "egl"       software render + native blit on every vsync
    //   "ondemand"  same as the default
    //   "none"      software render, never present: a lit desktop after this proves the compositor is healthy
    //   "clear"     native blit only (red clear + swap): proves EGL/GLES presentation without Avalonia
    //   "gpu"       force Avalonia's compositor GL path
    private readonly string renderMode = ReadRenderMode();

    // Emulator images are x86/x64 with a half-virtualised GPU (DGLES); devices are arm64 with GPU passthrough.
    // Decided at runtime on purpose: `dotnet publish -r` strips RuntimeIdentifier from project references, so
    // RID-conditioned compile-time constants never reached this project.
    private bool UseSoftRenderer => renderMode != "gpu" && (renderMode.Length > 0 || OhosTarget.IsEmulator);

    private bool BlitEnabled => UseSoftRenderer && renderMode != "none";

    private bool blitReady;

    // Bumped by hand per backend build so the device log proves which binary is actually running.
    internal const string BackendBuild = "m0-final";

    private static string ReadRenderMode()
    {
        try
        {
            const string path = "/data/storage/el2/base/haps/entry/files/ava_mode.txt";
            if (File.Exists(path))
                return File.ReadAllText(path).Trim();
        }
        catch (Exception)
        {
            // knob is optional
        }

        return "";
    }

    public AvaloniaXComponent(nint XComponentHandle, nint WindowHandle) : base(XComponentHandle, WindowHandle)
    {
        _touchDevice = new TouchDevice();
        _penDevice = new PenDevice();
        _mouseDevice = new MouseDevice();
    }

    public unsafe void InitBlitEnv()
    {
        var size = GetSize();
        var code = OhosBlit.OhosBlit_Create((void*)WindowHandle, (int)size.Width, (int)size.Height);
        blitReady = code == 0;
        if (code == 0)
            Hilog.OH_LOG_DEBUG(LogType.LOG_APP, "CSharp", "blit ready: " + OhosBlit.Query());
        else
            Hilog.OH_LOG_ERROR(LogType.LOG_APP, "CSharp", $"OhosBlit_Create failed with {code}: " + OhosBlit.Query());
    }

    public override void OnSurfaceCreated()
    {
        Hilog.OH_LOG_DEBUG(LogType.LOG_APP, "CSharp",
            $"backend build={BackendBuild} mode='{renderMode}' blit={BlitEnabled} soft={UseSoftRenderer} thread={Environment.CurrentManagedThreadId}");
        if (BlitEnabled) InitBlitEnv();
        var builder = CreateAppBuilder();
        if (UseSoftRenderer)
        {
            builder.UseSoftwareRenderer();
        }

        SingleViewLifetime = new SingleViewLifetime();
        builder.AfterApplicationSetup(CreateView).SetupWithLifetime(SingleViewLifetime);
        // Present only when Avalonia produced a new frame (a full-window texture is ~11 MB; re-uploading it on
        // every vsync while the UI is idle is pure waste). "egl" forces the old present-every-vsync behaviour.
        if (TopLevelImpl != null)
            TopLevelImpl.PresentOnDemand = renderMode != "egl";


        Root?.StartRendering();
    }

    public override void OnSurfaceRendered(ulong timestamp, ulong targetTimestamp)
    {
        if (TopLevelImpl == null)
            return;
        base.OnSurfaceRendered(timestamp, targetTimestamp);

        TopLevelImpl.Render();

        if (!blitReady)
            return;

        if (renderMode == "clear")
        {
            OhosBlit.OhosBlit_Clear(1f, 0f, 0f, 1f);
            OhosBlit.OhosBlit_Swap();
            return;
        }

        if (TopLevelImpl.TryPresent())
            OhosBlit.OhosBlit_Swap();
    }

    private void CreateView(AppBuilder appBuilder)
    {
        if (SingleViewLifetime == null)
            return;
        TopLevelImpl = new TopLevelImpl(XComponentHandle, WindowHandle);
        Root = new EmbeddableControlRoot(TopLevelImpl);
        SingleViewLifetime.Root = Root;
        Root.Prepare();
    }

    public override unsafe void DispatchTouchEvent()
    {
        if (TopLevelImpl == null)
            return;
        if (TopLevelImpl.Input == null)
            return;
        if (TopLevelImpl.InputRoot == null)
            return;
        OH_NativeXComponent_TouchEvent touchEvent = default;
        var result = Ace.OH_NativeXComponent_GetTouchEvent((OH_NativeXComponent*)XComponentHandle, (void*)WindowHandle,
            &touchEvent);
        if (result == (int)OH_NATIVEXCOMPONENT_RESULT.SUCCESS)
            for (uint i = 0; i < touchEvent.numPoints; i++)
            {
                OH_NativeXComponent_TouchPointToolType toolType = default;
                float tiltX = 0;
                float tiltY = 0;


                Ace.OH_NativeXComponent_GetTouchPointToolType((OH_NativeXComponent*)XComponentHandle, i, &toolType);
                Ace.OH_NativeXComponent_GetTouchPointTiltX((OH_NativeXComponent*)XComponentHandle, i, &tiltX);
                Ace.OH_NativeXComponent_GetTouchPointTiltY((OH_NativeXComponent*)XComponentHandle, i, &tiltY);


                var id = touchEvent.touchPoints[(int)i].id;

                var type = touchEvent.touchPoints[(int)i].type switch
                {
                    OH_NativeXComponent_TouchEventType.OH_NATIVEXCOMPONENT_DOWN => RawPointerEventType.TouchBegin,
                    OH_NativeXComponent_TouchEventType.OH_NATIVEXCOMPONENT_UP => RawPointerEventType.TouchEnd,
                    OH_NativeXComponent_TouchEventType.OH_NATIVEXCOMPONENT_MOVE => RawPointerEventType.TouchUpdate,
                    OH_NativeXComponent_TouchEventType.OH_NATIVEXCOMPONENT_CANCEL => RawPointerEventType.TouchCancel,
                    _ => RawPointerEventType.TouchCancel
                };

                var position = new Point(touchEvent.touchPoints[(int)i].x, touchEvent.touchPoints[(int)i].y) /
                               TopLevelImpl.RenderScaling;
                var args = new RawTouchEventArgs(_touchDevice, (ulong)touchEvent.touchPoints[(int)i].timeStamp,
                    TopLevelImpl.InputRoot, type, position, RawInputModifiers.LeftMouseButton, id);

                TopLevelImpl.Input?.Invoke(args);
            }
        else
            Hilog.OH_LOG_ERROR(LogType.LOG_APP, "csharp", "OH_NativeXComponent_GetTouchEvent fail");
    }

    public override unsafe void OnSurfaceChanged()
    {
        base.OnSurfaceChanged();
        ulong width = 0, height = 0;
        TopLevelImpl?.Resize();
        Ace.OH_NativeXComponent_GetXComponentSize((OH_NativeXComponent*)XComponentHandle, (void*)WindowHandle, &width,
            &height);
        // The surface buffers must follow the new size: the blit is re-created for it.
        if (BlitEnabled)
            InitBlitEnv();
    }

    public override void OnSurfaceDestroyed()
    {
        if (blitReady)
        {
            OhosBlit.OhosBlit_Destroy();
            blitReady = false;
        }
    }

    /// <summary>
    /// Lets the hosted app add to the AppBuilder (font collections, options, logging) without the backend
    /// knowing the app. It runs after <see cref="UseOpenHarmony"/>; return the builder it was given.
    /// </summary>
    public static Func<AppBuilder, AppBuilder>? CustomizeAppBuilder { get; set; }

    private AppBuilder CreateAppBuilder()
    {
        var builder = AppBuilder.Configure<TApp>().UseOpenHarmony();
        var customize = CustomizeAppBuilder;
        return customize != null ? customize(builder) : builder;
    }
}
