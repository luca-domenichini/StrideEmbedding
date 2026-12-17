using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StrideGame.Hosting;
using StrideGame.Scene;

namespace StrideGame.Wpf;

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

    public MainWindow(RenderThreadMode threadMode)
    {
        _threadMode = threadMode;
        InitializeComponent();

        Title = $"Stride D3DImage PoC — ThreadMode: {threadMode}";
        ModeBadgeText.Text = $"Thread: {threadMode}";

        StrideHost.ThreadMode = threadMode;
        StrideHost.StatsUpdated += OnStatsUpdated;
        StrideHost.HoveredEntityChanged += OnHoveredEntityChanged;
        StrideHost.RightClickRequested += OnRightClickRequested;
        StrideHost.MouseMove += OnViewportMouseMove;
        StrideHost.MouseLeave += OnViewportMouseLeave;
        StrideHost.StatusChanged += status =>
        {
            StatusText.Text = status;
            AppendLog($"STATUS: {status}");
        };
        StrideHost.FrameDisplayed += () => _presentedFrames++;

        PreviewKeyDown += OnWindowPreviewKeyDown;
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
        if (DialogOverlayLayer.Visibility == Visibility.Visible)
            return;

        string target = hitEntity ?? _lastSelectedEntity ?? "OBJ-01";

        ContextMenu menu = new();

        MenuItem editItem = new() { Header = $"Inspect Entity ({target})..." };
        editItem.Click += (_, _) => OpenModalDialog(target);
        menu.Items.Add(editItem);

        MenuItem toggleSpin = new() { Header = "Toggle Live Cube Spin" };
        toggleSpin.Click += (_, _) => StrideHost.AnimateScene = !StrideHost.AnimateScene;
        menu.Items.Add(toggleSpin);

        menu.PlacementTarget = StrideHost;
        _isContextMenuOpen = true;
        UpdateTooltipVisual();
        menu.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            UpdateTooltipVisual();
        };
        menu.IsOpen = true;
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        _lastViewportPointer = e.GetPosition(TooltipOverlayCanvas);
        _hasViewportPointer = true;

        if (EntityTooltipCard.Visibility == Visibility.Visible)
            PositionTooltip();
        else if (_hoveredEntity is not null)
            UpdateTooltipVisual();
    }

    private void OnViewportMouseLeave(object sender, MouseEventArgs e)
    {
        _hasViewportPointer = false;
        EntityTooltipCard.Visibility = Visibility.Collapsed;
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
            DialogOverlayLayer.Visibility == Visibility.Visible ||
            _isContextMenuOpen ||
            StrideHost.IsPaused)
        {
            EntityTooltipCard.Visibility = Visibility.Collapsed;
            return;
        }

        TooltipIdText.Text = entity.Id;
        TooltipStatusText.Text = entity.Status;
        TooltipSelectedBadge.Visibility = entity.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        TooltipKindText.Text = entity.Kind;
        TooltipDescriptionText.Text = entity.Description;
        TooltipLevelValueText.Text = $"Lv {entity.Level} · {entity.Value:0.0}";
        TooltipDimensionsText.Text = $"{entity.Size.X:0.00} × {entity.Size.Y:0.00} × {entity.Size.Z:0.00}";
        TooltipCoordsText.Text = $"({entity.WorldPosition.X:0.0}, {entity.WorldPosition.Y:0.0}, {entity.WorldPosition.Z:0.0})";

        try
        {
            Color accent = (Color)ColorConverter.ConvertFromString(entity.AccentColorHex);
            TooltipAccentDot.Fill = new SolidColorBrush(accent);
        }
        catch { }

        EntityTooltipCard.Visibility = Visibility.Visible;
        EntityTooltipCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        PositionTooltip();
    }

    private void PositionTooltip()
    {
        double canvasW = TooltipOverlayCanvas.ActualWidth;
        double canvasH = TooltipOverlayCanvas.ActualHeight;
        if (canvasW <= 0 || canvasH <= 0)
            return;

        double tipW = EntityTooltipCard.DesiredSize.Width > 0 ? EntityTooltipCard.DesiredSize.Width : EntityTooltipCard.ActualWidth;
        double tipH = EntityTooltipCard.DesiredSize.Height > 0 ? EntityTooltipCard.DesiredSize.Height : EntityTooltipCard.ActualHeight;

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

    private void OnOpenModalDialogClick(object sender, RoutedEventArgs e)
    {
        OpenModalDialog(_lastSelectedEntity ?? "HERO");
    }

    private void OpenModalDialog(string entityName)
    {
        DialogTitleText.Text = $"Inspect Entity — {entityName} ({_threadMode} thread)";
        EntityIdTextBox.Text = entityName;

        // Center card inside current viewport
        double left = Math.Max(20, (ActualWidth - DialogCard.Width) / 2.0);
        double top = Math.Max(20, (ActualHeight - DialogCard.Height - 60) / 2.0);
        Canvas.SetLeft(DialogCard, left);
        Canvas.SetTop(DialogCard, top);

        DialogOverlayLayer.Visibility = Visibility.Visible;
        UpdateTooltipVisual();
        EntityIdTextBox.Focus();
        EntityIdTextBox.SelectAll();
    }

    private void OnSaveDialogClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = $"Saved '{EntityIdTextBox.Text}' at {DateTime.Now:HH:mm:ss}";
        CloseModalDialog();
    }

    private void OnCloseDialogClick(object sender, RoutedEventArgs e) => CloseModalDialog();

    private void CloseModalDialog()
    {
        DialogOverlayLayer.Visibility = Visibility.Collapsed;
        StrideHost.Focus();
    }

    private void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        StrideHost.IsPaused = !StrideHost.IsPaused;
        StatusText.Text = StrideHost.IsPaused ? "Paused by user" : $"Running ({_threadMode} thread)";
        UpdateTooltipVisual();
    }

    private void OnToggleAnimateClick(object sender, RoutedEventArgs e)
    {
        StrideHost.AnimateScene = !StrideHost.AnimateScene;
    }

    private void OnDialogTitleDragDelta(object sender, DragDeltaEventArgs e)
    {
        double nextLeft = Math.Clamp(Canvas.GetLeft(DialogCard) + e.HorizontalChange, 0, Math.Max(0, DialogCanvas.ActualWidth - 80));
        double nextTop = Math.Clamp(Canvas.GetTop(DialogCard) + e.VerticalChange, 0, Math.Max(0, DialogCanvas.ActualHeight - 40));
        Canvas.SetLeft(DialogCard, nextLeft);
        Canvas.SetTop(DialogCard, nextTop);
    }

    private void OnDialogResizeDragDelta(object sender, DragDeltaEventArgs e)
    {
        double maxW = Math.Max(360, DialogCanvas.ActualWidth - Canvas.GetLeft(DialogCard));
        double maxH = Math.Max(240, DialogCanvas.ActualHeight - Canvas.GetTop(DialogCard));
        DialogCard.Width = Math.Clamp(DialogCard.Width + e.HorizontalChange, 360, maxW);
        DialogCard.Height = Math.Clamp(DialogCard.Height + e.VerticalChange, 240, maxH);
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DialogOverlayLayer.Visibility == Visibility.Visible)
        {
            CloseModalDialog();
            e.Handled = true;
        }
    }
}
