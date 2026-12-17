using System.Reflection;
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D11;
using Silk.NET.DXGI;
using Stride.Core;
using Stride.Graphics;

namespace StrideGame.Interop;

/// <summary>
/// Immutable snapshot of the most recently completed shared surface published by <see cref="D3DImageGraphicsPresenter"/>.
/// </summary>
public readonly record struct SharedFrameInfo(nint SharedHandle, int Width, int Height, int Generation, int SlotIndex = 0);

/// <summary>
/// A Stride <see cref="GraphicsPresenter"/> that renders to a Stride render target (supporting Linear/sRGB and optional MSAA)
/// and presents each completed frame into D3D11 shared <c>B8G8R8A8_UNorm</c> texture(s) for zero-copy display inside
/// WPF's <c>D3DImage</c> (<c>useKeyedMutex: false</c>) or Avalonia's <c>ICompositionGpuInterop</c> (<c>useKeyedMutex: true</c>).
/// </summary>
public sealed unsafe class D3DImageGraphicsPresenter : GraphicsPresenter
{
    private const uint KeyProducer = 0;
    private const uint KeyConsumer = 1;
    private const uint DxgiSharedResourceRead = 0x80000000;
    private const uint DxgiSharedResourceWrite = 1;

    private static readonly PropertyInfo? NativeResourceProperty =
        typeof(GraphicsResourceBase).GetProperty("NativeResource", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private readonly bool _useKeyedMutex;
    private readonly int _sharedBufferCount;
    private readonly object _sync = new();

    private Texture _backBuffer = null!;
    private Texture[] _sharedBuffers = [];
    private nint[] _exportedHandles = [];
    private ComPtr<IDXGIKeyedMutex>[] _keyedMutexes = [];
    private SlotState[] _slotStates = [];
    private int _writeIndex;
    private int _latestReadySlot = -1;
    private int _generation;
    private SharedFrameInfo _latestFrame;

    public D3DImageGraphicsPresenter(
        GraphicsDevice device,
        PresentationParameters presentationParameters,
        bool useKeyedMutex = false)
        : base(device, EnforceBgraFormat(presentationParameters))
    {
        _useKeyedMutex = useKeyedMutex;
        // WPF's D3DImage expects a single persistent shared surface per viewport size so SetBackBuffer is only called on resize.
        // Avalonia's keyed-mutex GPU interop benefits from double buffering so Stride can write while the compositor reads.
        _sharedBufferCount = useKeyedMutex ? 2 : 1;
        PresentInterval = Description.PresentationInterval;
        CreateColorBuffers(Description.BackBufferWidth, Description.BackBufferHeight, Description.BackBufferFormat);
    }

    public event Action<SharedFrameInfo>? FramePresented;

    public bool UseKeyedMutex => _useKeyedMutex;

    public override Texture BackBuffer => _backBuffer;

    public override object NativePresenter => _backBuffer;

    public override bool IsFullScreen
    {
        get => false;
        set { }
    }

    public SharedFrameInfo LatestFrame
    {
        get
        {
            lock (_sync)
                return _latestFrame;
        }
    }

    /// <summary>
    /// Atomically claims the newest unconsumed keyed-mutex frame for the consumer (Avalonia compositor).
    /// The consumer MUST call <see cref="ReleaseClaimedFrame"/> after <c>UpdateWithKeyedMutexAsync</c> completes
    /// (which releases key <c>0</c> back to Stride).
    /// </summary>
    public bool TryClaimLatestFrame(out SharedFrameInfo frame)
    {
        lock (_sync)
        {
            if (!_useKeyedMutex || _latestReadySlot < 0 || _latestReadySlot >= _slotStates.Length)
            {
                frame = default;
                return false;
            }

            int slot = _latestReadySlot;
            if (_slotStates[slot] != SlotState.Ready)
            {
                frame = default;
                return false;
            }

            Texture tex = _sharedBuffers[slot];
            nint exportedHandle = _exportedHandles[slot];
            _slotStates[slot] = SlotState.InUse;
            _latestReadySlot = -1;
            frame = new SharedFrameInfo(exportedHandle, tex.Width, tex.Height, _generation, slot);
            return true;
        }
    }

    /// <summary>
    /// Releases a previously claimed keyed-mutex slot. Pass <paramref name="consumed"/> = <c>true</c> if
    /// <c>UpdateWithKeyedMutexAsync</c> ran and released key <c>0</c> back to Stride, or <c>false</c> if
    /// an error occurred before acquiring key <c>1</c>.
    /// </summary>
    public void ReleaseClaimedFrame(SharedFrameInfo frame, bool consumed = true)
    {
        lock (_sync)
        {
            if (!_useKeyedMutex || frame.Generation != _generation)
                return;

            if (frame.SlotIndex >= 0 && frame.SlotIndex < _slotStates.Length && _slotStates[frame.SlotIndex] == SlotState.InUse)
            {
                _slotStates[frame.SlotIndex] = consumed ? SlotState.Free : SlotState.Ready;
                if (!consumed && _latestReadySlot < 0)
                    _latestReadySlot = frame.SlotIndex;
            }
        }
    }

    public override void EndDraw(CommandList commandList, bool present)
    {
        base.EndDraw(commandList, present);

        if (!present || _sharedBuffers.Length == 0 || _backBuffer is null)
            return;

        if (_useKeyedMutex)
        {
            EndDrawWithKeyedMutex(commandList);
            return;
        }

        Texture target = _sharedBuffers[_writeIndex];
        CopyBackBufferToTarget(commandList, target);

        // Submit immediately so D3D9Ex / WPF sees the completed GPU work without a DXGI swapchain Present().
        commandList.Flush();

        SharedFrameInfo info;
        lock (_sync)
        {
            info = new SharedFrameInfo(target.SharedHandle, target.Width, target.Height, _generation, _writeIndex);
            _latestFrame = info;
            _writeIndex = (_writeIndex + 1) % _sharedBuffers.Length;
        }

        FramePresented?.Invoke(info);
    }

    private void EndDrawWithKeyedMutex(CommandList commandList)
    {
        int slot = -1;
        SlotState previousState = SlotState.Free;
        Texture? target = null;
        ComPtr<IDXGIKeyedMutex> mutex = default;
        int generation;

        lock (_sync)
        {
            generation = _generation;

            // Prefer a Free slot (mutex at key 0) so we don't contend with an already-ready frame.
            for (int offset = 0; offset < _slotStates.Length; offset++)
            {
                int idx = (_writeIndex + offset) % _slotStates.Length;
                if (_slotStates[idx] == SlotState.Free)
                {
                    slot = idx;
                    previousState = SlotState.Free;
                    break;
                }
            }

            // If no slot is Free, reclaim an unconsumed Ready slot (mutex at key 1) to overwrite with a fresher frame.
            if (slot < 0)
            {
                for (int offset = 0; offset < _slotStates.Length; offset++)
                {
                    int idx = (_writeIndex + offset) % _slotStates.Length;
                    if (_slotStates[idx] == SlotState.Ready)
                    {
                        slot = idx;
                        previousState = SlotState.Ready;
                        if (_latestReadySlot == idx)
                            _latestReadySlot = -1;
                        break;
                    }
                }
            }

            if (slot < 0)
                return; // All slots are actively InUse by the consumer; skip this frame without blocking.

            _slotStates[slot] = SlotState.Writing;
            target = _sharedBuffers[slot];
            mutex = _keyedMutexes[slot];
        }

        uint acquireKey = previousState == SlotState.Free ? KeyProducer : KeyConsumer;
        int hr = mutex.Handle->AcquireSync(acquireKey, 0);
        if (hr != 0)
        {
            // WAIT_TIMEOUT (0x102) or error: restore state and try next frame.
            lock (_sync)
            {
                if (_generation == generation && slot < _slotStates.Length)
                {
                    _slotStates[slot] = previousState;
                    if (previousState == SlotState.Ready && _latestReadySlot < 0)
                        _latestReadySlot = slot;
                }
            }
            return;
        }

        try
        {
            CopyBackBufferToTarget(commandList, target);
            commandList.Flush();
        }
        finally
        {
            mutex.Handle->ReleaseSync(KeyConsumer);
        }

        SharedFrameInfo info;
        lock (_sync)
        {
            if (_generation != generation || slot >= _slotStates.Length)
                return;

            // If another older slot was still sitting unconsumed in Ready, keep its state intact;
            // we publish this slot as the newest Ready frame and advance round-robin.
            _slotStates[slot] = SlotState.Ready;
            _latestReadySlot = slot;
            _writeIndex = (slot + 1) % _sharedBuffers.Length;
            info = new SharedFrameInfo(_exportedHandles[slot], target.Width, target.Height, generation, slot);
            _latestFrame = info;
        }

        FramePresented?.Invoke(info);
    }

    private void CopyBackBufferToTarget(CommandList commandList, Texture target)
    {
        // BackBuffer is B8G8R8A8_UNorm_SRgb (Linear color space) or B8G8R8A8_UNorm.
        // Shared texture is B8G8R8A8_UNorm (required by D3D9Ex D3DFMT_A8R8G8B8 and Avalonia B8G8R8A8UNorm).
        // CopyResource across the same B8G8R8A8 typeless family preserves sRGB-encoded bits losslessly.
        if (_backBuffer.MultisampleCount != MultisampleCount.None)
        {
            commandList.CopyMultisample(_backBuffer, 0, target, 0, PixelFormat.B8G8R8A8_UNorm);
        }
        else
        {
            commandList.Copy(_backBuffer, target);
        }
    }

    public override void Present()
    {
        // Frame copy, GPU flush, and host notification happen in EndDraw(CommandList, present: true)
        // where Stride hands us the active CommandList.
    }

    protected override void ResizeBackBuffer(int width, int height, PixelFormat format)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        PixelFormat bgraFormat = ToBgra(format);
        Description.BackBufferWidth = width;
        Description.BackBufferHeight = height;
        Description.BackBufferFormat = bgraFormat;

        DisposeColorBuffers();
        CreateColorBuffers(width, height, bgraFormat);
    }

