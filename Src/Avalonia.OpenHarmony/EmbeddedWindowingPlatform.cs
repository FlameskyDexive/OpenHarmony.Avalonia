// A windowing platform for a system that gives an app one view. Windows can be created, shown, hidden and closed
// here as objects with all of Avalonia's window logic (content, owner, Closed, ShowDialog); only nothing of them is
// ever drawn by the system: the app shows what a window contains where it wants (Filee puts it on a layer over its
// view). Every window is reported through EmbeddedWindows when it is shown and when it goes, for that.

using System;
using System.IO;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;

namespace Avalonia.OpenHarmony;

/// <summary>
/// The windows the platform made (<see cref="EmbeddedWindowingPlatform"/>): each becomes known when it is shown,
/// and every end of its visibility is reported, so the app can follow it with what it draws in place of the window.
/// </summary>
public static class EmbeddedWindows
{
    /// <summary>A window is shown: the first time, and again after a hide.</summary>
    public static event Action<Window>? Shown;

    /// <summary>
    /// A window is about to be shown (each time), before it styles and lays its content out: the app takes over
    /// here what it shows in the window's place.
    /// </summary>
    public static event Action<Window>? Creating;

    internal static void RaiseCreating(Window? window)
    {
        if (window is not null)
            Creating?.Invoke(window);
    }

    /// <summary>A window was hidden or closed.</summary>
    public static event Action<Window>? Hidden;

    /// <summary>
    /// Tells a window it is <paramref name="size"/> big: for one that sizes itself to its content, which it can no
    /// longer see once the app shows it elsewhere (it would stay at nothing).
    /// </summary>
    public static void Resize(Window window, Size size)
    {
        if (size.Width > 0 && size.Height > 0 && window.PlatformImpl is EmbeddedWindowImpl { ClientSize: var current } impl && current != size)
            impl.Resize(size);
    }

    internal static void RaiseShown(Window? window)
    {
        if (window is not null)
            Shown?.Invoke(window);
    }

    internal static void RaiseHidden(Window? window)
    {
        if (window is not null)
            Hidden?.Invoke(window);
    }
}

public sealed class EmbeddedWindowingPlatform : IWindowingPlatform
{
    public IWindowImpl CreateWindow() => new EmbeddedWindowImpl();

    /// <summary>The one view an app has is made without this platform (TopLevelImpl, through SingleViewLifetime).</summary>
    public ITopLevelImpl CreateEmbeddableTopLevel() => throw new NotSupportedException("An app has one view here (SingleViewLifetime).");

    public IWindowImpl CreateEmbeddableWindow() => new EmbeddedWindowImpl();

    public ITrayIconImpl? CreateTrayIcon() => null;

    public void GetWindowsZOrder(ReadOnlySpan<IWindowImpl> windows, Span<long> zOrder)
    {
    }
}

/// <summary>
/// A window nothing is drawn of: sizes, positions and states are kept and reported back as asked for, no input
/// comes from here (the app routes it to the content it shows), and showing or hiding only says so. Clipboard,
/// files and the text input method are the view's.
/// </summary>
public sealed class EmbeddedWindowImpl : IWindowImpl
{
    private IInputRoot? _root;
    private Size _clientSize;
    private WindowState _state;
    private PixelPoint _position;

    // The window is the top level whose content the source presents: its host visual's logical parent. Read when
    // needed, as the source's root visual is set after SetInputRoot.
    private Window? Window => _root is IPresentationSource { RootVisual: StyledElement host } ? host.Parent as Window : null;

    // The one view's scale: a window's sizes are in the same units as everything shown.
    private double Scaling => TopLevelImpl.Main?.RenderScaling ?? 1;

