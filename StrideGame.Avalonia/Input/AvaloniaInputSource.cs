using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Stride.Core.Mathematics;
using Stride.Input;
using AvaloniaCursor = Avalonia.Input.Cursor;
using AvaloniaKey = Avalonia.Input.Key;
using AvaloniaKeyEventArgs = Avalonia.Input.KeyEventArgs;
using AvaloniaPoint = Avalonia.Point;
using AvaloniaPointerPoint = Avalonia.Input.PointerPoint;
using StrideInputManager = Stride.Input.InputManager;
using StrideKeys = Stride.Input.Keys;
using StrideMouseButton = Stride.Input.MouseButton;

namespace StrideGame.Avalonia.Input;

/// <summary>
/// Thread-safe Stride <see cref="InputSourceBase"/> fed by Avalonia input events on a <see cref="Control"/>.
/// Works identically whether Stride ticks on a background thread or on the Avalonia UI thread.
/// </summary>
public sealed class AvaloniaInputSource : InputSourceBase
{
    private readonly Control _target;
    private readonly AvaloniaMouseDevice _mouse;
    private readonly AvaloniaKeyboardDevice _keyboard;
    private bool _hooked;

    public AvaloniaInputSource(Control target)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _mouse = new AvaloniaMouseDevice(this, target);
        _keyboard = new AvaloniaKeyboardDevice(this);
    }

    public override void Initialize(StrideInputManager inputManager)
    {
        RegisterDevice(_mouse);
        RegisterDevice(_keyboard);

        Dispatcher.UIThread.Post(HookEvents);
    }

    public override void Dispose()
    {
        if (_hooked)
        {
            if (Dispatcher.UIThread.CheckAccess())
                UnhookEvents();
            else
                Dispatcher.UIThread.Post(UnhookEvents);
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
        UpdateSurfaceSize(_target.Bounds.Width, _target.Bounds.Height);

        _target.SizeChanged += OnSizeChanged;
        _target.PointerMoved += OnPointerMoved;
        _target.PointerPressed += OnPointerPressed;
        _target.PointerReleased += OnPointerReleased;
        _target.PointerWheelChanged += OnPointerWheelChanged;
        _target.PointerCaptureLost += OnPointerCaptureLost;
        _target.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _target.AddHandler(InputElement.KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
        _target.LostFocus += OnLostFocus;
    }

    private void UnhookEvents()
    {
        if (!_hooked)
            return;

        _hooked = false;
        _target.SizeChanged -= OnSizeChanged;
        _target.PointerMoved -= OnPointerMoved;
        _target.PointerPressed -= OnPointerPressed;
        _target.PointerReleased -= OnPointerReleased;
        _target.PointerWheelChanged -= OnPointerWheelChanged;
        _target.PointerCaptureLost -= OnPointerCaptureLost;
        _target.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _target.RemoveHandler(InputElement.KeyUpEvent, OnKeyUp);
        _target.LostFocus -= OnLostFocus;
        _mouse.ForceUnlockOnUiThread();
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateSurfaceSize(e.NewSize.Width, e.NewSize.Height);

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        _mouse.SetActivePointer(e.Pointer);
        AvaloniaPoint pos = e.GetPosition(_target);
        _mouse.OnPointerMoved(pos);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _target.Focus();
        _mouse.SetActivePointer(e.Pointer);
        AvaloniaPointerPoint point = e.GetCurrentPoint(_target);
        _mouse.OnPointerMoved(point.Position);

        if (MapPressedButton(point.Properties.PointerUpdateKind) is { } button)
            _mouse.EnqueueButtonDown(button);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        AvaloniaPointerPoint point = e.GetCurrentPoint(_target);
        if (MapReleasedButton(point.Properties.PointerUpdateKind) is { } button)
            _mouse.EnqueueButtonUp(button);
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        _mouse.EnqueueWheel((float)e.Delta.Y);
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _mouse.OnLostCapture();
    }

    private void OnKeyDown(object? sender, AvaloniaKeyEventArgs e)
    {
        if (MapKey(e.Key) is { } strideKey)
        {
            _keyboard.EnqueueKeyDown(strideKey);
            e.Handled = true;
        }
    }

    private void OnKeyUp(object? sender, AvaloniaKeyEventArgs e)
    {
        if (MapKey(e.Key) is { } strideKey)
        {
            _keyboard.EnqueueKeyUp(strideKey);
            e.Handled = true;
        }
    }

    private void OnLostFocus(object? sender, RoutedEventArgs e)
    {
        _keyboard.EnqueueReleaseAll();
    }

    private static StrideMouseButton? MapPressedButton(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed => StrideMouseButton.Left,
        PointerUpdateKind.RightButtonPressed => StrideMouseButton.Right,
        PointerUpdateKind.MiddleButtonPressed => StrideMouseButton.Middle,
        PointerUpdateKind.XButton1Pressed => StrideMouseButton.Extended1,
        PointerUpdateKind.XButton2Pressed => StrideMouseButton.Extended2,
        _ => null,
    };

    private static StrideMouseButton? MapReleasedButton(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonReleased => StrideMouseButton.Left,
        PointerUpdateKind.RightButtonReleased => StrideMouseButton.Right,
        PointerUpdateKind.MiddleButtonReleased => StrideMouseButton.Middle,
        PointerUpdateKind.XButton1Released => StrideMouseButton.Extended1,
        PointerUpdateKind.XButton2Released => StrideMouseButton.Extended2,
        _ => null,
    };

    private static StrideKeys? MapKey(AvaloniaKey key) => key switch
    {
        AvaloniaKey.W => StrideKeys.W,
        AvaloniaKey.A => StrideKeys.A,
        AvaloniaKey.S => StrideKeys.S,
        AvaloniaKey.D => StrideKeys.D,
        AvaloniaKey.Q => StrideKeys.Q,
        AvaloniaKey.E => StrideKeys.E,
        AvaloniaKey.R => StrideKeys.R,
        AvaloniaKey.Space => StrideKeys.Space,
        AvaloniaKey.Escape => StrideKeys.Escape,
        AvaloniaKey.Enter => StrideKeys.Enter,
        AvaloniaKey.Up => StrideKeys.Up,
        AvaloniaKey.Down => StrideKeys.Down,
        AvaloniaKey.Left => StrideKeys.Left,
        AvaloniaKey.Right => StrideKeys.Right,
        AvaloniaKey.LeftShift => StrideKeys.LeftShift,
        AvaloniaKey.RightShift => StrideKeys.RightShift,
        AvaloniaKey.LeftCtrl => StrideKeys.LeftCtrl,
        AvaloniaKey.RightCtrl => StrideKeys.RightCtrl,
        AvaloniaKey.LeftAlt => StrideKeys.LeftAlt,
        AvaloniaKey.RightAlt => StrideKeys.RightAlt,
        AvaloniaKey.NumPad2 => StrideKeys.NumPad2,
        AvaloniaKey.NumPad4 => StrideKeys.NumPad4,
        AvaloniaKey.NumPad6 => StrideKeys.NumPad6,
        AvaloniaKey.NumPad8 => StrideKeys.NumPad8,
        _ => null,
    };

    private sealed class AvaloniaMouseDevice : MouseDeviceBase
    {
        private static readonly AvaloniaCursor NoneCursor = new(StandardCursorType.None);

        private readonly Control _target;
        private readonly ConcurrentQueue<Action<AvaloniaMouseDevice>> _queue = new();

        private IPointer? _activePointer;
        private volatile bool _positionLocked;
        private bool _uiLocked;
        private Win32Point _lockAnchorScreen;
        private Vector2 _lockedNormalizedPos;

        public AvaloniaMouseDevice(AvaloniaInputSource source, Control target)
        {
            Source = source;
            _target = target;
            Id = Guid.NewGuid();
            Priority = 100;
            SetSurfaceSize(Vector2.One);
        }

        public override string Name => "Avalonia Mouse";
        public override Guid Id { get; }
        public override IInputSource Source { get; }
        public override bool IsPositionLocked => _positionLocked;

        public void SetActivePointer(IPointer pointer) => _activePointer = pointer;

        public void EnqueueSurfaceSize(Vector2 size) =>
            _queue.Enqueue(d => d.SetSurfaceSize(size));

        public void EnqueueButtonDown(StrideMouseButton button) =>
            _queue.Enqueue(d => d.MouseState.HandleButtonDown(button));

        public void EnqueueButtonUp(StrideMouseButton button) =>
            _queue.Enqueue(d => d.MouseState.HandleButtonUp(button));

        public void EnqueueWheel(float delta) =>
            _queue.Enqueue(d => d.MouseState.HandleMouseWheel(delta));

        public void OnPointerMoved(AvaloniaPoint dipPosition)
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

        public void OnLostCapture()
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
            if (_activePointer?.Captured == _target)
                _activePointer.Capture(null);
            _target.Cursor = null;
        }

        public override void Update(List<InputEvent> inputEvents)
        {
            while (_queue.TryDequeue(out Action<AvaloniaMouseDevice>? action))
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

            Dispatcher.UIThread.Post(() =>
            {
                if (!_positionLocked || !_target.IsVisible)
                    return;

                if (forceCenter)
                {
                    PixelPoint center = _target.PointToScreen(new AvaloniaPoint(_target.Bounds.Width / 2.0, _target.Bounds.Height / 2.0));
                    _lockAnchorScreen = new Win32Point(center.X, center.Y);
                    SetCursorPos(_lockAnchorScreen.X, _lockAnchorScreen.Y);
                }
                else
                {
                    GetCursorPos(out _lockAnchorScreen);
                }

                _target.Cursor = NoneCursor;
                _activePointer?.Capture(_target);
                _uiLocked = true;
            });
        }

        public override void UnlockPosition()
        {
            if (!_positionLocked)
                return;

            _positionLocked = false;
            Dispatcher.UIThread.Post(ForceUnlockOnUiThread);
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

    private sealed class AvaloniaKeyboardDevice : KeyboardDeviceBase
    {
        private readonly ConcurrentQueue<Action<AvaloniaKeyboardDevice>> _queue = new();

        public AvaloniaKeyboardDevice(AvaloniaInputSource source)
        {
            Source = source;
            Id = Guid.NewGuid();
            Priority = 100;
        }

        public override string Name => "Avalonia Keyboard";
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
            while (_queue.TryDequeue(out Action<AvaloniaKeyboardDevice>? action))
                action(this);

            base.Update(inputEvents);
        }
    }
}
