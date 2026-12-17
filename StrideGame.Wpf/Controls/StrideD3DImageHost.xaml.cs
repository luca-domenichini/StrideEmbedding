using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Stride.Games;
using StrideGame.Hosting;
using StrideGame.Wpf.Input;
using StrideGame.Interop;
using StrideGame.Wpf.Interop;
using StrideGame.Scene;
using WinFormsControl = System.Windows.Forms.Control;

namespace StrideGame.Wpf.Controls;

/// <summary>
/// Pure WPF control hosting a Stride 3D scene via <see cref="D3DImage"/> (zero child HWND, zero airspace issues).
/// Supports both <see cref="RenderThreadMode.Background"/> (<see cref="GameContextHeadless"/> on a dedicated thread)
/// and <see cref="RenderThreadMode.Ui"/> (hidden <see cref="GameContextWinforms"/> ticked on <see cref="CompositionTarget.Rendering"/>).
/// </summary>
public partial class StrideD3DImageHost : System.Windows.Controls.UserControl, IDisposable
{
    private readonly D3DImage _d3dImage = new();
    private readonly DispatcherTimer _resizeDebounce;

    private D3D9ExSurfaceBridge? _surfaceBridge;
    private WpfInputSource? _inputSource;
    private DemoStrideGame? _game;
    private Thread? _strideThread;
    private WinFormsControl? _hiddenWinFormsControl;
    private GameContextWinforms? _uiThreadContext;

    private nint _boundSurfacePtr;
    private int _boundGeneration = -1;
    private volatile bool _hasNewBackgroundFrame;
    private SharedFrameInfo _pendingFrame;
    private readonly object _frameLock = new();

    private bool _started;
    private int _endDrawCalls;
    private int _bridgeNullSkips;
    private double _maxLockMs;
    private double _avgLockMs;

    public string DiagnosticSummary => $"endDraw={_endDrawCalls}, bridgeNull={_bridgeNullSkips}, avgLock={_avgLockMs:0.0}ms, maxLock={_maxLockMs:0.0}ms";
    private bool _disposed;
    private bool _userPaused;
    private bool _isLoaded;
    private int _lastRequestedWidth;
    private int _lastRequestedHeight;
    private RenderThreadMode _threadMode = RenderThreadMode.Ui;

    public StrideD3DImageHost()
    {
        InitializeComponent();

        ViewportImage.Source = _d3dImage;
        _d3dImage.IsFrontBufferAvailableChanged += OnFrontBufferAvailableChanged;

        _resizeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _resizeDebounce.Tick += (_, _) =>
        {
            _resizeDebounce.Stop();
            PushCurrentPixelSizeToGame();
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        MouseEnter += OnMouseEnterViewport;
        MouseMove += OnMouseMoveViewport;
        MouseLeave += OnMouseLeaveViewport;
    }

    public RenderThreadMode ThreadMode
    {
        get => _threadMode;
        set
        {
            if (_started)
                throw new InvalidOperationException("ThreadMode must be set before the control loads.");
            _threadMode = value;
        }
    }

    public bool IsPaused
    {
        get => _userPaused;
        set
        {
            _userPaused = value;
            UpdateEffectivePause();
        }
    }

    public bool AnimateScene
    {
        get => _game?.AnimateScene ?? true;
        set
        {
            if (_game is not null)
                _game.AnimateScene = value;
        }
    }

    public event Action<SceneStats>? StatsUpdated;
    public event Action<EntityInfo?>? HoveredEntityChanged;
    public event Action<string?>? RightClickRequested;
    public event Action<string>? StatusChanged;
    public event Action? FrameDisplayed;

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleResize();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;

        if (!_started)
        {
            StartStride();
        }
        else
        {
            UpdateEffectivePause();
            ScheduleResize();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _game?.SetPointerInside(false);
        HoveredEntityChanged?.Invoke(null);
        UpdateEffectivePause();
    }

    private void OnMouseEnterViewport(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _game?.SetPointerInside(true);
    }

    private void OnMouseMoveViewport(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _game?.SetPointerInside(true);
    }

    private void OnMouseLeaveViewport(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _game?.SetPointerInside(false);
        HoveredEntityChanged?.Invoke(null);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_started)
            ScheduleResize();
    }