    public double DesktopScaling => Scaling;
    public IPlatformHandle? Handle => null;
    public Size ClientSize => _clientSize;
    public double RenderScaling => Scaling;
    public Size? FrameSize => _clientSize;
    public Size MaxAutoSizeHint => new(double.PositiveInfinity, double.PositiveInfinity);
    public PixelPoint Position => _position;
    public WindowState WindowState { get => _state; set => _state = value; }
    public bool WindowStateGetterIsUsable => true;
    public bool IsClientAreaExtendedToDecorations { get; private set; }
    public bool NeedsManagedDecorations => false;
    public PlatformRequestedDrawnDecoration RequestedDrawnDecorations => PlatformRequestedDrawnDecoration.None;
    public Thickness ExtendedMargins => default;
    public Thickness OffScreenMargin => default;
    public WindowTransparencyLevel TransparencyLevel { get; private set; } = WindowTransparencyLevel.None;
    public AcrylicPlatformCompensationLevels AcrylicCompensationLevels => new(1, 1, 1);

    /// <summary>Nothing to render into: the content is shown by the app, in the view.</summary>
    public IPlatformRenderSurface[] Surfaces { get; } = [];

    public Compositor Compositor => AvaloniaLocator.Current.GetRequiredService<Compositor>();

    public Action<RawInputEventArgs>? Input { get; set; }
    public Action<Rect>? Paint { get; set; }
    public Action<Size, WindowResizeReason>? Resized { get; set; }
    public Action<double>? ScalingChanged { get; set; }
    public Action<WindowTransparencyLevel>? TransparencyLevelChanged { get; set; }
    public Action? Closed { get; set; }
    public Action? LostFocus { get; set; }
    public Action<PixelPoint>? PositionChanged { get; set; }
    public Action? Deactivated { get; set; }
    public Action? Activated { get; set; }
    public Action<WindowState>? WindowStateChanged { get; set; }
    public Action? GotInputWhenDisabled { get; set; }
    public Action<bool>? ExtendClientAreaToDecorationsChanged { get; set; }
    public Func<WindowCloseReason, bool>? Closing { get; set; }

    public void SetInputRoot(IInputRoot inputRoot) => _root = inputRoot;

    public Point PointToClient(PixelPoint point) => point.ToPoint(Scaling);

    public PixelPoint PointToScreen(Point point) => PixelPoint.FromPoint(point, Scaling);

    public void SetCursor(ICursorImpl? cursor)
    {
    }

    public IPopupImpl? CreatePopup() => null;

    public void SetTransparencyLevelHint(IReadOnlyList<WindowTransparencyLevel> transparencyLevels)
    {
        TransparencyLevel = transparencyLevels.Count > 0 ? transparencyLevels[0] : WindowTransparencyLevel.None;
        TransparencyLevelChanged?.Invoke(TransparencyLevel);
    }

    public void SetFrameThemeVariant(PlatformThemeVariant? themeVariant)
    {
    }

    public object? TryGetFeature(Type featureType) => featureType == typeof(IScreenImpl)
        ? ViewScreenImpl.Instance
        : TopLevelImpl.Main?.TryGetFeature(featureType);

    public void Show(bool activate, bool isDialog) => EmbeddedWindows.RaiseShown(Window);

    public void Hide()
    {
        EmbeddedWindows.RaiseHidden(Window);
    }

    public void Activate()
    {
    }

    public void SetTopmost(bool value)
    {
    }

    public void SetTitle(string? title)
    {
    }

    public void SetParent(IWindowImpl? parent)
    {
    }

    public void SetEnabled(bool enable)
    {
    }

    public void SetWindowDecorations(WindowDecorations enabled)
    {
    }

    public void SetIcon(IWindowIconImpl? icon)
    {
        // Window.ShowCore sets the icon before its first layout pass (and so before item containers exist to be
        // styled): the moment for the app to take over what it shows in the window's place.
        EmbeddedWindows.RaiseCreating(Window);
    }

    public void ShowTaskbarIcon(bool value)
    {
    }

    public void CanResize(bool value)
    {
    }

    public void SetCanMinimize(bool value)
    {
    }

    public void SetCanMaximize(bool value)
    {
    }

    public void BeginMoveDrag(PointerPressedEventArgs e)
    {
    }

