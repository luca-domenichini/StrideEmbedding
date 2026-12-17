using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using StrideGame.Hosting;
using StrideGame.Scene;

namespace StrideGame.Avalonia;

public partial class MainWindow : Window
{
    private readonly RenderThreadMode _threadMode;
    private string? _lastSelectedEntity;
    private EntityInfo? _hoveredEntity;
    private Point _lastViewportPointer;
    private bool _hasViewportPointer;
    private bool _isContextMenuOpen;
    private SceneStats _lastStats;
    private int _presentedFrames;
    private bool _isDraggingDialog;
    private Point _dialogDragStartPointer;
    private double _dialogDragStartLeft;
    private double _dialogDragStartTop;

    public MainWindow()
        : this(LaunchOptions.ThreadMode)
    {
    }

    public MainWindow(RenderThreadMode threadMode)
    {
        _threadMode = threadMode;
        InitializeComponent();

        Title = $"Stride Avalonia PoC — ThreadMode: {threadMode}";
        ModeBadgeText.Text = $"Thread: {threadMode}";

        StrideHost.ThreadMode = threadMode;
        StrideHost.StatsUpdated += OnStatsUpdated;
        StrideHost.HoveredEntityChanged += OnHoveredEntityChanged;
        StrideHost.RightClickRequested += OnRightClickRequested;
        StrideHost.PointerMoved += OnViewportPointerMoved;
        StrideHost.PointerExited += OnViewportPointerExited;
        StrideHost.StatusChanged += status =>
        {
            StatusText.Text = status;
            AppendLog($"STATUS: {status}");
        };
        StrideHost.FrameDisplayed += () => _presentedFrames++;

        AddHandler(KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);

        Closed += (_, _) =>
        {
            AppendLog($"CLOSING: presentedFrames={_presentedFrames}, strideFrames={_lastStats.FrameCount}, fps={_lastStats.Fps:0.0}, bb={_lastStats.BackBufferWidth}x{_lastStats.BackBufferHeight}, {StrideHost.DiagnosticSummary}");
            StrideHost.Dispose();
            AppendLog("DISPOSED CLEANLY");
        };

        if (LaunchOptions.SmokeSeconds is int smokeSeconds and > 0)
        {
            DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(smokeSeconds) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Close();
            };
            timer.Start();
        }
    }

    private static void AppendLog(string line)
    {
        if (string.IsNullOrEmpty(LaunchOptions.LogFilePath))
            return;

        try
        {
            File.AppendAllText(LaunchOptions.LogFilePath, $"[{DateTime.Now:HH:mm:ss.fff}] {line}{Environment.NewLine}");
        }
        catch { }
    }

    private void OnStatsUpdated(SceneStats stats)
    {
        _lastStats = stats;
        _lastSelectedEntity = stats.SelectedEntity;

        FpsText.Text = $"FPS: {stats.Fps:0.0}  (frames: {stats.FrameCount})";
        ResolutionText.Text = $"BackBuffer: {stats.BackBufferWidth}×{stats.BackBufferHeight}  |  {stats.AdapterName}";
        SelectionText.Text = $"Hover: {stats.HoveredEntity ?? "(none)"}  |  Selected: {stats.SelectedEntity ?? "(none)"}";
        CameraText.Text = $"Camera: ({stats.CameraPosition.X:0.0}, {stats.CameraPosition.Y:0.0}, {stats.CameraPosition.Z:0.0})";
    }

    private void OnRightClickRequested(string? hitEntity)
    {
        if (DialogOverlayLayer.IsVisible)
            return;

        string target = hitEntity ?? _lastSelectedEntity ?? "OBJ-01";

        MenuItem editItem = new() { Header = $"Inspect Entity ({target})..." };
        editItem.Click += (_, _) => OpenModalDialog(target);

        MenuItem toggleSpin = new() { Header = "Toggle Live Cube Spin" };
        toggleSpin.Click += (_, _) => StrideHost.AnimateScene = !StrideHost.AnimateScene;

        ContextMenu menu = new()
        {
            Items = { editItem, toggleSpin },
            Placement = PlacementMode.Pointer,
        };

        _isContextMenuOpen = true;
        UpdateTooltipVisual();
        menu.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            UpdateTooltipVisual();
        };
        menu.Open(StrideHost);
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        _lastViewportPointer = e.GetPosition(TooltipOverlayCanvas);
        _hasViewportPointer = true;

        if (EntityTooltipCard.IsVisible)
            PositionTooltip();
        else if (_hoveredEntity is not null)
            UpdateTooltipVisual();
    }

    private void OnViewportPointerExited(object? sender, PointerEventArgs e)
    {
        _hasViewportPointer = false;
        EntityTooltipCard.IsVisible = false;
    }

    private void OnHoveredEntityChanged(EntityInfo? entity)
    {
        _hoveredEntity = entity;
        UpdateTooltipVisual();
    }

    private void UpdateTooltipVisual()
    {
        if (_hoveredEntity is not { } entity ||
            !_hasViewportPointer ||
            DialogOverlayLayer.IsVisible ||
            _isContextMenuOpen ||
            StrideHost.IsPaused)
        {
            EntityTooltipCard.IsVisible = false;
            return;
        }

        TooltipIdText.Text = entity.Id;
        TooltipStatusText.Text = entity.Status;
        TooltipSelectedBadge.IsVisible = entity.IsSelected;
        TooltipKindText.Text = entity.Kind;
        TooltipDescriptionText.Text = entity.Description;
        TooltipLevelValueText.Text = $"Lv {entity.Level} · {entity.Value:0.0}";
        TooltipDimensionsText.Text = $"{entity.Size.X:0.00} × {entity.Size.Y:0.00} × {entity.Size.Z:0.00}";
        TooltipCoordsText.Text = $"({entity.WorldPosition.X:0.0}, {entity.WorldPosition.Y:0.0}, {entity.WorldPosition.Z:0.0})";

        if (Color.TryParse(entity.AccentColorHex, out Color accent))
            TooltipAccentDot.Fill = new SolidColorBrush(accent);

        EntityTooltipCard.IsVisible = true;
        EntityTooltipCard.Measure(Size.Infinity);
        PositionTooltip();
    }

    private void PositionTooltip()
    {
        double canvasW = TooltipOverlayCanvas.Bounds.Width;
        double canvasH = TooltipOverlayCanvas.Bounds.Height;
        if (canvasW <= 0 || canvasH <= 0)
            return;

        double tipW = EntityTooltipCard.DesiredSize.Width > 0 ? EntityTooltipCard.DesiredSize.Width : EntityTooltipCard.Bounds.Width;
        double tipH = EntityTooltipCard.DesiredSize.Height > 0 ? EntityTooltipCard.DesiredSize.Height : EntityTooltipCard.Bounds.Height;

        const double cursorOffsetX = 16;
        const double cursorOffsetY = 18;
        const double margin = 10;

        double left = _lastViewportPointer.X + cursorOffsetX;
        double top = _lastViewportPointer.Y + cursorOffsetY;

        if (left + tipW + margin > canvasW)
            left = _lastViewportPointer.X - tipW - 14;
        if (top + tipH + margin > canvasH)
            top = _lastViewportPointer.Y - tipH - 14;

        left = Math.Clamp(left, margin, Math.Max(margin, canvasW - tipW - margin));
        top = Math.Clamp(top, margin, Math.Max(margin, canvasH - tipH - margin));

        Canvas.SetLeft(EntityTooltipCard, left);
        Canvas.SetTop(EntityTooltipCard, top);
    }

    private void OnOpenModalDialogClick(object? sender, RoutedEventArgs e)
    {
        OpenModalDialog(_lastSelectedEntity ?? "HERO");
    }

    private void OpenModalDialog(string entityName)
    {
        DialogTitleText.Text = $"Inspect Entity — {entityName} ({_threadMode} thread)";
        EntityIdTextBox.Text = entityName;

        // Center card inside current viewport
        double left = Math.Max(20, (Bounds.Width - DialogCard.Width) / 2.0);
        double top = Math.Max(20, (Bounds.Height - DialogCard.Height - 60) / 2.0);
        Canvas.SetLeft(DialogCard, left);
        Canvas.SetTop(DialogCard, top);

        DialogOverlayLayer.IsVisible = true;
        UpdateTooltipVisual();
        EntityIdTextBox.Focus();
        EntityIdTextBox.SelectAll();
    }

    private void OnSaveDialogClick(object? sender, RoutedEventArgs e)
    {
        StatusText.Text = $"Saved '{EntityIdTextBox.Text}' at {DateTime.Now:HH:mm:ss}";
        CloseModalDialog();
    }

    private void OnCloseDialogClick(object? sender, RoutedEventArgs e) => CloseModalDialog();

    private void CloseModalDialog()
    {
        DialogOverlayLayer.IsVisible = false;
        StrideHost.Focus();
    }

    private void OnTogglePauseClick(object? sender, RoutedEventArgs e)
    {
        StrideHost.IsPaused = !StrideHost.IsPaused;
        StatusText.Text = StrideHost.IsPaused ? "Paused by user" : $"Running ({_threadMode} thread)";
        UpdateTooltipVisual();
    }

    private void OnToggleAnimateClick(object? sender, RoutedEventArgs e)
    {
        StrideHost.AnimateScene = !StrideHost.AnimateScene;
    }

    private void OnDialogTitlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(DialogTitleBar).Properties.IsLeftButtonPressed)
            return;

        _isDraggingDialog = true;
        _dialogDragStartPointer = e.GetPosition(DialogCanvas);
        _dialogDragStartLeft = double.IsNaN(Canvas.GetLeft(DialogCard)) ? 0 : Canvas.GetLeft(DialogCard);
        _dialogDragStartTop = double.IsNaN(Canvas.GetTop(DialogCard)) ? 0 : Canvas.GetTop(DialogCard);
        e.Pointer.Capture(DialogTitleBar);
        e.Handled = true;
    }

    private void OnDialogTitlePointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDraggingDialog)
            return;

        Point current = e.GetPosition(DialogCanvas);
        double nextLeft = Math.Clamp(_dialogDragStartLeft + (current.X - _dialogDragStartPointer.X), 0, Math.Max(0, DialogCanvas.Bounds.Width - 80));
        double nextTop = Math.Clamp(_dialogDragStartTop + (current.Y - _dialogDragStartPointer.Y), 0, Math.Max(0, DialogCanvas.Bounds.Height - 40));
        Canvas.SetLeft(DialogCard, nextLeft);
        Canvas.SetTop(DialogCard, nextTop);
        e.Handled = true;
    }

    private void OnDialogTitlePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDraggingDialog)
            return;

        _isDraggingDialog = false;
        if (e.Pointer.Captured == DialogTitleBar)
            e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnDialogTitlePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _isDraggingDialog = false;
    }

    private void OnDialogResizeDragDelta(object? sender, VectorEventArgs e)
    {
        double currentLeft = double.IsNaN(Canvas.GetLeft(DialogCard)) ? 0 : Canvas.GetLeft(DialogCard);
        double currentTop = double.IsNaN(Canvas.GetTop(DialogCard)) ? 0 : Canvas.GetTop(DialogCard);
        double maxW = Math.Max(360, DialogCanvas.Bounds.Width - currentLeft);
        double maxH = Math.Max(240, DialogCanvas.Bounds.Height - currentTop);
        DialogCard.Width = Math.Clamp(DialogCard.Width + e.Vector.X, 360, maxW);
        DialogCard.Height = Math.Clamp(DialogCard.Height + e.Vector.Y, 240, maxH);
    }

    private void OnWindowPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DialogOverlayLayer.IsVisible)
        {
            CloseModalDialog();
            e.Handled = true;
        }
    }
}