    protected override void ResizeDepthStencilBuffer(int width, int height, PixelFormat format)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        DetachDepthStencilBuffer();
        DepthStencilBuffer?.Dispose();

        TextureFlags flags = TextureFlags.DepthStencil;
        if (GraphicsDevice.Features.HasDepthAsSRV && Description.MultisampleCount == MultisampleCount.None)
            flags |= TextureFlags.ShaderResource;

        TextureDescription depthDesc = TextureDescription.New2D(width, height, format, flags);
        depthDesc.MultisampleCount = Description.MultisampleCount;

        DepthStencilBuffer = Texture.New(GraphicsDevice, depthDesc).DisposeBy(this);
    }

    protected override void Destroy()
    {
        DisposeColorBuffers();
        base.Destroy();
    }

    private void CreateColorBuffers(int width, int height, PixelFormat backBufferFormat)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        TextureDescription backDesc = TextureDescription.New2D(
            width,
            height,
            mipCount: 1,
            format: backBufferFormat,
            textureFlags: TextureFlags.RenderTarget | TextureFlags.ShaderResource,
            arraySize: 1,
            usage: GraphicsResourceUsage.Default,
            textureOptions: TextureOptions.None);
        backDesc.MultisampleCount = Description.MultisampleCount;

        _backBuffer = Texture.New(GraphicsDevice, backDesc);

        TextureDescription sharedDesc = TextureDescription.New2D(
            width,
            height,
            mipCount: 1,
            format: PixelFormat.B8G8R8A8_UNorm,
            textureFlags: TextureFlags.RenderTarget | TextureFlags.ShaderResource,
            arraySize: 1,
            usage: GraphicsResourceUsage.Default,
            textureOptions: _useKeyedMutex
                ? (TextureOptions.SharedKeyedMutex | TextureOptions.SharedNtHandle)
                : TextureOptions.Shared);

        Texture[] shared = new Texture[_sharedBufferCount];
        nint[] exportedHandles = new nint[_sharedBufferCount];
        ComPtr<IDXGIKeyedMutex>[] mutexes = _useKeyedMutex ? new ComPtr<IDXGIKeyedMutex>[_sharedBufferCount] : [];
        SlotState[] states = new SlotState[_sharedBufferCount];

        for (int i = 0; i < _sharedBufferCount; i++)
        {
            shared[i] = Texture.New(GraphicsDevice, sharedDesc);
            if (_useKeyedMutex)
            {
                (ComPtr<IDXGIKeyedMutex> mutex, nint ntHandle) = QueryKeyedMutexAndCreateNtHandle(shared[i]);
                mutexes[i] = mutex;
                exportedHandles[i] = ntHandle;
            }
            else
            {
                if (shared[i].SharedHandle == 0)
                    throw new InvalidOperationException("Failed to create D3D11 shared texture (SharedHandle == 0).");
                exportedHandles[i] = shared[i].SharedHandle;
            }

            states[i] = SlotState.Free;
        }

        lock (_sync)
        {
            _sharedBuffers = shared;
            _exportedHandles = exportedHandles;
            _keyedMutexes = mutexes;
            _slotStates = states;
            _writeIndex = 0;
            _latestReadySlot = -1;
            _generation++;
            _latestFrame = default;
        }
    }

    private static (ComPtr<IDXGIKeyedMutex> Mutex, nint NtHandle) QueryKeyedMutexAndCreateNtHandle(Texture texture)
    {
        if (NativeResourceProperty is null)
            throw new InvalidOperationException("Unable to locate GraphicsResourceBase.NativeResource property.");

        ComPtr<ID3D11Resource> nativeRes = (ComPtr<ID3D11Resource>)NativeResourceProperty.GetValue(texture)!;
        if (nativeRes.Handle is null)
            throw new InvalidOperationException("Stride shared texture has a null NativeResource.");

        ComPtr<IDXGIKeyedMutex> keyedMutex = default;
        Guid mutexIid = IDXGIKeyedMutex.Guid;
        int hr = nativeRes.Handle->QueryInterface(&mutexIid, (void**)&keyedMutex);
        if (hr < 0 || keyedMutex.Handle is null)
            throw new InvalidOperationException($"QueryInterface(IDXGIKeyedMutex) failed with HRESULT 0x{hr:X8}.");

        ComPtr<IDXGIResource1> dxgiRes1 = default;
        Guid res1Iid = IDXGIResource1.Guid;
        hr = nativeRes.Handle->QueryInterface(&res1Iid, (void**)&dxgiRes1);
        if (hr < 0 || dxgiRes1.Handle is null)
        {
            keyedMutex.Handle->Release();
            throw new InvalidOperationException($"QueryInterface(IDXGIResource1) failed with HRESULT 0x{hr:X8}.");
        }

        try
        {
            // Stride's Texture.InitializeFromImpl calls CreateSharedHandle with DXGI_SHARED_RESOURCE_WRITE only (missing READ),
            // which causes ANGLE/Avalonia's OpenSharedResource1 to fail. Create an unnamed NT handle with READ | WRITE access.
            void* ntHandle = null;
            hr = dxgiRes1.Handle->CreateSharedHandle(
                (SecurityAttributes*)null,
                DxgiSharedResourceRead | DxgiSharedResourceWrite,
                (char*)null,
                &ntHandle);

            if (hr < 0 || ntHandle is null)
            {
                keyedMutex.Handle->Release();
                throw new InvalidOperationException($"IDXGIResource1.CreateSharedHandle failed with HRESULT 0x{hr:X8}.");
            }

            return (keyedMutex, (nint)ntHandle);
        }
        finally
        {
            dxgiRes1.Handle->Release();
        }
    }

    private void DisposeColorBuffers()
    {
        Texture[] oldShared;
        nint[] oldExportedHandles;
        ComPtr<IDXGIKeyedMutex>[] oldMutexes;

        lock (_sync)
        {
            oldShared = _sharedBuffers;
            oldExportedHandles = _exportedHandles;
            oldMutexes = _keyedMutexes;
            _sharedBuffers = [];
            _exportedHandles = [];
            _keyedMutexes = [];
            _slotStates = [];
            _latestReadySlot = -1;
            _latestFrame = default;
        }

        if (_useKeyedMutex)
        {
            foreach (nint handle in oldExportedHandles)
            {
                if (handle != 0)
                    CloseHandle(handle);
            }
        }

        foreach (ComPtr<IDXGIKeyedMutex> mutex in oldMutexes)
        {
            if (mutex.Handle is not null)
                mutex.Handle->Release();
        }

        foreach (Texture tex in oldShared)
            tex.Dispose();

        _backBuffer?.Dispose();
        _backBuffer = null!;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    private static PresentationParameters EnforceBgraFormat(PresentationParameters parameters)
    {
        PresentationParameters clone = parameters.Clone();
        clone.BackBufferFormat = ToBgra(clone.BackBufferFormat);
        clone.BackBufferWidth = Math.Max(1, clone.BackBufferWidth);
        clone.BackBufferHeight = Math.Max(1, clone.BackBufferHeight);
        clone.DeviceWindowHandle = null;
        return clone;
    }

    private static PixelFormat ToBgra(PixelFormat format) =>
        format.IsSRgb ? PixelFormat.B8G8R8A8_UNorm_SRgb : PixelFormat.B8G8R8A8_UNorm;

    private enum SlotState
    {
        Free,
        Writing,
        Ready,
        InUse,
    }
}
