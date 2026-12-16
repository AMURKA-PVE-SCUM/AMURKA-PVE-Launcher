using System.Diagnostics;
using System.Windows;
using System.Windows.Media;

namespace Amurka.Shared.UI.Controls;

public sealed class ParticleCanvas : FrameworkElement
{
    private struct Particle
    {
        public double X;
        public double Y;
        public double Size;
        public double SpeedX;
        public double SpeedY;
        public double Opacity;
    }

    private readonly VisualCollection _children;
    private readonly DrawingVisual _particleVisual = new();

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    private static readonly int HardwareTier = RenderCapability.Tier >> 16;
    private static readonly int ParticleCount = HardwareTier == 0 ? 22 : (HardwareTier == 1 ? 34 : 44);
    private readonly Particle[] _particles = new Particle[ParticleCount];
    private bool _isInitialized;
    private bool _isHooked;
    private bool _isWindowActive = true;
    private long _lastFrameTimestamp;

    private static readonly long ActiveIntervalTicks = (long)(Stopwatch.Frequency * 0.0166); // ~60 FPS
    private static readonly long InactiveIntervalTicks = (long)(Stopwatch.Frequency * 0.045); // ~22 FPS при неактивном окне

    private static readonly SolidColorBrush[] CachedBrushes = CreateBrushCache();

    private static SolidColorBrush[] CreateBrushCache()
    {
        var brushes = new SolidColorBrush[256];
        for (int i = 0; i < 256; i++)
        {
            // Фирменный изумрудный #00C878 (amurkapve.ru)
            var brush = new SolidColorBrush(Color.FromArgb((byte)i, 0, 200, 120));
            brush.Freeze();
            brushes[i] = brush;
        }
        return brushes;
    }

    private Window? _parentWindow;

