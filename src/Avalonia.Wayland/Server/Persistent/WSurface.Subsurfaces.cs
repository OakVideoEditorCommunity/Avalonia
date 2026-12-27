using System;
using System.Collections.Generic;
using NWayland.Protocols.Viewporter;
using NWayland.Protocols.Wayland;

namespace Avalonia.Wayland.Server.Persistent;

partial class WSurface
{
    private readonly Dictionary<object, SubsurfaceState> _wanted = new();
    private readonly Dictionary<object, Child> _live = new();

    private readonly HashSet<object> _pending = new();

    public void RequestSubsurfaceFrame(object key)
    {
        // The video clock posts out of band, so a stale request must never
        // resurrect a removed child or overwrite a pending layout update.
        if (WlSurface == null || !_wanted.TryGetValue(key, out var state))
            return;
        if (!CanCommitOutOfBand || _pending.Contains(key))
        {
            _pending.Add(key);
            return;
        }
        PresentChild(key, state);
        WlSurface.Commit();
    }

    public void UpdateSubsurface(object key, SubsurfaceState? state)
    {
        if (state == null)
        {
            _wanted.Remove(key);
            _pending.Remove(key);
            if (_live.Remove(key, out var removed))
                removed.Dispose();
            return;
        }
        // A frame request with unchanged geometry may be the only change:
        // an idle parent has no new UI buffer to trigger the pre-commit hook.
        if (CanCommitOutOfBand && WlSurface != null && !_pending.Contains(key) &&
            _wanted.TryGetValue(key, out var previous) && previous == state)
        {
            PresentChild(key, state);
            WlSurface.Commit();
            return;
        }
        _wanted[key] = state;
        _pending.Add(key);
    }

    private void RestoreSubsurfaces()
    {
        _pending.UnionWith(_wanted.Keys);
    }

    private void PrepareSubsurfaces()
    {
        foreach (var key in _pending)
            PresentChild(key, _wanted[key]);
        _pending.Clear();
    }

    private void ReleaseSubsurfaces()
    {
        foreach (var child in _live.Values)
            child.Dispose();
        _live.Clear();
    }

    private void PresentChild(object key, SubsurfaceState state)
    {
        try
        {
            if (!_live.TryGetValue(key, out var child))
            {
                if (Globals?.Subcompositor == null || Globals.Viewporter == null)
                    throw new NotSupportedException("Requires wl_subcompositor and wp_viewporter");
                child = new Child(Globals.WlCompositor.CreateSurface(null), state.Fail);
                _live.Add(key, child);
                child.Role = Globals.Subcompositor.GetSubsurface(child.Surface, WlSurface!);
                child.Viewport = Globals.Viewporter.GetViewport(child.Surface);
                var empty = Globals.WlCompositor.CreateRegion();
                child.Surface.SetInputRegion(empty);
                empty.Destroy();
                empty.Dispose();
                child.Renderer = state.Factory(CurrentDisplay!.Handle, child.Surface.Handle);
            }
            var r = state.Bounds;
            child.Role!.SetPosition(r.X, r.Y);
            child.Viewport!.SetDestination(r.Width, r.Height);
            var suggested = PixelSize.FromSize(state.FullSize, state.Scale);
            var size = child.Renderer!.GetBufferSize(suggested);
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidOperationException("Renderer returned an empty buffer");
            var crop = state.Crop;
            // Quantize both edges before subtracting to avoid exceeding the buffer.
            static double Edge(double value, int limit) =>
                Math.Round(Math.Clamp(value, 0, 1) * limit * 256) / 256;
            double x = Edge(crop.X, size.Width), y = Edge(crop.Y, size.Height);
            double w = Edge(crop.Right, size.Width) - x, h = Edge(crop.Bottom, size.Height) - y;
            if (w <= 0 || h <= 0)
                throw new InvalidOperationException("Empty viewport source");
            child.Viewport.SetSource(new(x), new(y), new(w), new(h));
            child.Renderer.Draw(suggested);
            if (!child.Renderer.CommitsSurface)
                child.Surface.Commit();
        }
        catch (Exception e)
        {
            if (_live.Remove(key, out var failed))
                failed.Dispose();
            state.Fail(e);
        }
    }

    private sealed class Child(WlSurface surface, Action<Exception> report) : IDisposable
    {
        public readonly WlSurface Surface = surface;
        public WlSubsurface? Role;
        public WpViewport? Viewport;
        public IWaylandSubsurfaceRenderer? Renderer;

        public void Dispose()
        {
            try { Renderer?.Dispose(); }
            catch (Exception error) { report(error); }
            Viewport?.Destroy();
            Viewport?.Dispose();
            Role?.Destroy();
            Role?.Dispose();
            Surface.Destroy();
            Surface.Dispose();
        }
    }
}
