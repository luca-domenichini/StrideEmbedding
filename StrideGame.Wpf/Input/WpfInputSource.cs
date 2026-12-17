using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Stride.Core.Mathematics;
using Stride.Input;
using WpfCursors = System.Windows.Input.Cursors;
using WpfKey = System.Windows.Input.Key;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButton = System.Windows.Input.MouseButton;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using StrideInputManager = Stride.Input.InputManager;
using StrideKeys = Stride.Input.Keys;
using StrideMouseButton = Stride.Input.MouseButton;
using WpfPoint = System.Windows.Point;

namespace StrideGame.Wpf.Input;

/// <summary>
/// Thread-safe Stride <see cref="InputSourceBase"/> fed by WPF input events on a <see cref="FrameworkElement"/>.
/// Works identically whether Stride ticks on a background thread or on the WPF UI thread.
/// </summary>
public sealed class WpfInputSource : InputSourceBase
{
    private readonly FrameworkElement _target;
    private readonly WpfMouseDevice _mouse;
    private readonly WpfKeyboardDevice _keyboard;
    private bool _hooked;

    public WpfInputSource(FrameworkElement target)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _mouse = new WpfMouseDevice(this, target);
        _keyboard = new WpfKeyboardDevice(this);
    }

    public override void Initialize(StrideInputManager inputManager)
    {
        RegisterDevice(_mouse);
        RegisterDevice(_keyboard);

        _target.Dispatcher.InvokeAsync(HookEvents);
    }

    public override void Dispose()
    {
        if (_hooked)
        {
            if (_target.Dispatcher.CheckAccess())
                UnhookEvents();
            else
                _target.Dispatcher.InvokeAsync(UnhookEvents);
        }

        base.Dispose();
    }

    public void UpdateSurfaceSize(double widthDip, double heightDip)
    {
        float w = (float)Math.Max(1.0, widthDip);
        float h = (float)Math.Max(1.0, heightDip);
        _mouse.EnqueueSurfaceSize(new Vector2(w, h));
    }

    private void HookEvents()
    {
        if (_hooked)
            return;

        _hooked = true;
        UpdateSurfaceSize(_target.ActualWidth, _target.ActualHeight);

        _target.SizeChanged += OnSizeChanged;
        _target.MouseMove += OnMouseMove;
        _target.MouseDown += OnMouseDown;
        _target.MouseUp += OnMouseUp;
        _target.MouseWheel += OnMouseWheel;
        _target.LostMouseCapture += OnLostMouseCapture;
        _target.PreviewKeyDown += OnKeyDown;
        _target.PreviewKeyUp += OnKeyUp;
        _target.LostKeyboardFocus += OnLostKeyboardFocus;
    }

    private void UnhookEvents()
    {
        if (!_hooked)
            return;

        _hooked = false;
        _target.SizeChanged -= OnSizeChanged;
        _target.MouseMove -= OnMouseMove;
        _target.MouseDown -= OnMouseDown;
        _target.MouseUp -= OnMouseUp;
        _target.MouseWheel -= OnMouseWheel;
        _target.LostMouseCapture -= OnLostMouseCapture;
        _target.PreviewKeyDown -= OnKeyDown;
        _target.PreviewKeyUp -= OnKeyUp;
        _target.LostKeyboardFocus -= OnLostKeyboardFocus;
        _mouse.ForceUnlockOnUiThread();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateSurfaceSize(e.NewSize.Width, e.NewSize.Height);

    private void OnMouseMove(object sender, WpfMouseEventArgs e)
    {
        WpfPoint pos = e.GetPosition(_target);
        _mouse.OnWpfMouseMove(pos);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _target.Focus();
        WpfPoint pos = e.GetPosition(_target);
        _mouse.OnWpfMouseMove(pos);

        if (MapMouseButton(e.ChangedButton) is { } button)
            _mouse.EnqueueButtonDown(button);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (MapMouseButton(e.ChangedButton) is { } button)
            _mouse.EnqueueButtonUp(button);
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _mouse.EnqueueWheel(e.Delta / 120f);
        e.Handled = true;
    }

    private void OnLostMouseCapture(object sender, WpfMouseEventArgs e)
    {
        _mouse.OnWpfLostCapture();
    }

    private void OnKeyDown(object sender, WpfKeyEventArgs e)
    {
        WpfKey key = e.Key == WpfKey.System ? e.SystemKey : e.Key;
        if (MapKey(key) is { } strideKey)
        {
            _keyboard.EnqueueKeyDown(strideKey);
            e.Handled = true;
        }
    }

    private void OnKeyUp(object sender, WpfKeyEventArgs e)
    {
        WpfKey key = e.Key == WpfKey.System ? e.SystemKey : e.Key;
        if (MapKey(key) is { } strideKey)
        {
            _keyboard.EnqueueKeyUp(strideKey);
            e.Handled = true;
        }
    }

    private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _keyboard.EnqueueReleaseAll();
    }

    private static StrideMouseButton? MapMouseButton(WpfMouseButton button) => button switch
    {
        WpfMouseButton.Left => StrideMouseButton.Left,
        WpfMouseButton.Right => StrideMouseButton.Right,
        WpfMouseButton.Middle => StrideMouseButton.Middle,
        WpfMouseButton.XButton1 => StrideMouseButton.Extended1,
        WpfMouseButton.XButton2 => StrideMouseButton.Extended2,
        _ => null,
    };

    private static StrideKeys? MapKey(WpfKey key) => key switch
    {
        WpfKey.W => StrideKeys.W,
        WpfKey.A => StrideKeys.A,
        WpfKey.S => StrideKeys.S,
        WpfKey.D => StrideKeys.D,
        WpfKey.Q => StrideKeys.Q,
        WpfKey.E => StrideKeys.E,
        WpfKey.R => StrideKeys.R,
        WpfKey.Space => StrideKeys.Space,
        WpfKey.Escape => StrideKeys.Escape,
        WpfKey.Enter => StrideKeys.Enter,
        WpfKey.Up => StrideKeys.Up,
        WpfKey.Down => StrideKeys.Down,
        WpfKey.Left => StrideKeys.Left,
        WpfKey.Right => StrideKeys.Right,
        WpfKey.LeftShift => StrideKeys.LeftShift,
        WpfKey.RightShift => StrideKeys.RightShift,
        WpfKey.LeftCtrl => StrideKeys.LeftCtrl,
        WpfKey.RightCtrl => StrideKeys.RightCtrl,
        WpfKey.LeftAlt => StrideKeys.LeftAlt,
        WpfKey.RightAlt => StrideKeys.RightAlt,
        WpfKey.NumPad2 => StrideKeys.NumPad2,
        WpfKey.NumPad4 => StrideKeys.NumPad4,
        WpfKey.NumPad6 => StrideKeys.NumPad6,
        WpfKey.NumPad8 => StrideKeys.NumPad8,
        _ => null,
    };

    private sealed class WpfMouseDevice : MouseDeviceBase
    {
        private readonly FrameworkElement _target;
        private readonly ConcurrentQueue<Action<WpfMouseDevice>> _queue = new();

        private volatile bool _positionLocked;
        private bool _uiLocked;
        private Win32Point _lockAnchorScreen;
        private Vector2 _lockedNormalizedPos;

        public WpfMouseDevice(WpfInputSource source, FrameworkElement target)
        {
            Source = source;
            _target = target;
            Id = Guid.NewGuid();
            Priority = 100; // Higher than any fallback simulated/winforms mouse
            SetSurfaceSize(Vector2.One);
        }

        public override string Name => "WPF Mouse";
        public override Guid Id { get; }
        public override IInputSource Source { get; }
        public override bool IsPositionLocked => _positionLocked;

        public void EnqueueSurfaceSize(Vector2 size) =>
            _queue.Enqueue(d => d.SetSurfaceSize(size));

        public void EnqueueButtonDown(StrideMouseButton button) =>
            _queue.Enqueue(d => d.MouseState.HandleButtonDown(button));

        public void EnqueueButtonUp(StrideMouseButton button) =>
            _queue.Enqueue(d => d.MouseState.HandleButtonUp(button));

        public void EnqueueWheel(float delta) =>
            _queue.Enqueue(d => d.MouseState.HandleMouseWheel(delta));

        public void OnWpfMouseMove(WpfPoint dipPosition)
        {
            if (_uiLocked)
            {
                if (!GetCursorPos(out Win32Point current))
                    return;

                int dx = current.X - _lockAnchorScreen.X;
                int dy = current.Y - _lockAnchorScreen.Y;
                if (dx == 0 && dy == 0)
                    return;

                SetCursorPos(_lockAnchorScreen.X, _lockAnchorScreen.Y);
                _queue.Enqueue(d => d.MouseState.HandleMouseDelta(new Vector2(dx, dy)));
            }
            else
            {
                Vector2 pos = new((float)dipPosition.X, (float)dipPosition.Y);
                _queue.Enqueue(d => d.MouseState.HandleMove(pos));
            }
        }

        public void OnWpfLostCapture()
        {
            if (_uiLocked)
            {
                _uiLocked = false;
                _positionLocked = false;
                _target.Cursor = null;
            }
        }

        public void ForceUnlockOnUiThread()
        {
            if (!_uiLocked)
                return;

            _uiLocked = false;
            _positionLocked = false;
            if (_target.IsMouseCaptured)
                _target.ReleaseMouseCapture();
            _target.Cursor = null;
        }

        public override void Update(List<InputEvent> inputEvents)
        {
            while (_queue.TryDequeue(out Action<WpfMouseDevice>? action))
                action(this);

            base.Update(inputEvents);

            if (_positionLocked)
                MouseState.Position = _lockedNormalizedPos;
        }

        public override void SetPosition(Vector2 normalizedPosition)
        {
            _queue.Enqueue(d => d.MouseState.HandleMove(normalizedPosition * d.SurfaceSize));
        }

        public override void LockPosition(bool forceCenter = false)
        {
            if (_positionLocked)
                return;

            _positionLocked = true;
            _lockedNormalizedPos = forceCenter ? new Vector2(0.5f, 0.5f) : Position;

            _target.Dispatcher.InvokeAsync(() =>
            {
                if (!_positionLocked || !_target.IsVisible)
                    return;

                if (forceCenter)
                {
                    WpfPoint center = _target.PointToScreen(new WpfPoint(_target.ActualWidth / 2.0, _target.ActualHeight / 2.0));
                    _lockAnchorScreen = new Win32Point((int)Math.Round(center.X), (int)Math.Round(center.Y));
                    SetCursorPos(_lockAnchorScreen.X, _lockAnchorScreen.Y);
                }
                else
                {
                    GetCursorPos(out _lockAnchorScreen);
                }

                _target.Cursor = WpfCursors.None;
                _target.CaptureMouse();
                _uiLocked = true;
            });
        }

        public override void UnlockPosition()
        {
            if (!_positionLocked)
                return;

            _positionLocked = false;
            _target.Dispatcher.InvokeAsync(ForceUnlockOnUiThread);
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out Win32Point lpPoint);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPos(int x, int y);

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct Win32Point(int x, int y)
        {
            public readonly int X = x;
            public readonly int Y = y;
        }
    }

    private sealed class WpfKeyboardDevice : KeyboardDeviceBase
    {
        private readonly ConcurrentQueue<Action<WpfKeyboardDevice>> _queue = new();

        public WpfKeyboardDevice(WpfInputSource source)
        {
            Source = source;
            Id = Guid.NewGuid();
            Priority = 100;
        }

        public override string Name => "WPF Keyboard";
        public override Guid Id { get; }
        public override IInputSource Source { get; }

        public void EnqueueKeyDown(StrideKeys key) => _queue.Enqueue(d => d.HandleKeyDown(key));
        public void EnqueueKeyUp(StrideKeys key) => _queue.Enqueue(d => d.HandleKeyUp(key));

        public void EnqueueReleaseAll() => _queue.Enqueue(d =>
        {
            foreach (StrideKeys key in d.DownKeys.ToArray())
                d.HandleKeyUp(key);
        });

        public override void Update(List<InputEvent> inputEvents)
        {
            while (_queue.TryDequeue(out Action<WpfKeyboardDevice>? action))
                action(this);

            base.Update(inputEvents);
        }
    }
}