    public void BeginResizeDrag(WindowEdge edge, PointerPressedEventArgs e)
    {
    }

    public void Resize(Size clientSize, WindowResizeReason reason = WindowResizeReason.Application)
    {
        // A window that sizes itself to its content measures nothing once the app shows that content elsewhere, and
        // would shrink to nothing on its next layout: an empty size is not a size. The size the app gave
        // (EmbeddedWindows.Resize) stays.
        if (_clientSize == clientSize || clientSize.Width <= 0 || clientSize.Height <= 0)
            return;
        _clientSize = clientSize;
        Resized?.Invoke(clientSize, reason);
    }

    public void Move(PixelPoint point)
    {
        if (_position == point)
            return;
        _position = point;
        PositionChanged?.Invoke(point);
    }

    public void SetMinMaxSize(Size minSize, Size maxSize)
    {
    }

    public void SetExtendClientAreaToDecorationsHint(bool extendIntoClientAreaHint)
    {
        IsClientAreaExtendedToDecorations = extendIntoClientAreaHint;
    }

    public void SetExtendClientAreaTitleBarHeightHint(double titleBarHeight)
    {
    }

    public void Dispose() => EmbeddedWindows.RaiseHidden(Window);
}

/// <summary>
/// Window icons as Avalonia.Native's stub keeps them: loaded and saved as pictures; nothing shows them.
/// </summary>
public sealed class EmbeddedIconLoader : IPlatformIconLoader
{
    private sealed class Icon(Bitmap bitmap) : IWindowIconImpl
    {
        public void Save(Stream outputStream) => bitmap.Save(outputStream);
    }

    public IWindowIconImpl LoadIcon(string fileName) => new Icon(new Bitmap(fileName));

    public IWindowIconImpl LoadIcon(Stream stream) => new Icon(new Bitmap(stream));

    public IWindowIconImpl LoadIcon(IBitmapImpl bitmap)
    {
        using var png = new MemoryStream();
        bitmap.Save(png, PngBitmapEncoderOptions.Default);
        png.Position = 0;
        return new Icon(new Bitmap(png));
    }
}

/// <summary>
/// The one view as a screen: its size in device pixels and its scale. A window that places itself on "the screen"
/// (a toast at the bottom right, a dialog centred, a tool next to the pointer) ends up where it wanted to be, in the
/// view's coordinates, and the app shows it there.
/// </summary>
public sealed class ViewScreenImpl : IScreenImpl
{
    public static readonly ViewScreenImpl Instance = new();

    public int ScreenCount => 1;

    public IReadOnlyList<Screen> AllScreens => [Current()];

    public Action? Changed { get; set; }

    public Screen? ScreenFromWindow(IWindowBaseImpl window) => Current();

    public Screen? ScreenFromTopLevel(ITopLevelImpl topLevel) => Current();

    public Screen? ScreenFromPoint(PixelPoint point) => Current();

    public Screen? ScreenFromRect(PixelRect rect) => Current();

    public Task<bool> RequestScreenDetails() => Task.FromResult(true);

    private static Screen Current()
    {
        var main = TopLevelImpl.Main;
        return main is null ? new ViewScreen(default, 1) : new ViewScreen(new PixelRect(PixelPoint.Origin, main.Size), main.Scaling);
    }

    // A PlatformScreen over a handle that stands for nothing: the view is not a display the system hands out.
    private sealed class ViewScreen : PlatformScreen
    {
        public ViewScreen(PixelRect bounds, double scaling) : base(new NoHandle())
        {
            Bounds = bounds;
            WorkingArea = bounds;
            Scaling = scaling;
            IsPrimary = true;
        }

        public override bool Equals(Screen? other) => other is ViewScreen;

        public override int GetHashCode() => 0;

        static ViewScreen()
        {
        }

        private sealed class NoHandle : IPlatformHandle
        {
            public IntPtr Handle => IntPtr.Zero;

            public string HandleDescriptor => "OpenHarmony view";
        }
    }
}