    public ParticleCanvas()
    {
        _children = new VisualCollection(this) { _particleVisual };
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _parentWindow = Window.GetWindow(this);
        if (_parentWindow != null)
        {
            _parentWindow.StateChanged += OnWindowStateChanged;
            _parentWindow.Activated += OnWindowActivated;
            _parentWindow.Deactivated += OnWindowDeactivated;
            _parentWindow.IsVisibleChanged += OnParentWindowIsVisibleChanged;
            _parentWindow.ContentRendered += OnParentWindowContentRendered;
            _isWindowActive = _parentWindow.IsActive;
        }

        UpdateRenderingSubscription();
        RenderFrameNow();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_parentWindow != null)
        {
            _parentWindow.StateChanged -= OnWindowStateChanged;
            _parentWindow.Activated -= OnWindowActivated;
            _parentWindow.Deactivated -= OnWindowDeactivated;
            _parentWindow.IsVisibleChanged -= OnParentWindowIsVisibleChanged;
            _parentWindow.ContentRendered -= OnParentWindowContentRendered;
            _parentWindow = null;
        }
        UnhookRendering();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0 && !_isInitialized)
        {
            InitParticles(e.NewSize.Width, e.NewSize.Height);
            RenderFrameNow();
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateRenderingSubscription();
    private void OnWindowActivated(object? sender, EventArgs e)
    {
        _isWindowActive = true;
        UpdateRenderingSubscription();
    }
    private void OnWindowDeactivated(object? sender, EventArgs e) => _isWindowActive = false;
    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateRenderingSubscription();
    private void OnParentWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateRenderingSubscription();
    private void OnParentWindowContentRendered(object? sender, EventArgs e)
    {
        UpdateRenderingSubscription();
        RenderFrameNow();
    }

    private void UpdateRenderingSubscription()
    {
        bool isMinimized = _parentWindow?.WindowState == WindowState.Minimized;
        bool isWindowHidden = _parentWindow != null && _parentWindow.Visibility != Visibility.Visible;
        if (IsLoaded && IsVisible && !isMinimized && !isWindowHidden)
        {
            HookRendering();
        }
        else
        {
            UnhookRendering();
        }
    }

    private void HookRendering()
    {
        if (!_isHooked)
        {
            _lastFrameTimestamp = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRendering;
            _isHooked = true;
        }
    }

    private void UnhookRendering()
    {
        if (_isHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _isHooked = false;
        }
    }

    private void InitParticles(double width, double height)
    {
        for (int i = 0; i < _particles.Length; i++)
        {
            Particle p = CreateParticle(width, height);
            p.Y = Random.Shared.NextDouble() * height;
            _particles[i] = p;
        }
        _isInitialized = true;
    }

    private static Particle CreateParticle(double width, double height)
    {
        double diameter = 2.1 + Random.Shared.NextDouble() * 2.2;
        double radius = diameter * 0.5;
        double duration = 9.0 + Random.Shared.NextDouble() * 11.0;
        double effectiveHeight = height > 0 ? height : 605.0;
        double speedY = -(effectiveHeight * 1.1 / duration);

        return new Particle
        {
            X = Random.Shared.NextDouble() * (width > 0 ? width : 960),
            Y = effectiveHeight + 12.0,
            Size = radius,
            SpeedY = speedY,
            SpeedX = (Random.Shared.NextDouble() - 0.5) * 10.0,
            Opacity = 0.44 + Random.Shared.NextDouble() * 0.28
        };
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!IsVisible) return;

        long currentTimestamp = Stopwatch.GetTimestamp();
        long requiredInterval = _isWindowActive ? ActiveIntervalTicks : InactiveIntervalTicks;

        long elapsedTicks = currentTimestamp - _lastFrameTimestamp;
        if (elapsedTicks < requiredInterval)
            return;

        double dt = (double)elapsedTicks / Stopwatch.Frequency;
        if (dt > 0.1) dt = 0.016;

        _lastFrameTimestamp = currentTimestamp;

        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (!_isInitialized)
        {
            InitParticles(w, h);
        }

        for (int i = 0; i < _particles.Length; i++)
        {
            ref Particle p = ref _particles[i];
            p.X += p.SpeedX * dt;
            p.Y += p.SpeedY * dt;

            if (p.Y < -15)
            {
                Particle fresh = CreateParticle(w, h);
                p.X = fresh.X;
                p.Y = h + 12.0;
                p.Size = fresh.Size;
                p.SpeedX = fresh.SpeedX;
                p.SpeedY = fresh.SpeedY;
                p.Opacity = fresh.Opacity;
            }

            if (p.X < -15) p.X = w + 15;
            if (p.X > w + 15) p.X = -15;
        }

        RenderParticles(h);
    }

    private void RenderFrameNow()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (!_isInitialized)
        {
            InitParticles(w, h);
        }

        RenderParticles(h);
    }

    private void RenderParticles(double height)
    {
        double bottomLimit = height * 0.88;
        double topLimit = height * 0.12;

        using DrawingContext dc = _particleVisual.RenderOpen();
        for (int i = 0; i < _particles.Length; i++)
        {
            ref readonly Particle p = ref _particles[i];

            double fade;
            if (p.Y > bottomLimit)
            {
                fade = Math.Clamp((height - p.Y) / Math.Max(1.0, height - bottomLimit), 0.0, 1.0);
            }
            else if (p.Y < topLimit)
            {
                fade = Math.Clamp(p.Y / Math.Max(1.0, topLimit), 0.0, 1.0);
            }
            else
            {
                fade = 1.0;
            }

            int alpha = Math.Clamp((int)(p.Opacity * fade * 255.0), 0, 255);
            if (alpha == 0) continue;

            // Деликатное внешнее свечение + чёткое изумрудное ядро #00C878
            int haloAlpha = Math.Clamp((int)(alpha * 0.16), 0, 255);
            if (haloAlpha > 0)
            {
                dc.DrawEllipse(CachedBrushes[haloAlpha], null, new Point(p.X, p.Y), p.Size * 1.9, p.Size * 1.9);
            }

            dc.DrawEllipse(CachedBrushes[alpha], null, new Point(p.X, p.Y), p.Size, p.Size);
        }
    }
}
