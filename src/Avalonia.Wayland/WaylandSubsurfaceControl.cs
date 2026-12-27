using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Rendering;
using Avalonia.VisualTree;

namespace Avalonia.Wayland;

/// <summary>
/// Renderer owned by one child surface on the Wayland worker. Attach a buffer
/// and damage it in Draw. Do not dispatch the parent's
/// queue, dispose borrowed pointers, or access UI objects from these callbacks.
/// The factory, Draw and Dispose must never synchronously wait for the UI
/// thread or change GL state or the current context, even temporarily.
/// </summary>
public interface IWaylandSubsurfaceRenderer : IDisposable
{
    /// <summary>Return the actual attached buffer size at buffer scale one.</summary>
    PixelSize GetBufferSize(PixelSize suggestedSize);
    /// <summary>True when Draw commits the surface, as Vulkan WSI does.</summary>
    bool CommitsSurface { get; }
    void Draw(PixelSize suggestedSize);
}

internal sealed record SubsurfaceState(PixelRect Bounds, Rect Crop, Size FullSize, double Scale,
    Func<IntPtr, IntPtr, IWaylandSubsurfaceRenderer> Factory, Action<Exception> Fail);

/// <summary>
/// A rectangular, input-transparent video plane above the window's content.
/// Use native popups for overlays. The factory receives the borrowed wl_display
/// and child wl_surface for the renderer's lifetime, ending at Dispose.
/// </summary>
public sealed class WaylandSubsurfaceControl : Control
{
    private readonly object _key = new();
    private Rect? _viewport;
    private PresentationSource? _root;
    private volatile WindowImpl? _window;
    private SubsurfaceState? _last;
    private readonly Func<IntPtr, IntPtr, IWaylandSubsurfaceRenderer> _factory;

    public WaylandSubsurfaceControl(Func<IntPtr, IntPtr, IWaylandSubsurfaceRenderer> factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public event Action<Exception>? Failed;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _root = (PresentationSource)e.PresentationSource;
        _window = _root.PlatformImpl as WindowImpl;
        LayoutUpdated += UpdateLayoutState;
        EffectiveViewportChanged += OnViewport;
        if (_window == null)
            Failed?.Invoke(new NotSupportedException("Requires a Wayland top-level window"));
        RequestFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated -= UpdateLayoutState;
        EffectiveViewportChanged -= OnViewport;
        _window?.SetSubsurface(_key, null);
        _last = null;
        _viewport = null;
        _window = null;
        _root = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnViewport(object? sender, EffectiveViewportChangedEventArgs args)
    {
        _viewport = args.EffectiveViewport;
        Update(false);
    }

    private void UpdateLayoutState(object? sender, EventArgs args) => Update(false);

    /// <summary>
    /// Request a redraw from any thread using the last worker-side geometry.
    /// No effect while detached. The producer should limit outstanding requests.
    /// </summary>
    public void RequestVideoFrame() => _window?.RequestSubsurfaceFrame(_key);

    /// <summary>Schedule a new buffer from the UI thread.</summary>
    public void RequestFrame()
    {
        VerifyAccess();
        Update(true);
    }

    private void Update(bool force)
    {
        if (_window == null || _root?.RootVisual is not Visual root)
            return;
        SubsurfaceState? next = null;
        if (IsEffectivelyVisible && this.TransformToVisual(root) is { } transform)
        {
            var full = new Rect(Bounds.Size);
            var clip = _viewport is { } viewport ? full.Intersect(viewport) : full;
            var r = clip.TransformToAABB(transform);
            int x = (int)Math.Round(r.Left), y = (int)Math.Round(r.Top);
            int width = (int)Math.Round(r.Right) - x, height = (int)Math.Round(r.Bottom) - y;
            if (width > 0 && height > 0)
                next = new(new PixelRect(x, y, width, height),
                    new Rect(clip.X / full.Width, clip.Y / full.Height,
                        clip.Width / full.Width, clip.Height / full.Height),
                    full.Size, _window.RenderScaling, _factory, Report);
        }
        if (next != _last || (force && next != null))
        {
            _window.SetSubsurface(_key, _last = next);
            InvalidateVisual();
        }
    }

    private void Report(Exception error) =>
        Threading.Dispatcher.UIThread.Post(() => Failed?.Invoke(error));
}

internal partial class WindowImpl
{
    private readonly Dictionary<object, SubsurfaceState> _children = new();

    internal void SetSubsurface(object key, SubsurfaceState? state)
    {
        if (state == null)
            _children.Remove(key);
        else
            _children[key] = state;
        _surfaceProxy?.UpdateSubsurface(key, state);
    }

    internal void RequestSubsurfaceFrame(object key) =>
        _surfaceProxy?.RequestSubsurfaceFrame(key, Server.WaylandDispatchPriority.Oob);

    private void ReplaySubsurfaces()
    {
        foreach (var item in _children)
            _surfaceProxy!.UpdateSubsurface(item.Key, item.Value);
    }
}
