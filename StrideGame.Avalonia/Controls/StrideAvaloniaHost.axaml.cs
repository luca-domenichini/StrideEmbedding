using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Stride.Games;
using StrideGame.Avalonia.Input;
using StrideGame.Hosting;
using StrideGame.Interop;
using StrideGame.Scene;
using WinFormsControl = System.Windows.Forms.Control;

namespace StrideGame.Avalonia.Controls;

/// <summary>
/// Pure Avalonia control hosting a Stride 3D scene via <see cref="CompositionDrawingSurface"/> and
/// <see cref="ICompositionGpuInterop"/> with DXGI KeyedMutex synchronization (zero child HWND, zero airspace issues).
/// Supports both <see cref="RenderThreadMode.Background"/> (<see cref="GameContextHeadless"/> on a dedicated thread)
/// and <see cref="RenderThreadMode.Ui"/> (hidden <see cref="GameContextWinforms"/> ticked on <see cref="TopLevel.RequestAnimationFrame"/>).
/// </summary>
public partial class StrideAvaloniaHost : UserControl, IDisposable
{
    private readonly DispatcherTimer _resizeDebounce;
    private readonly Dictionary<nint, ICompositionImportedGpuImage> _importedImages = [];

    private TopLevel? _topLevel;
    private Compositor? _compositor;
    private ICompositionGpuInterop? _gpuInterop;
    private CompositionDrawingSurface? _drawingSurface;
    private CompositionSurfaceVisual? _surfaceVisual;
    private CompositionGpuImportedImageSynchronizationCapabilities _syncCaps;
    private string _handleType = KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle;

    private AvaloniaInputSource? _inputSource;
    private DemoStrideGame? _game;
    private D3DImageGraphicsPresenter? _presenter;
    private Thread? _strideThread;
    private WinFormsControl? _hiddenWinFormsControl;
    private GameContextWinforms? _uiThreadContext;

    private int _importedGeneration = -1;
    private bool _updateInFlight;
    private bool _presentQueued;
    private bool _animationLoopActive;

    private bool _initializing;
    private bool _started;
    private int _endDrawCalls;
    private int _interopNullSkips;
    private int _inFlightSkips;
    private double _maxPresentMs;
    private double _avgPresentMs;

    private bool _disposed;
    private bool _userPaused;
    private bool _isLoaded;
    private int _lastRequestedWidth;
    private int _lastRequestedHeight;
    private RenderThreadMode _threadMode = RenderThreadMode.Ui;
    private string _interopDiagnostic = string.Empty;

    public StrideAvaloniaHost()
    {
        InitializeComponent();

        _resizeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _resizeDebounce.Tick += (_, _) =>
        {
            _resizeDebounce.Stop();
            PushCurrentPixelSizeToGame();
        };

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        PointerEntered += OnPointerEnteredViewport;
        PointerMoved += OnPointerMovedViewport;
        PointerExited += OnPointerExitedViewport;
    }

    public string DiagnosticSummary =>
        $"endDraw={_endDrawCalls}, interopNull={_interopNullSkips}, inFlightSkips={_inFlightSkips}, avgPresent={_avgPresentMs:0.0}ms, maxPresent={_maxPresentMs:0.0}ms";

    public RenderThreadMode ThreadMode
    {
        get => _threadMode;
        set
        {
            if (_started || _initializing)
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

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_disposed)
            return;

        _isLoaded = true;
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
            _topLevel.ScalingChanged += OnScalingChanged;

        if (!_started && !_initializing)
        {
            _initializing = true;
            await InitializeGpuInteropAndStartAsync();
        }
        else if (_started)
        {
            EnsureSurfaceVisualAttached();
            UpdateEffectivePause();
            ScheduleResize();
            EnsureAnimationLoopRunning();
        }
    }

    private void OnUnloaded(object? sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _animationLoopActive = false;
        _game?.SetPointerInside(false);
        HoveredEntityChanged?.Invoke(null);

        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= OnScalingChanged;
            _topLevel = null;
        }