    private void StartStride()
    {
        _started = true;

        (int pixelW, int pixelH) = GetCurrentPixelSize();
        _lastRequestedWidth = pixelW;
        _lastRequestedHeight = pixelH;

        _inputSource = new WpfInputSource(this);
        _game = new DemoStrideGame(_inputSource, pixelW, pixelH);
        _game.PresenterReady += OnPresenterReady;
        _game.FramePresented += OnFramePresented;
        _game.StatsUpdated += stats => Dispatcher.InvokeAsync(() => StatsUpdated?.Invoke(stats));
        _game.HoveredEntityChanged += entity => Dispatcher.InvokeAsync(() => HoveredEntityChanged?.Invoke(entity));
        _game.RightClickRequested += hit => Dispatcher.InvokeAsync(() => RightClickRequested?.Invoke(hit));

        if (_threadMode == RenderThreadMode.Background)
        {
            StatusChanged?.Invoke("Starting Stride on Background thread (GameContextHeadless)...");
            CompositionTarget.Rendering += OnBackgroundCompositionRendering;
            _strideThread = new Thread(RunBackgroundThread)
            {
                IsBackground = true,
                Name = "Stride-D3DImage-Thread",
            };
            _strideThread.SetApartmentState(ApartmentState.STA);
            _strideThread.Start();
        }
        else
        {
            StatusChanged?.Invoke("Starting Stride on WPF UI thread (CompositionTarget.Rendering)...");
            StartOnUiThread(pixelW, pixelH);
        }
    }

    private void RunBackgroundThread()
    {
        try
        {
            GameContextHeadless context = new(_lastRequestedWidth, _lastRequestedHeight);
            _game!.Run(context);
        }
        catch (Exception ex)
        {
            Dispatcher.InvokeAsync(() => StatusChanged?.Invoke($"Stride background error: {ex}"));
        }
    }

    private void StartOnUiThread(int pixelW, int pixelH)
    {
        try
        {
            // Unshown, unparented WinForms GameForm used only to access isUserManagingRun=true.
            // PointerWinforms expects a Form (FindForm() != null). Its initial SwapChainGraphicsPresenter
            // is immediately replaced by D3DImageGraphicsPresenter on DeviceCreated.
            GameForm hiddenForm = new()
            {
                Visible = false,
                ShowInTaskbar = false,
                Opacity = 0,
                Width = pixelW,
                Height = pixelH,
            };
            _hiddenWinFormsControl = hiddenForm;
            _ = hiddenForm.Handle; // ensure HWND exists for initial device creation

            _uiThreadContext = new GameContextWinforms(_hiddenWinFormsControl, pixelW, pixelH, isUserManagingRun: true);

            _game!.Run(_uiThreadContext);
            CompositionTarget.Rendering += OnUiCompositionRendering;
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Stride UI-thread startup error: {ex}");
        }
    }

