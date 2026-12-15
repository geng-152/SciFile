using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SciFile.App.Rendering;

// The dispatcher owns the child HWND. Only the render thread touches the swap chain.
// A frame owns its camera, overlay and immutable references to all four buffers, so
// skipping a queued frame cannot drop the only update to a changed buffer.
internal sealed class GraphSwap : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Ink(float X, float Y, float X2, float Y2, float X3, float Y3,
        float Size, uint Rgb, float Alpha, int Kind);
    internal readonly record struct Mark(Ink Ink, string? Text);
    private sealed record Frame(Vector4[][] Buffers, Vector4[] Camera, Mark[] Overlay, long Revision);
    private readonly Channel<Frame> _frames = Channel.CreateBounded<Frame>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly FrameworkElement _owner;
    private readonly HwndSource _parent;
    private readonly nint _child;
    private readonly float _scale;
    private readonly int _capacity, _segments;
    private readonly Vector4[][] _buffers = [[], [], [], []];
    private readonly Action<GraphSwap, Exception> _failed;
    private volatile bool _closed;
    private bool _ready;
    private long _resumeAfter;
    private (int X, int Y, bool Show)? _bounds;
    private long _submitted, _completed, _presented;
    public bool Visible => _bounds?.Show == true;
    public int Width { get; }
    public int Height { get; }
    public long Completed => Interlocked.Read(ref _completed);
    public long Submitted => _submitted;
    public long Presented => Interlocked.Read(ref _presented);
    public double DeviceMs { get; private set; }
    public Func<bool>? CanShow { get; set; }

    public GraphSwap(FrameworkElement owner, HwndSource parent, int width, int height, float scale,
        int capacity, int segments, Action<GraphSwap, Exception> failed)
    {
        _owner = owner;
        _parent = parent;
        Width = width;
        Height = height;
        _scale = scale;
        _capacity = capacity;
        _segments = segments;
        _failed = failed;
        _child = Native.createChild(parent.Handle);
        if (_child == 0) throw new InvalidOperationException("无法创建关系图绘制窗口。");
        _owner.LayoutUpdated += Position;
        try
        {
            Position(null, EventArgs.Empty);
            var worker = new Thread(Render) { IsBackground = true, Name = "SciFile Graph DXGI" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        catch
        {
            _owner.LayoutUpdated -= Position;
            Native.DestroyWindow(_child);
            throw;
        }
    }

    private void Position(object? sender, EventArgs args)
    {
        if (_closed || _parent.IsDisposed || _parent.RootVisual is not UIElement root) return;
        if (!root.IsAncestorOf(_owner)) { Hide(); return; }
        var origin = _owner.TranslatePoint(default, root);
        int x = (int)Math.Round(origin.X * _scale), y = (int)Math.Round(origin.Y * _scale);
        bool show = _ready && Completed >= Interlocked.Read(ref _resumeAfter) && _owner.IsVisible && CanShow?.Invoke() != false;
        if (_bounds == (x, y, show)) return;
        _bounds = (x, y, show);
        // SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW / SWP_HIDEWINDOW
        if (!Native.SetWindowPos(_child, 0, x, y, Width, Height, 0x14u | (show ? 0x40u : 0x80u)))
            _failed(this, new InvalidOperationException("无法定位关系图绘制窗口。"));
    }

    private void Hide()
    {
        if (_bounds?.Show == true) Native.ShowWindow(_child, 0);
        _bounds = null;
    }

    public void Suspend()
    {
        Hide();
        Interlocked.Exchange(ref _resumeAfter, _submitted + 1);
    }

    public void Upload(int slot, ReadOnlySpan<Vector4> data) => _buffers[slot] = data.ToArray();

    public void Submit(Vector4[] camera, Mark[] overlay)
    {
        if (!_closed) _frames.Writer.TryWrite(new((Vector4[][])_buffers.Clone(), camera, overlay, ++_submitted));
    }

    private void Render()
    {
        nint device = 0;
        try
        {
            long start = Stopwatch.GetTimestamp();
            Check(Native.createFlip(_child, Width, Height, _scale, _capacity, _segments,
                Path.Combine(AppContext.BaseDirectory, "Rendering", "Graph.hlsl"), out device));
            DeviceMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var sent = new Vector4[4][];
            while (!_closed && _frames.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                Check(Native.ready(device));
                if (_closed || !_frames.Reader.TryRead(out var frame)) continue;
                for (int slot = 0; slot < sent.Length; slot++)
                {
                    var data = frame.Buffers[slot];
                    if (data == sent[slot]) continue;
                    if (data.Length > 0) Check(Native.upload(device, slot, data, data.Length));
                    sent[slot] = data;
                }
                Check(Native.draw(device, frame.Camera, (int)frame.Camera[1].W, frame.Overlay.Length != 0));
                if (frame.Overlay.Length > 0)
                {
                    foreach (var mark in frame.Overlay)
                    {
                        var ink = mark.Ink;
                        Check(Native.shape(device, in ink, mark.Text));
                    }
                    Check(Native.endOverlay(device));
                }
                Check(Native.present(device));
                Interlocked.Exchange(ref _completed, frame.Revision);
                long resume = Interlocked.Read(ref _resumeAfter);
                if (Interlocked.Increment(ref _presented) == 1 || resume > 0 && frame.Revision >= resume &&
                    Interlocked.CompareExchange(ref _resumeAfter, 0, resume) == resume)
                    _owner.Dispatcher.BeginInvoke(() =>
                    {
                        if (_closed) return;
                        _ready = true;
                        Position(null, EventArgs.Empty);
                        // The first present while hidden may have been occluded.
                        if (_submitted == frame.Revision && Visible) Submit(frame.Camera, frame.Overlay);
                    });
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed) _owner.Dispatcher.BeginInvoke(() => { if (!_closed) _failed(this, ex); });
        }
        finally
        {
            if (device != 0) Native.destroyFlip(device);
            _owner.Dispatcher.BeginInvoke(() =>
            {
                if (!_parent.IsDisposed && Native.GetParent(_child) == _parent.Handle) Native.DestroyWindow(_child);
            });
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _owner.LayoutUpdated -= Position;
        Hide();
        _frames.Writer.TryComplete();
    }

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    private static class Native
    {
        private const string Dll = "GraphSwap.dll";
        [DllImport(Dll)] internal static extern nint createChild(nint parent);
        [DllImport("user32")] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
        [DllImport("user32")] internal static extern bool ShowWindow(nint hwnd, int command);
        [DllImport("user32")] internal static extern bool DestroyWindow(nint hwnd);
        [DllImport("user32")] internal static extern nint GetParent(nint hwnd);
        [DllImport(Dll, CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int createFlip(nint hwnd, int w, int h, float dpi, int count, int segments, string shader, out nint renderer);
        [DllImport(Dll)] internal static extern int ready(nint renderer);
        [DllImport(Dll)] internal static extern int upload(nint renderer, int slot, [In] Vector4[] data, int count);
        [DllImport(Dll)] internal static extern int draw(nint renderer, [In] Vector4[] frame, int segments, [MarshalAs(UnmanagedType.I1)] bool overlay);
        [DllImport(Dll, CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int shape(nint renderer, in Ink ink, string? text);
        [DllImport(Dll)] internal static extern int endOverlay(nint renderer);
        [DllImport(Dll)] internal static extern int present(nint renderer);
        [DllImport(Dll)] internal static extern void destroyFlip(nint renderer);
    }
}