        UpdateEffectivePause();
    }

    private void OnPointerEnteredViewport(object? sender, PointerEventArgs e)
    {
        _game?.SetPointerInside(true);
    }

    private void OnPointerMovedViewport(object? sender, PointerEventArgs e)
    {
        _game?.SetPointerInside(true);
    }

    private void OnPointerExitedViewport(object? sender, PointerEventArgs e)
    {
        _game?.SetPointerInside(false);
        HoveredEntityChanged?.Invoke(null);
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (_started)
            ScheduleResize();
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_surfaceVisual is not null)
            _surfaceVisual.Size = new Vector(e.NewSize.Width, e.NewSize.Height);

        if (_started)
            ScheduleResize();
    }

    private async Task InitializeGpuInteropAndStartAsync()
    {
        try
        {
            CompositionVisual? elementVisual = ElementComposition.GetElementVisual(ViewportSurface);
            if (elementVisual is null)
            {
                StatusChanged?.Invoke("Avalonia CompositionVisual unavailable.");
                return;
            }

            _compositor = elementVisual.Compositor;
            _gpuInterop = await _compositor.TryGetCompositionGpuInterop();

            if (_disposed)
                return;

            if (_gpuInterop is null)
            {
                StatusChanged?.Invoke("Avalonia ICompositionGpuInterop unavailable (software renderer?).");
                return;
            }

            bool supportsNtHandle = _gpuInterop.SupportedImageHandleTypes.Contains(
                KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle);
            bool supportsGlobalShared = _gpuInterop.SupportedImageHandleTypes.Contains(
                KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle);

            _handleType = supportsNtHandle
                ? KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle
                : KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;

            _syncCaps = (supportsNtHandle || supportsGlobalShared)
                ? _gpuInterop.GetSynchronizationCapabilities(_handleType)
                : default;

            string luidHex = _gpuInterop.DeviceLuid is { Length: 8 } luidBytes
                ? BitConverter.ToInt64(luidBytes, 0).ToString("X")
                : "n/a";

            _interopDiagnostic =
                $"avaloniaLUID={luidHex}, handleType={_handleType}, handles=[{string.Join(",", _gpuInterop.SupportedImageHandleTypes)}], sync={_syncCaps}";

            if (!supportsNtHandle && !supportsGlobalShared)
            {
                StatusChanged?.Invoke($"Avalonia GPU interop does not support D3D11 shared handles ({_interopDiagnostic}).");
                return;
            }

            _drawingSurface = _compositor.CreateDrawingSurface();
            _surfaceVisual = _compositor.CreateSurfaceVisual();
            _surfaceVisual.Surface = _drawingSurface;
            _surfaceVisual.Size = new Vector(
                Math.Max(1.0, ViewportSurface.Bounds.Width),
                Math.Max(1.0, ViewportSurface.Bounds.Height));
            ElementComposition.SetElementChildVisual(ViewportSurface, _surfaceVisual);

            StartStride();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Avalonia GPU interop initialization error: {ex}");
        }
        finally
        {
            _initializing = false;
        }
    }

    private void EnsureSurfaceVisualAttached()
    {
        if (_surfaceVisual is null)
            return;

        _surfaceVisual.Size = new Vector(
            Math.Max(1.0, ViewportSurface.Bounds.Width),
            Math.Max(1.0, ViewportSurface.Bounds.Height));

        if (ElementComposition.GetElementChildVisual(ViewportSurface) != _surfaceVisual)
            ElementComposition.SetElementChildVisual(ViewportSurface, _surfaceVisual);
    }

    private void StartStride()
    {
        _started = true;

        (int pixelW, int pixelH) = GetCurrentPixelSize();
        _lastRequestedWidth = pixelW;
        _lastRequestedHeight = pixelH;

        bool useKeyedMutex = (_syncCaps & CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex) != 0;

        _inputSource = new AvaloniaInputSource(this);
        _game = new DemoStrideGame(_inputSource, pixelW, pixelH, useKeyedMutex: useKeyedMutex);
        _game.PresenterReady += OnPresenterReady;
        _game.FramePresented += OnFramePresented;
        _game.StatsUpdated += stats => Dispatcher.UIThread.Post(() => StatsUpdated?.Invoke(stats));
        _game.HoveredEntityChanged += entity => Dispatcher.UIThread.Post(() => HoveredEntityChanged?.Invoke(entity));
        _game.RightClickRequested += hit => Dispatcher.UIThread.Post(() => RightClickRequested?.Invoke(hit));

        if (_threadMode == RenderThreadMode.Background)
        {
            StatusChanged?.Invoke("Starting Stride on Background thread (GameContextHeadless)...");
            EnsureAnimationLoopRunning();

            _strideThread = new Thread(RunBackgroundThread)
            {
                IsBackground = true,
                Name = "Stride-Avalonia-Thread",
            };
            _strideThread.SetApartmentState(ApartmentState.STA);
            _strideThread.Start();
        }
        else
        {
            StatusChanged?.Invoke("Starting Stride on Avalonia UI thread (TopLevel.RequestAnimationFrame)...");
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
            Dispatcher.UIThread.Post(() => StatusChanged?.Invoke($"Stride background error: {ex}"));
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
            _ = hiddenForm.Handle;

            _uiThreadContext = new GameContextWinforms(_hiddenWinFormsControl, pixelW, pixelH, isUserManagingRun: true);

            _game!.Run(_uiThreadContext);
            EnsureAnimationLoopRunning();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Stride UI-thread startup error: {ex}");
        }
    }

    private void EnsureAnimationLoopRunning()
    {
        if (_disposed || !_isLoaded || _animationLoopActive || _topLevel is null)
            return;

        _animationLoopActive = true;
        _topLevel.RequestAnimationFrame(OnAnimationFrame);
    }

    private void OnAnimationFrame(TimeSpan time)
    {
        if (_disposed || !_isLoaded || _topLevel is null)
        {
            _animationLoopActive = false;
            return;
        }

        if (_threadMode == RenderThreadMode.Ui)
        {
            if (!_userPaused && _uiThreadContext?.RunCallback is not null && _game?.IsExiting != true)
            {
                try
                {
                    _uiThreadContext.RunCallback();
                }
                catch (Exception ex)
                {
                    _animationLoopActive = false;
                    StatusChanged?.Invoke($"Stride UI-thread tick error: {ex.Message}");
                    return;
                }
            }
        }
        else
        {
            PresentLatestFrameOnUiThread();
        }

        if (!_disposed && _isLoaded && _topLevel is not null)
            _topLevel.RequestAnimationFrame(OnAnimationFrame);
        else
            _animationLoopActive = false;
    }

    private void OnPresenterReady(D3DImageGraphicsPresenter presenter, long adapterLuid, string adapterName)
    {
        _presenter = presenter;

        void ReportReady()
        {
            if (_disposed)
                return;

            StatusChanged?.Invoke(
                $"Running ({_threadMode} thread) on {adapterName} (strideLUID={adapterLuid:X}) | {_interopDiagnostic}");
        }

        if (Dispatcher.UIThread.CheckAccess())
            ReportReady();
        else
            Dispatcher.UIThread.Post(ReportReady);
    }

    private void OnFramePresented(SharedFrameInfo frame)
    {
        Interlocked.Increment(ref _endDrawCalls);
        if (_disposed)
            return;

        if (_threadMode == RenderThreadMode.Ui && Dispatcher.UIThread.CheckAccess())
        {
            PresentLatestFrameOnUiThread();
        }
    }

    private async void PresentLatestFrameOnUiThread()
    {
        if (_disposed || _gpuInterop is null || _drawingSurface is null || _presenter is null)
        {
            if (_presenter is not null)
                _interopNullSkips++;
            return;
        }

        if (_updateInFlight)
        {
            _inFlightSkips++;
            _presentQueued = true;
            return;
        }

        _presentQueued = false;

        if (_gpuInterop.IsLost)
        {
            StatusChanged?.Invoke("Avalonia GPU interop device lost — attempting recovery...");
            await RecoverGpuInteropAsync();
            return;
        }

        SharedFrameInfo frame;
        bool claimedKeyedMutex = false;

        if (_presenter.UseKeyedMutex)
        {
            if (!_presenter.TryClaimLatestFrame(out frame))
                return;
            claimedKeyedMutex = true;
        }
        else
        {
            frame = _presenter.LatestFrame;
        }

        if (frame.SharedHandle == 0)
        {
            if (claimedKeyedMutex)
                _presenter.ReleaseClaimedFrame(frame);
            return;
        }

        _updateInFlight = true;
        bool mutexConsumed = false;
        Stopwatch sw = Stopwatch.StartNew();

        try
        {
            if (frame.Generation != _importedGeneration)
            {
                await DisposeImportedImagesAsync();
                _importedGeneration = frame.Generation;
            }

            if (_disposed || _gpuInterop is null || _gpuInterop.IsLost)
                return;

            if (!_importedImages.TryGetValue(frame.SharedHandle, out ICompositionImportedGpuImage? importedImage) ||
                importedImage.IsLost)
            {
                if (importedImage is not null)
                {
                    _importedImages.Remove(frame.SharedHandle);
                    try { await importedImage.DisposeAsync(); } catch { }
                }

                PlatformHandle handle = new(frame.SharedHandle, _handleType);

                PlatformGraphicsExternalImageProperties props = new()
                {
                    Width = frame.Width,
                    Height = frame.Height,
                    Format = PlatformGraphicsExternalImageFormat.B8G8R8A8UNorm,
                    TopLeftOrigin = true,
                };

                importedImage = _gpuInterop.ImportImage(handle, props);
                _importedImages[frame.SharedHandle] = importedImage;
                await importedImage.ImportCompleted;
            }

            if (_disposed || _drawingSurface is null)
                return;

            if (claimedKeyedMutex)
            {
                await _drawingSurface.UpdateWithKeyedMutexAsync(importedImage, acquireIndex: 1, releaseIndex: 0);
                mutexConsumed = true;
            }
            else
            {
                await _drawingSurface.UpdateAsync(importedImage);
            }

            sw.Stop();
            double presentMs = sw.Elapsed.TotalMilliseconds;
            _maxPresentMs = Math.Max(_maxPresentMs, presentMs);
            _avgPresentMs = _avgPresentMs == 0 ? presentMs : (_avgPresentMs * 0.9) + (presentMs * 0.1);

            if (!_disposed)
                FrameDisplayed?.Invoke();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                StatusChanged?.Invoke($"Avalonia GPU present warning: {ex.Message}");

            if (_importedImages.Remove(frame.SharedHandle, out ICompositionImportedGpuImage? broken))
            {
                try { await broken.DisposeAsync(); } catch { }
            }
        }
        finally
        {
            if (claimedKeyedMutex)
                _presenter?.ReleaseClaimedFrame(frame, consumed: mutexConsumed);

            _updateInFlight = false;

            if (_presentQueued && !_disposed && _isLoaded)
            {
                _presentQueued = false;
                PresentLatestFrameOnUiThread();
            }
        }
    }

    private async Task DisposeImportedImagesAsync()
    {
        if (_importedImages.Count == 0)
            return;

        List<ICompositionImportedGpuImage> oldImages = [.. _importedImages.Values];
        _importedImages.Clear();

        foreach (ICompositionImportedGpuImage img in oldImages)
        {
            try { await img.DisposeAsync(); } catch { }
        }
    }

    private async Task RecoverGpuInteropAsync()
    {
        if (_disposed || _compositor is null)
            return;

        try
        {
            await DisposeImportedImagesAsync();
            _importedGeneration = -1;
            _gpuInterop = await _compositor.TryGetCompositionGpuInterop();

            if (_gpuInterop is not null && !_gpuInterop.IsLost)
                StatusChanged?.Invoke("Avalonia GPU interop recovered.");
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Avalonia GPU interop recovery failed: {ex.Message}");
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
        double scaling = _topLevel?.RenderScaling ?? 1.0;
        double dipW = Bounds.Width > 0 ? Bounds.Width : 800;
        double dipH = Bounds.Height > 0 ? Bounds.Height : 600;
        return (Math.Max(1, (int)Math.Round(dipW * scaling)),
                Math.Max(1, (int)Math.Round(dipH * scaling)));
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
        _animationLoopActive = false;
        _resizeDebounce.Stop();

        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= OnScalingChanged;
            _topLevel = null;
        }

        ElementComposition.SetElementChildVisual(ViewportSurface, null);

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

        foreach (ICompositionImportedGpuImage img in _importedImages.Values)
        {
            try { _ = img.DisposeAsync(); } catch { }
        }
        _importedImages.Clear();

        _drawingSurface?.Dispose();
        _drawingSurface = null;
        _surfaceVisual = null;
        _gpuInterop = null;
        _presenter = null;

        _hiddenWinFormsControl?.Dispose();
        _hiddenWinFormsControl = null;
    }
}
