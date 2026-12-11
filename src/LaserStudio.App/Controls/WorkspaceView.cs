using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaserStudio.Core.Gcode;
using LaserStudio.Core.Machine;
using LaserStudio.Core.Project;
using LaserStudio.Core.Vector;
using CPt = LaserStudio.Core.Gcode.Pt;
using Rect = System.Windows.Rect;

namespace LaserStudio.App.Controls;

/// <summary>
/// Work-area canvas: bed grid in machine coordinates, design items, toolpath preview, live progress and head position.
/// </summary>
public sealed class WorkspaceView : FrameworkElement
{
    private MachineConfig _machine = new();
    private IReadOnlyList<DesignItem> _items = Array.Empty<DesignItem>();
    private DesignItem? _selected;
    private MaterialPiece? _material;
    private bool _materialSelected;
    private bool _draggingMaterial;
    private IReadOnlyList<MotionSegment>? _outsideSegs;
    private Geometry? _outsideGeom;
    private JobAnalysis? _toolpath;
    private readonly List<Geometry> _burnBins = new();
    private Geometry? _travelGeom;
    private readonly GeometryStack _doneChunks = new();
    private int _doneSegIndex;
    private CPt? _head;
    private CPt _workOffset;
    private bool _laserOn;
    private readonly List<(CPt A, CPt B)> _simBurns = new();
    // Simulator burns are turned into geometry incrementally: only segments added since the last frame are copied
    // (under the lock) and appended as one frozen chunk; chunks are merged in a binary-counter fashion.
    private readonly GeometryStack _simChunks = new();
    private int _simConsumed;

    // Heavy line layers are rasterised into bitmaps at device resolution, so a live frame costs one DrawImage per
    // layer instead of re-stroking tens of thousands of segments (which made the display fall behind the machine
    // on long image jobs). The static toolpath is drawn once; done/sim burns are painted incrementally.
    private readonly LayerBitmap _pathBmp = new(), _doneBmp = new(), _simBmp = new();
    private readonly List<Geometry> _donePending = new(), _simPending = new();
    private DateTime _sizeSettledUtc = DateTime.MinValue;
    private DispatcherTimer? _settleTimer;
    private bool _showTravel = true;

    // Cached placed geometry of vector items (rebuilt only when placement, artwork or offset change).
    private readonly ConditionalWeakTable<VectorItem, VectorGeomCache> _vecCache = new();

    // Redraw throttling for high-rate updates (status reports, progress, simulator burns).
    private static readonly TimeSpan MinLiveFrameInterval = TimeSpan.FromMilliseconds(50);
    private DateTime _lastRenderUtc = DateTime.MinValue;
    private DispatcherTimer? _throttleTimer;

    private sealed class VectorGeomCache
    {
        public object? Key;
        public Geometry? Geometry;
    }

    /// <summary>A bitmap the size of the control (device pixels) that line layers are rendered into.</summary>
    private sealed class LayerBitmap
    {
        private RenderTargetBitmap? _bmp;
        private int _w, _h;
        private double _scaleX = 1, _scaleY = 1;
        public bool Valid => _bmp is not null;
        public void Reset() => _bmp = null;

        /// <summary>Makes sure the bitmap matches the control; returns true when it was (re)created empty.</summary>
        public bool Ensure(Visual owner, double width, double height)
        {
            var dpi = VisualTreeHelper.GetDpi(owner);
            int w = Math.Max(1, (int)Math.Ceiling(width * dpi.DpiScaleX)), h = Math.Max(1, (int)Math.Ceiling(height * dpi.DpiScaleY));
            if (_bmp is not null && w == _w && h == _h && dpi.DpiScaleX == _scaleX && dpi.DpiScaleY == _scaleY) return false;
            _w = w; _h = h; _scaleX = dpi.DpiScaleX; _scaleY = dpi.DpiScaleY;
            _bmp = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            return true;
        }

        /// <summary>Paints on top of what the bitmap already holds.</summary>
        public void Paint(Action<DrawingContext> draw)
        {
            if (_bmp is null) return;
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen()) draw(dc);
            _bmp.Render(v);
        }