    private void OnUiCompositionRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_isLoaded || _userPaused || _uiThreadContext?.RunCallback is null || _game?.IsExiting == true)
            return;

        try
        {
            _uiThreadContext.RunCallback();
        }
        catch (Exception ex)
        {
            CompositionTarget.Rendering -= OnUiCompositionRendering;
            StatusChanged?.Invoke($"Stride UI-thread tick error: {ex.Message}");
        }
    }

    private void OnPresenterReady(D3DImageGraphicsPresenter presenter, long adapterLuid, string adapterName)
    {
        void InitializeBridge()
        {
            if (_disposed)
                return;

            _surfaceBridge?.Dispose();
            _surfaceBridge = new D3D9ExSurfaceBridge(adapterLuid);

            StatusChanged?.Invoke($"Running ({_threadMode} thread) on {adapterName} | {_surfaceBridge.AdapterDiagnostic} | WPF Tier={RenderCapability.Tier >> 16}");
        }

        if (Dispatcher.CheckAccess())
            InitializeBridge();
        else
            Dispatcher.Invoke(InitializeBridge);
    }

    private void OnBackgroundCompositionRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_isLoaded || !_hasNewBackgroundFrame)
            return;

        SharedFrameInfo frame;
        lock (_frameLock)
        {
            frame = _pendingFrame;
            _hasNewBackgroundFrame = false;
        }

        PresentFrameOnUiThread(frame);
    }

    private void OnFramePresented(SharedFrameInfo frame)
    {
        Interlocked.Increment(ref _endDrawCalls);
        if (_disposed)
            return;

        if (_threadMode == RenderThreadMode.Ui && Dispatcher.CheckAccess())
        {
            PresentFrameOnUiThread(frame);
            return;
        }

        lock (_frameLock)
        {
            _pendingFrame = frame;
            _hasNewBackgroundFrame = true;
        }
    }

    private void PresentFrameOnUiThread(SharedFrameInfo frame)
    {
        if (_disposed || _surfaceBridge is null || frame.SharedHandle == 0)
        {
            _bridgeNullSkips++;
            return;
        }

        if (!_d3dImage.IsFrontBufferAvailable)
            return;

        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        // Note: Use Lock() instead of TryLock(shortTimeout). In WPF's D3DImage.LockImpl, a timed-out
        // TryLock leaks _lockCount++ without matching Unlock(), permanently wedging the D3DImage.
        _d3dImage.Lock();
        sw.Stop();
        double lockMs = sw.Elapsed.TotalMilliseconds;
        _maxLockMs = Math.Max(_maxLockMs, lockMs);
        _avgLockMs = _avgLockMs == 0 ? lockMs : (_avgLockMs * 0.9) + (lockMs * 0.1);
        try
        {
            if (!_surfaceBridge.IsDeviceHealthy())
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
                _boundSurfacePtr = 0;
                _surfaceBridge.ResetDevice();
            }

            if (frame.Generation != _boundGeneration)
            {
                // Detach old surface from D3DImage BEFORE releasing its COM reference inside the bridge.
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
                _boundSurfacePtr = 0;
                _boundGeneration = frame.Generation;
            }

            nint surfacePtr = _surfaceBridge.GetOrOpenSurface(frame.SharedHandle, frame.Width, frame.Height, frame.Generation);
            if (surfacePtr == 0)
                return;

            if (surfacePtr != _boundSurfacePtr)
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surfacePtr, enableSoftwareFallback: true);
                _boundSurfacePtr = surfacePtr;
            }

            int dirtyW = Math.Min(frame.Width, _d3dImage.PixelWidth);
            int dirtyH = Math.Min(frame.Height, _d3dImage.PixelHeight);
            if (dirtyW > 0 && dirtyH > 0)
            {
                _d3dImage.AddDirtyRect(new Int32Rect(0, 0, dirtyW, dirtyH));
                FrameDisplayed?.Invoke();
            }
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"D3DImage present warning: {ex.Message}");
            _boundSurfacePtr = 0;
        }
        finally
        {
            _d3dImage.Unlock();
        }
    }

    private void OnFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_disposed)
            return;

        bool available = (bool)e.NewValue;
        if (!available)
        {
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
                _boundSurfacePtr = 0;
                _surfaceBridge?.ReleaseCachedSurfaces();
            }
            finally
            {
                _d3dImage.Unlock();
            }

            StatusChanged?.Invoke("Front buffer lost (lock screen / display change) — waiting for recovery...");
        }
        else
        {
            try
            {
                _surfaceBridge?.ResetDevice();
                StatusChanged?.Invoke("Front buffer recovered.");
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Front buffer recovery failed: {ex.Message}");
            }
        }
    }

    private void ScheduleResize()
    {
        _resizeDebounce.Stop();
        _resizeDebounce.Start();
    }

    private void PushCurrentPixelSizeToGame()
    {
        if (_disposed || _game is null || !_isLoaded)
            return;

        (int pixelW, int pixelH) = GetCurrentPixelSize();
        if (pixelW == _lastRequestedWidth && pixelH == _lastRequestedHeight)
            return;

        _lastRequestedWidth = pixelW;
        _lastRequestedHeight = pixelH;
        _game.RequestResize(pixelW, pixelH);
    }

    private (int Width, int Height) GetCurrentPixelSize()
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double dipW = ActualWidth > 0 ? ActualWidth : 800;
        double dipH = ActualHeight > 0 ? ActualHeight : 600;
        return (Math.Max(1, (int)Math.Round(dipW * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Round(dipH * dpi.DpiScaleY)));
    }

    private void UpdateEffectivePause()
    {
        if (_game is not null)
            _game.IsPaused = _userPaused || !_isLoaded;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _resizeDebounce.Stop();
        CompositionTarget.Rendering -= OnBackgroundCompositionRendering;
        CompositionTarget.Rendering -= OnUiCompositionRendering;
        _d3dImage.IsFrontBufferAvailableChanged -= OnFrontBufferAvailableChanged;

        _d3dImage.Lock();
        try
        {
            _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
            _boundSurfacePtr = 0;
        }
        finally
        {
            _d3dImage.Unlock();
        }

        if (_game is not null)
        {
            _game.IsPaused = false;
            _game.Exit();

            if (_threadMode == RenderThreadMode.Ui)
            {
                try { _uiThreadContext?.RunCallback?.Invoke(); } catch { }
                try { _uiThreadContext?.ExitCallback?.Invoke(); } catch { }
                _game.Dispose();
            }
            else
            {
                _strideThread?.Join(TimeSpan.FromSeconds(3));
                _game.Dispose();
            }

            _game = null;
        }

        _surfaceBridge?.Dispose();
        _surfaceBridge = null;

        _hiddenWinFormsControl?.Dispose();
        _hiddenWinFormsControl = null;
    }
}