        public void DrawTo(DrawingContext dc)
        {
            if (_bmp is not null) dc.DrawImage(_bmp, new Rect(0, 0, _w / _scaleX, _h / _scaleY));
        }
    }

    /// <summary>
    /// Holds frozen geometries; equal-sized neighbours are merged into a <see cref="GeometryGroup"/> so the number of
    /// draw calls stays logarithmic in the number of appended chunks.
    /// </summary>
    private sealed class GeometryStack
    {
        private readonly List<(Geometry G, int Size)> _items = new();
        public int Count => _items.Count;
        public void Clear() => _items.Clear();
        public void Add(Geometry g)
        {
            var cur = (G: g, Size: 1);
            while (_items.Count > 0 && _items[^1].Size == cur.Size)
            {
                var top = _items[^1];
                _items.RemoveAt(_items.Count - 1);
                var grp = new GeometryGroup();
                grp.Children.Add(top.G);
                grp.Children.Add(cur.G);
                grp.Freeze();
                cur = (grp, top.Size * 2);
            }
            _items.Add(cur);
        }
        public void Draw(DrawingContext dc, Pen pen)
        {
            foreach (var (g, _) in _items) dc.DrawGeometry(null, pen, g);
        }
        public IEnumerable<Geometry> Items => _items.Select(x => x.G);
    }

    // interaction
    private bool _dragging;
    private Point _dragStartPx;
    private double _dragItemX, _dragItemY;
    // handle interaction: 0..7 = resize handles (TL,T,TR,R,BR,B,BL,L), 8 = rotate
    private int _handle = -1;
    private double _hW, _hH, _hRot, _hStartAngle;
    private CPt _hCenter;

    public Func<DesignItem, ImageSource?>? ImageProvider { get; set; }
    public bool ShowTravel
    {
        get => _showTravel;
        set { if (_showTravel == value) return; _showTravel = value; _pathBmp.Reset(); InvalidateVisual(); }
    }
    public bool AllowEditing { get; set; } = true;

    public event Action<DesignItem?>? SelectionChanged;
    public event Action<DesignItem>? ItemMoved;
    /// <summary>Double-click on an item (opens its editor, e.g. for parametric shapes).</summary>
    public event Action<DesignItem>? ItemDoubleClicked;
    /// <summary>A resize or rotation with the canvas handles finished (size/rotation already applied).</summary>
    public event Action<DesignItem>? ItemTransformed;
    /// <summary>A mouse drag (move, resize, rotate, material) ended – used to commit one undo step per drag.</summary>
    public event Action? InteractionEnded;
    /// <summary>True while the user drags an item, a handle or the material.</summary>
    public bool IsInteracting => _dragging || _draggingMaterial || _handle >= 0;
    public event Action<CPt>? CursorMoved;
    /// <summary>The material was dragged to a new position (work coordinates).</summary>
    public event Action<MaterialPiece>? MaterialMoved;
    public event Action<MaterialPiece>? MaterialDoubleClicked;

    private static readonly Brush BedBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF4, 0xEE, 0xE2)));
    private static readonly Pen GridMinor = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x70, 0x50)), 0.5));
    private static readonly Pen GridMajor = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0x80, 0x70, 0x50)), 0.8));
    private static readonly Pen BedBorder = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x55, 0x5A, 0x63)), 1.5));
    private static readonly Pen SelPen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), 1.5) { DashStyle = DashStyles.Dash });
    private static readonly Pen ItemPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0x3B, 0x82, 0xF6)), 1));
    private static readonly Pen VecPen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x37)), 1));
    private static readonly Pen TravelPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0x38, 0xBD, 0xF8)), 0.6) { DashStyle = DashStyles.Dot });
    private static readonly Pen DonePen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0xD0, 0xEA, 0x58, 0x0C)), 1.2));
    private static readonly Pen SimBurnPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0xE0, 0x7C, 0x2D, 0x12)), 1.4));
    private static readonly Brush VecFill = Freeze(new SolidColorBrush(Color.FromArgb(0x80, 0x1F, 0x29, 0x37)));
    private static readonly Brush CanvasBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x15, 0x17, 0x1B)));
    private static readonly Brush SelTextBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD)));
    private static readonly Brush HeadBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)));
    private static readonly Pen OriginPen = FreezePen(new Pen(Brushes.SeaGreen, 1.5));
    private static readonly Typeface Face = new("Segoe UI");
    /// <summary>Diagonal hatch drawn over objects that are excluded from the job.</summary>
    private static readonly Brush ExcludedHatch = Freeze(new DrawingBrush
    {
        TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 8, 8), ViewportUnits = BrushMappingMode.Absolute,
        Drawing = new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0x6B, 0x72, 0x80)), 1.2),
            Geometry.Parse("M0,8 L8,0 M-2,2 L2,-2 M6,10 L10,6")),
    });
    private static readonly Brush ExcludedTint = Freeze(new SolidColorBrush(Color.FromArgb(0x50, 0x9C, 0xA3, 0xAF)));
    private static readonly Pen ExcludedPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0x6B, 0x72, 0x80)), 1) { DashStyle = DashStyles.Dot });
    private static readonly Brush MaterialBrush = Freeze(new LinearGradientBrush(
        Color.FromArgb(0xE0, 0xD9, 0xB0, 0x7A), Color.FromArgb(0xE0, 0xC4, 0x93, 0x5C), 35));
    private static readonly Pen MaterialPen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x8B, 0x5E, 0x34)), 1.5));
    private static readonly Pen MaterialSelPen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), 2));
    private static readonly Pen MarginPen = FreezePen(new Pen(new SolidColorBrush(Color.FromArgb(0xA0, 0x8B, 0x5E, 0x34)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Brush MaterialText = Freeze(new SolidColorBrush(Color.FromRgb(0x5C, 0x3D, 0x1E)));
    private static readonly Brush OutsideBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x22, 0x22)));
    private static readonly Brush HandleFill = Freeze(new SolidColorBrush(Colors.White));
    private static readonly Pen HandlePen = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)), 1.5));
    private static readonly Brush LockBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B)));

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

    public WorkspaceView()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void SetMachine(MachineConfig m) { _machine = m; InvalidateVisual(); }
    public void SetItems(IReadOnlyList<DesignItem> items, DesignItem? selected) { _items = items; _selected = selected; InvalidateVisual(); }
    public void SetWorkOffset(CPt off) { if (off != _workOffset) { _workOffset = off; RebuildToolpath(); RebuildOutside(); InvalidateVisual(); } }

    /// <summary>The material piece (MACHINE / bed coordinates – it does not move with the work offset) drawn under the designs; null = none placed.</summary>
    public void SetMaterial(MaterialPiece? m)
    {
        _material = m;
        if (m is null) _materialSelected = false;
        InvalidateVisual();
    }

    /// <summary>Burn segments (machine coordinates, as in <see cref="MaterialReport"/>) outside the material's usable area, highlighted red after Preview.</summary>
    public void SetMaterialOutside(IReadOnlyList<MotionSegment>? segs)
    {
        _outsideSegs = segs is { Count: > 0 } ? segs : null;
        RebuildOutside();
        InvalidateVisual();
    }

    private void RebuildOutside()
    {
        _outsideGeom = null;
        if (_outsideSegs is null) return;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
            foreach (var sg in _outsideSegs)
            {
                ctx.BeginFigure(new Point(sg.From.X, sg.From.Y), false, false);
                ctx.LineTo(new Point(sg.To.X, sg.To.Y), true, false);
            }
        g.Freeze();
        _outsideGeom = g;
    }
    public void SetHead(CPt? machinePos, bool laserOn)
    {
        if (_head == machinePos && _laserOn == laserOn) return;
        _head = machinePos;
        _laserOn = laserOn;
        RequestRender();
    }

    /// <summary>
    /// Requests a redraw for high-rate live updates. Coalesces requests so the canvas is rendered at most every
    /// <see cref="MinLiveFrameInterval"/>; user-driven changes still call <see cref="UIElement.InvalidateVisual"/> directly.
    /// </summary>
    public void RequestRender()
    {
        var since = DateTime.UtcNow - _lastRenderUtc;
        if (since >= MinLiveFrameInterval) { InvalidateVisual(); return; }
        if (_throttleTimer is null)
        {
            _throttleTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
            _throttleTimer.Tick += (_, _) => { _throttleTimer!.Stop(); InvalidateVisual(); };
        }
        if (!_throttleTimer.IsEnabled)
        {
            _throttleTimer.Interval = MinLiveFrameInterval - since;
            _throttleTimer.Start();
        }
    }

    /// <summary>Redraws if the simulator reported new burn segments since the last frame (cheap to call often).</summary>
    public void RefreshSimBurns()
    {
        int count;
        lock (_simBurns) count = _simBurns.Count;
        if (count != _simConsumed) RequestRender();
    }

    public void SetToolpath(JobAnalysis? a)
    {
        _toolpath = a;
        if (a is null) { _outsideSegs = null; _outsideGeom = null; }
        _doneChunks.Clear();
        _donePending.Clear();
        _doneBmp.Reset();
        _doneSegIndex = 0;
        RebuildToolpath();
        InvalidateVisual();
    }

    public void ClearSimBurns()
    {
        lock (_simBurns) { _simBurns.Clear(); }
        _simChunks.Clear();
        _simPending.Clear();
        _simBmp.Reset();
        _simConsumed = 0;
        InvalidateVisual();
    }

    /// <summary>Thread-safe: called from the simulator thread.</summary>
    public void AddSimBurn(CPt a, CPt b)
    {
        lock (_simBurns) { if (_simBurns.Count < 2_000_000) _simBurns.Add((a, b)); }
    }

    /// <summary>Marks program lines up to (exclusive) <paramref name="executedLine"/> as done.</summary>
    public void SetProgress(int executedLine)
    {
        if (_toolpath is null) return;
        var segs = _toolpath.Segments;
        if (executedLine <= 0)
        {
            if (_doneSegIndex > 0) { _doneChunks.Clear(); _donePending.Clear(); _doneBmp.Reset(); _doneSegIndex = 0; RequestRender(); }
            return;
        }
        int end = _doneSegIndex;
        while (end < segs.Count && segs[end].Line < executedLine) end++;
        if (end > _doneSegIndex)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
                for (int i = _doneSegIndex; i < end; i++)
                {
                    var s = segs[i];
                    if (!s.Burns) continue;
                    ctx.BeginFigure(ToMm(s.From), false, false);
                    ctx.LineTo(ToMm(s.To), true, false);
                }
            g.Freeze();
            _doneChunks.Add(g);
            _donePending.Add(g);
            _doneSegIndex = end;
            RequestRender();
        }
    }

    private Pen DoneLayerPen() => new(DonePen.Brush, Math.Max(1.4 / Scale, 0.08));

    /// <summary>Travel moves and burn moves (shaded by power) of the prepared job.</summary>
    private void DrawStaticToolpath(DrawingContext dc)
    {
        dc.PushTransform(MmTransform);
        double w = 1.0 / Scale; // 1 px lines regardless of zoom
        if (ShowTravel && _travelGeom is not null) dc.DrawGeometry(null, new Pen(TravelPen.Brush, 0.7 * w) { DashStyle = DashStyles.Dot }, _travelGeom);
        for (int b = 0; b < _burnBins.Count; b++)
        {
            byte shade = (byte)(200 - 170 * (b + 1) / _burnBins.Count);
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(shade, (byte)(shade * 0.85), (byte)(shade * 0.7))), Math.Max(w, 0.08));
            dc.DrawGeometry(null, pen, _burnBins[b]);
        }
        dc.Pop();
    }

    private void PaintLayer(LayerBitmap bmp, IEnumerable<Geometry> geoms, Pen pen) => bmp.Paint(dc =>
    {
        dc.PushTransform(MmTransform);
        foreach (var g in geoms) dc.DrawGeometry(null, pen, g);
        dc.Pop();
    });

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // Rasterising the layers costs a few hundred ms on big jobs: wait until the size stops changing.
        _sizeSettledUtc = DateTime.UtcNow + SizeSettleDelay;
        _settleTimer ??= new DispatcherTimer(SizeSettleDelay, DispatcherPriority.Background, (_, _) => { _settleTimer!.Stop(); InvalidateVisual(); }, Dispatcher);
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private static readonly TimeSpan SizeSettleDelay = TimeSpan.FromMilliseconds(250);

    // Geometry is built in "mm space" (machine coords, Y up) and mapped with a transform at render time.
    private Point ToMm(CPt workPt) => new(workPt.X + _workOffset.X, workPt.Y + _workOffset.Y);

    private void RebuildToolpath()
    {
        _pathBmp.Reset();
        _burnBins.Clear();
        _travelGeom = null;
        if (_toolpath is null) return;
        const int bins = 6;
        var geoms = Enumerable.Range(0, bins).Select(_ => new StreamGeometry()).ToArray();
        var ctxs = geoms.Select(g => g.Open()).ToArray();
        var travel = new StreamGeometry();
        double maxS = Math.Max(1, _machine.MaxS);
        using (var tctx = travel.Open())
        {
            foreach (var s in _toolpath.Segments)
            {
                if (s.Length <= 0) continue;
                if (s.Burns)
                {
                    int b = Math.Clamp((int)(s.S / maxS * bins), 0, bins - 1);
                    ctxs[b].BeginFigure(ToMm(s.From), false, false);
                    ctxs[b].LineTo(ToMm(s.To), true, false);
                }
                else
                {
                    tctx.BeginFigure(ToMm(s.From), false, false);
                    tctx.LineTo(ToMm(s.To), true, false);
                }
            }
        }
        foreach (var c in ctxs) c.Close();
        foreach (var g in geoms) { g.Freeze(); _burnBins.Add(g); }
        travel.Freeze();
        _travelGeom = travel;
    }

    // ───────────── layout & mapping ─────────────

    private double Scale => Math.Max(0.1, Math.Min((ActualWidth - 50) / Math.Max(1, _machine.TravelX), (ActualHeight - 40) / Math.Max(1, _machine.TravelY)));
    private double OriginPxX => 34 + (ActualWidth - 50 - _machine.TravelX * Scale) / 2;
    private double OriginPxY => ActualHeight - 22 - (ActualHeight - 40 - _machine.TravelY * Scale) / 2; // y of machine 0

    private Point MmToPx(double x, double y) => new(OriginPxX + x * Scale, OriginPxY - y * Scale);
    private CPt PxToMm(Point p) => new((p.X - OriginPxX) / Scale, (OriginPxY - p.Y) / Scale);
    private Transform MmTransform => new MatrixTransform(Scale, 0, 0, -Scale, OriginPxX, OriginPxY);

    protected override void OnRender(DrawingContext dc)
    {
        _lastRenderUtc = DateTime.UtcNow;
        dc.DrawRectangle(CanvasBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
        double tx = _machine.TravelX, ty = _machine.TravelY, s = Scale;
        var bed = new Rect(MmToPx(0, ty), MmToPx(tx, 0));
        dc.DrawRectangle(BedBrush, null, bed);

        // Grid every 1 mm (if dense enough) and 5 mm, labels every 10 mm.
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (int i = 0; i <= (int)tx; i++)
        {
            if (i % 5 != 0 && s < 6) continue;
            var pen = i % 5 == 0 ? GridMajor : GridMinor;
            dc.DrawLine(pen, MmToPx(i, 0), MmToPx(i, ty));
            if (i % 10 == 0) DrawText(dc, i.ToString(CultureInfo.InvariantCulture), MmToPx(i, 0) + new Vector(-4, 4), 10, dpi, Brushes.Gray);
        }
        for (int j = 0; j <= (int)ty; j++)
        {
            if (j % 5 != 0 && s < 6) continue;
            var pen = j % 5 == 0 ? GridMajor : GridMinor;
            dc.DrawLine(pen, MmToPx(0, j), MmToPx(tx, j));
            if (j % 10 == 0) DrawText(dc, j.ToString(CultureInfo.InvariantCulture), MmToPx(0, j) + new Vector(-24, -7), 10, dpi, Brushes.Gray);
        }
        dc.DrawRectangle(null, BedBorder, bed);

        // Work origin marker (if offset).
        var wo = MmToPx(_workOffset.X, _workOffset.Y);
        dc.DrawLine(OriginPen, wo + new Vector(-6, 0), wo + new Vector(6, 0));
        dc.DrawLine(OriginPen, wo + new Vector(0, -6), wo + new Vector(0, 6));

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));

        // Material piece (under the designs).
        if (_material is { } mat) DrawMaterial(dc, mat, dpi);

        // Design items (only when no toolpath is shown, or underneath it faintly). Rotation is CCW in mm (Y up),
        // i.e. a negative angle on screen (Y down). Excluded items stay visible, greyed and hatched.
        foreach (var it in _items)
        {
            var r = new Rect(MmToPx(it.X + _workOffset.X, it.Y + it.Height + _workOffset.Y), MmToPx(it.X + it.Width + _workOffset.X, it.Y + _workOffset.Y));
            var centerPx = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            bool rotated = it.IsRotated;
            var rot = new RotateTransform(-GeometryOps.NormalizeDeg(it.RotationDeg), centerPx.X, centerPx.Y);
            bool excluded = !it.Enabled;
            if (_toolpath is not null || excluded) dc.PushOpacity(excluded ? 0.35 : 0.25);
            switch (it)
            {
                case ImageItem:
                    if (ImageProvider?.Invoke(it) is { } img)
                    {
                        if (rotated) dc.PushTransform(rot);
                        dc.PushTransform(new ScaleTransform(it.MirrorX ? -1 : 1, it.MirrorY ? -1 : 1, centerPx.X, centerPx.Y));
                        dc.DrawImage(img, r);
                        dc.Pop();
                        if (rotated) dc.Pop();
                    }
                    break;
                case VectorItem v:
                    {
                        bool filled = v.Profile.Operation == Core.Profiles.Operation.Fill;
                        var g = VectorGeometry(v, filled);
                        dc.PushTransform(MmTransform);
                        dc.DrawGeometry(filled ? VecFill : null, new Pen(VecPen.Brush, 1.0 / s), g);
                        dc.Pop();
                        break;
                    }
            }
            if (_toolpath is not null || excluded) dc.Pop();
            // Box (rotated with the item), hatch for excluded items, lock badge.
            if (rotated) dc.PushTransform(rot);
            if (excluded)
            {
                dc.DrawRectangle(ExcludedTint, null, r);
                dc.DrawRectangle(ExcludedHatch, ExcludedPen, r);
            }
            dc.DrawRectangle(null, ReferenceEquals(it, _selected) ? SelPen : ItemPen, r);
            if (rotated) dc.Pop();
            var top = rotated ? rot.TransformBounds(r).TopLeft : r.TopLeft;
            if (it.Locked) DrawText(dc, "🔒", new Point(rotated ? rot.TransformBounds(r).Right - 14 : r.Right - 14, top.Y - 16), 11, dpi, LockBrush);
            if (ReferenceEquals(it, _selected))
            {
                string label = $"{it.Width:0.#} × {it.Height:0.#} mm" + (rotated ? $" · {GeometryOps.NormalizeDeg(it.RotationDeg):0.#}°" : "") + (excluded ? " · not in job" : "");
                DrawText(dc, label, top + new Vector(0, -16), 11, dpi, SelTextBrush);
                if (HandlesActive) DrawHandles(dc, it);
            }
        }

        // Toolpath: static paths, then what has been executed. While the size is still changing (window resize) the
        // layers are stroked directly; once it settles they come from bitmaps (see LayerBitmap).
        bool cached = DateTime.UtcNow >= _sizeSettledUtc;
        if (_toolpath is not null)
        {
            if (cached)
            {
                if (_pathBmp.Ensure(this, ActualWidth, ActualHeight) || !_pathBmp.Valid)
                    _pathBmp.Paint(DrawStaticToolpath);
                _pathBmp.DrawTo(dc);
                if (_doneBmp.Ensure(this, ActualWidth, ActualHeight))
                {
                    _donePending.Clear();
                    PaintLayer(_doneBmp, _doneChunks.Items, DoneLayerPen());
                }
                else if (_donePending.Count > 0) PaintLayer(_doneBmp, _donePending, DoneLayerPen());
                _donePending.Clear();
                _doneBmp.DrawTo(dc);
            }
            else
            {
                DrawStaticToolpath(dc);
                dc.PushTransform(MmTransform);
                _doneChunks.Draw(dc, DoneLayerPen());
                dc.Pop();
            }
        }

        // Burns outside the material (after Preview): red, drawn over the toolpath so they cannot be missed.
        if (_outsideGeom is not null)
        {
            dc.PushTransform(MmTransform);
            dc.DrawGeometry(null, new Pen(OutsideBrush, Math.Max(2.5 / s, 0.1)), _outsideGeom);
            dc.Pop();
        }

        // Simulated burns (what the simulator actually "burned").
        AppendNewSimBurns();
        if (_simChunks.Count > 0)
        {
            var simPen = new Pen(SimBurnPen.Brush, Math.Max(1.6 / s, 0.08));
            if (cached)
            {
                if (_simBmp.Ensure(this, ActualWidth, ActualHeight)) { _simPending.Clear(); PaintLayer(_simBmp, _simChunks.Items, simPen); }
                else if (_simPending.Count > 0) PaintLayer(_simBmp, _simPending, simPen);
                _simPending.Clear();
                _simBmp.DrawTo(dc);
            }
            else
            {
                dc.PushTransform(MmTransform);
                _simChunks.Draw(dc, simPen);
                dc.Pop();
            }
        }

        // Laser head.
        if (_head is { } h)
        {
            var hp = MmToPx(h.X, h.Y);
            var col = _laserOn ? Brushes.Red : HeadBrush;
            var pen = new Pen(col, 1.5);
            dc.DrawEllipse(null, pen, hp, 7, 7);
            dc.DrawLine(pen, hp + new Vector(-11, 0), hp + new Vector(11, 0));
            dc.DrawLine(pen, hp + new Vector(0, -11), hp + new Vector(0, 11));
            if (_laserOn) dc.DrawEllipse(Brushes.Red, null, hp, 2.5, 2.5);
        }
        dc.Pop();
    }

    private void DrawMaterial(DrawingContext dc, MaterialPiece m, double dpi)
    {
        // Machine (bed) coordinates: no work offset.
        var r = new Rect(MmToPx(m.X, m.Y + m.Height), MmToPx(m.X + m.Width, m.Y));
        var pen = _materialSelected ? MaterialSelPen : MaterialPen;
        bool ellipse = m.Shape == MaterialShape.Ellipse;
        if (ellipse) dc.DrawEllipse(MaterialBrush, pen, new Point(r.X + r.Width / 2, r.Y + r.Height / 2), r.Width / 2, r.Height / 2);
        else dc.DrawRectangle(MaterialBrush, pen, r);
        double mpx = Math.Max(0, m.EdgeMarginMm) * Scale;
        if (mpx > 0.5 && r.Width > 2 * mpx && r.Height > 2 * mpx)
        {
            // The same usable area the material check uses (for an elongated ellipse the true inner offset curve).
            var outline = MaterialCheck.UsableOutline(m);
            if (outline.Count >= 3)
            {
                var g = new StreamGeometry();
                using (var ctx = g.Open())
                {
                    ctx.BeginFigure(MmToPx(outline[0].X, outline[0].Y), false, true);
                    for (int i = 1; i < outline.Count; i++) ctx.LineTo(MmToPx(outline[i].X, outline[i].Y), true, false);
                }
                g.Freeze();
                dc.DrawGeometry(null, MarginPen, g);
            }
        }
        string label = $"{m.Name} · {m.ThicknessMm:0.#} mm" + (m.Locked ? "  🔒" : "");
        DrawText(dc, label, new Point(r.X + 3, r.Bottom + 2), 10.5, dpi, Brushes.BurlyWood);
    }

    /// <summary>True when the MACHINE point lies on the material.</summary>
    private bool MaterialContains(CPt machine)
    {
        if (_material is not { } m || m.Width <= 0 || m.Height <= 0) return false;
        if (m.Shape == MaterialShape.Ellipse)
        {
            double u = (machine.X - (m.X + m.Width / 2)) / (m.Width / 2), v = (machine.Y - (m.Y + m.Height / 2)) / (m.Height / 2);
            return u * u + v * v <= 1;
        }
        return machine.X >= m.X && machine.X <= m.X + m.Width && machine.Y >= m.Y && machine.Y <= m.Y + m.Height;
    }

    /// <summary>Converts a point of this control to work coordinates (mm), e.g. for drop targets.</summary>
    public CPt ScreenToWork(Point p)
    {
        var mm = PxToMm(p);
        return new CPt(mm.X - _workOffset.X, mm.Y - _workOffset.Y);
    }

    /// <summary>Copies only the simulator segments added since the last frame and appends them as one frozen chunk.</summary>
    private void AppendNewSimBurns()
    {
        (CPt A, CPt B)[]? fresh = null;
        lock (_simBurns)
        {
            int count = _simBurns.Count;
            if (count < _simConsumed) { _simChunks.Clear(); _simPending.Clear(); _simBmp.Reset(); _simConsumed = 0; } // cleared from elsewhere
            if (count > _simConsumed)
            {
                fresh = new (CPt, CPt)[count - _simConsumed];
                _simBurns.CopyTo(_simConsumed, fresh, 0, fresh.Length);
                _simConsumed = count;
            }
        }
        if (fresh is null) return;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
            foreach (var (a, b) in fresh)
            {
                ctx.BeginFigure(new Point(a.X, a.Y), false, false);
                ctx.LineTo(new Point(b.X, b.Y), true, false);
            }
        g.Freeze();
        _simChunks.Add(g);
        _simPending.Add(g);
    }

    /// <summary>Placed geometry of a vector item in mm space (machine coordinates), cached per item.</summary>
    private Geometry VectorGeometry(VectorItem v, bool filled)
    {
        var key = (v.X, v.Y, v.Width, v.Height, v.MirrorX, v.MirrorY, v.Paths, v.Paths.Count, filled, _workOffset, v.RotationDeg, v.Shape);
        var cache = _vecCache.GetOrCreateValue(v);
        if (cache.Geometry is not null && Equals(cache.Key, key)) return cache.Geometry;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
            foreach (var p in v.PlacedRotated())
            {
                if (p.Points.Count < 2) continue;
                ctx.BeginFigure(ToMm(p.Points[0]), p.Closed && filled, p.Closed);
                for (int k = 1; k < p.Points.Count; k++) ctx.LineTo(ToMm(p.Points[k]), true, false);
            }
        g.Freeze();
        cache.Key = key;
        cache.Geometry = g;
        return g;
    }

    private static void DrawText(DrawingContext dc, string s, Point p, double size, double dpi, Brush b)
    {
        var ft = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, b, dpi);
        dc.DrawText(ft, p);
    }

    // ───────────── resize / rotate handles ─────────────

    private bool HandlesActive => AllowEditing && _selected is { Locked: false };

    /// <summary>Handle positions in screen px: 8 resize handles (TL,T,TR,R,BR,B,BL,L) and the rotate handle.</summary>
    private Point[] HandlePoints(DesignItem it)
    {
        double x0 = it.X, y0 = it.Y, x1 = it.X + it.Width, y1 = it.Y + it.Height, xm = (x0 + x1) / 2, ym = (y0 + y1) / 2;
        var local = new[] { new CPt(x0, y1), new CPt(xm, y1), new CPt(x1, y1), new CPt(x1, ym), new CPt(x1, y0), new CPt(xm, y0), new CPt(x0, y0), new CPt(x0, ym) };
        var pts = new Point[9];
        for (int i = 0; i < 8; i++) pts[i] = WorkToPx(it.IsRotated ? GeometryOps.Rotate(local[i], it.RotationDeg, it.Center) : local[i]);
        // Rotate handle: 22 px beyond the top edge, along the item's "up" direction.
        var top = pts[1];
        var c = WorkToPx(it.Center);
        var dir = top - c;
        if (dir.Length < 1e-6) dir = new Vector(0, -1); else dir.Normalize();
        pts[8] = top + dir * 22;
        return pts;
    }

    private Point WorkToPx(CPt w) => MmToPx(w.X + _workOffset.X, w.Y + _workOffset.Y);

    private void DrawHandles(DrawingContext dc, DesignItem it)
    {
        var h = HandlePoints(it);
        dc.DrawLine(HandlePen, h[1], h[8]);
        for (int i = 0; i < 8; i++) dc.DrawRectangle(HandleFill, HandlePen, new Rect(h[i].X - 4, h[i].Y - 4, 8, 8));
        dc.DrawEllipse(HandleFill, HandlePen, h[8], 5, 5);
    }

    private int HitHandle(Point p)
    {
        if (!HandlesActive || _selected is null) return -1;
        var h = HandlePoints(_selected);
        for (int i = 8; i >= 0; i--) if ((h[i] - p).Length <= 7) return i;
        return -1;
    }

    private Cursor HandleCursor(int i, DesignItem it)
    {
        if (i == 8) return Cursors.Hand;
        // Direction of the handle on screen, rounded to the nearest of the 4 resize cursors.
        var v = HandlePoints(it)[i] - WorkToPx(it.Center);
        double a = (Math.Atan2(-v.Y, v.X) * 180 / Math.PI + 360) % 180; // 0..180, 0 = horizontal
        return a < 22.5 || a >= 157.5 ? Cursors.SizeWE : a < 67.5 ? Cursors.SizeNESW : a < 112.5 ? Cursors.SizeNS : Cursors.SizeNWSE;
    }

    private void BeginHandleDrag(int handle, DesignItem it, Point p)
    {
        _handle = handle;
        _hW = it.Width; _hH = it.Height; _hRot = it.RotationDeg; _hCenter = it.Center;
        var mm = PxToMm(p);
        var w = new CPt(mm.X - _workOffset.X, mm.Y - _workOffset.Y);
        _hStartAngle = Math.Atan2(w.Y - _hCenter.Y, w.X - _hCenter.X) * 180 / Math.PI;
        CaptureMouse();
    }

    private void UpdateHandleDrag(DesignItem it, Point p)
    {
        var mm = PxToMm(p);
        var w = new CPt(mm.X - _workOffset.X, mm.Y - _workOffset.Y);
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (_handle == 8)
        {
            double a = Math.Atan2(w.Y - _hCenter.Y, w.X - _hCenter.X) * 180 / Math.PI;
            double rot = _hRot + (a - _hStartAngle);
            double snap = shift ? 15 : 1;
            rot = GeometryOps.NormalizeDeg(Math.Round(rot / snap) * snap);
            if (Math.Abs(rot - GeometryOps.NormalizeDeg(it.RotationDeg)) < 1e-9) return;
            it.RotationDeg = rot;
            ItemMoved?.Invoke(it);
            InvalidateVisual();
            return;
        }
        // Resize in the item's own (unrotated) frame around the original centre; the opposite handle stays fixed.
        var q = GeometryOps.Rotate(w, -_hRot, _hCenter);
        double hx0 = _hCenter.X - _hW / 2, hx1 = _hCenter.X + _hW / 2, hy0 = _hCenter.Y - _hH / 2, hy1 = _hCenter.Y + _hH / 2;
        int sx = _handle switch { 0 or 6 or 7 => -1, 2 or 3 or 4 => 1, _ => 0 };
        int sy = _handle switch { 0 or 1 or 2 => 1, 4 or 5 or 6 => -1, _ => 0 };
        double ax = sx < 0 ? hx1 : hx0, ay = sy > 0 ? hy0 : hy1; // anchor (opposite side)
        double nw = sx == 0 ? _hW : Math.Max(0.5, (q.X - ax) * sx);
        double nh = sy == 0 ? _hH : Math.Max(0.5, (q.Y - ay) * sy);
        // All handles follow "Lock aspect" (an edge handle then scales the other side symmetrically); untick it to
        // stretch. Shift inverts it for this drag.
        bool keep = it.LockAspect ^ shift;
        if (keep && _hW > 1e-9 && _hH > 1e-9)
        {
            double k = sx == 0 ? nh / _hH : sy == 0 ? nw / _hW : Math.Max(nw / _hW, nh / _hH);
            nw = Math.Max(0.5, _hW * k); nh = Math.Max(0.5, _hH * k);
        }
        nw = Math.Round(nw, 1); nh = Math.Round(nh, 1);
        // New centre in the local frame: anchored side stays put; an untouched axis stays centred.
        double lcx = sx == 0 ? _hCenter.X : ax + sx * nw / 2;
        double lcy = sy == 0 ? _hCenter.Y : ay + sy * nh / 2;
        var c = GeometryOps.Rotate(new CPt(lcx, lcy), _hRot, _hCenter);
        double nx = Math.Round(c.X - nw / 2, 2), ny = Math.Round(c.Y - nh / 2, 2);
        if (Math.Abs(nw - it.Width) < 1e-9 && Math.Abs(nh - it.Height) < 1e-9 && Math.Abs(nx - it.X) < 1e-9 && Math.Abs(ny - it.Y) < 1e-9) return;
        it.Width = nw; it.Height = nh; it.X = nx; it.Y = ny;
        ItemMoved?.Invoke(it);
        InvalidateVisual();
    }

    // ───────────── mouse ─────────────

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (e.ClickCount == 1 && HitHandle(e.GetPosition(this)) is >= 0 and var hh && _selected is not null)
        {
            BeginHandleDrag(hh, _selected, e.GetPosition(this));
            e.Handled = true;
            return;
        }
        var mm = PxToMm(e.GetPosition(this));
        var work = new CPt(mm.X - _workOffset.X, mm.Y - _workOffset.Y);
        var hit = HitTest(work);
        bool materialHit = hit is null && MaterialContains(mm);
        if (materialHit != _materialSelected) { _materialSelected = materialHit; InvalidateVisual(); }
        if (materialHit && e.ClickCount == 2 && _material is not null)
        {
            MaterialDoubleClicked?.Invoke(_material);
            e.Handled = true;
            return;
        }
        if (materialHit && AllowEditing && _material is { Locked: false } mat)
        {
            _draggingMaterial = true;
            _dragStartPx = e.GetPosition(this);
            _dragItemX = mat.X;
            _dragItemY = mat.Y;
            CaptureMouse();
        }
        if (!ReferenceEquals(hit, _selected))
        {
            _selected = hit;
            SelectionChanged?.Invoke(hit);
            InvalidateVisual();
        }
        if (hit is not null && e.ClickCount == 2)
        {
            ItemDoubleClicked?.Invoke(hit);
            e.Handled = true;
            return;
        }
        if (hit is not null && AllowEditing && !hit.Locked)
        {
            _dragging = true;
            _dragStartPx = e.GetPosition(this);
            _dragItemX = hit.X;
            _dragItemY = hit.Y;
            CaptureMouse();
        }
        base.OnMouseLeftButtonDown(e);
    }

    /// <summary>Top-most item whose (rotated) box contains the work point, with a few pixels of tolerance.</summary>
    private DesignItem? HitTest(CPt work)
    {
        double tol = 3 / Scale;
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var it = _items[i];
            // Undo the item rotation so the test runs against the unrotated box.
            var q = it.IsRotated ? GeometryOps.Rotate(work, -it.RotationDeg, it.Center) : work;
            if (q.X >= it.X - tol && q.X <= it.X + it.Width + tol && q.Y >= it.Y - tol && q.Y <= it.Y + it.Height + tol) return it;
        }
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        var mm = PxToMm(p);
        CursorMoved?.Invoke(mm);
        if (_handle >= 0)
        {
            if (_selected is { Locked: false } hs && AllowEditing && e.LeftButton == MouseButtonState.Pressed) UpdateHandleDrag(hs, p);
            base.OnMouseMove(e);
            return;
        }
        int over = e.LeftButton == MouseButtonState.Released ? HitHandle(p) : -1;
        Cursor = over >= 0 && _selected is not null ? HandleCursor(over, _selected) : null;
        if (_draggingMaterial && _material is { Locked: false } mat && AllowEditing && e.LeftButton == MouseButtonState.Pressed)
        {
            var d = p - _dragStartPx;
            // Keep the piece on the bed (machine coordinates 0..travel).
            double nx = Math.Clamp(Math.Round((_dragItemX + d.X / Scale) * 10) / 10, 0, Math.Max(0, _machine.TravelX - mat.Width));
            double ny = Math.Clamp(Math.Round((_dragItemY - d.Y / Scale) * 10) / 10, 0, Math.Max(0, _machine.TravelY - mat.Height));
            if (Math.Abs(nx - mat.X) > 1e-9 || Math.Abs(ny - mat.Y) > 1e-9)
            {
                mat.X = nx;
                mat.Y = ny;
                MaterialMoved?.Invoke(mat);
                InvalidateVisual();
            }
        }
        if (_dragging && _selected is not null && !_selected.Locked && AllowEditing && e.LeftButton == MouseButtonState.Pressed)
        {
            var d = p - _dragStartPx;
            double nx = Math.Round((_dragItemX + d.X / Scale) * 10) / 10;
            double ny = Math.Round((_dragItemY - d.Y / Scale) * 10) / 10;
            if (Math.Abs(nx - _selected.X) > 1e-9 || Math.Abs(ny - _selected.Y) > 1e-9)
            {
                _selected.X = nx;
                _selected.Y = ny;
                ItemMoved?.Invoke(_selected);
                InvalidateVisual();
            }
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_handle >= 0)
        {
            _handle = -1;
            ReleaseMouseCapture();
            if (_selected is not null) ItemTransformed?.Invoke(_selected);
            InteractionEnded?.Invoke();
        }
        if (_dragging || _draggingMaterial) { _dragging = false; _draggingMaterial = false; ReleaseMouseCapture(); InteractionEnded?.Invoke(); }
        base.OnMouseLeftButtonUp(e);
    }
}
