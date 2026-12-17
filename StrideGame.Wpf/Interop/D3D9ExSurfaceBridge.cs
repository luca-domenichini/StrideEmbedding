using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Silk.NET.Core.Native;
using Silk.NET.Direct3D9;
using Silk.NET.Maths;
using D3D9Format = Silk.NET.Direct3D9.Format;

namespace StrideGame.Wpf.Interop;

/// <summary>
/// Manages a Direct3D 9Ex device matched to Stride's DXGI adapter LUID and opens Stride's
/// D3D11 shared <c>B8G8R8A8_UNorm</c> render targets as <see cref="IDirect3DSurface9"/> pointers
/// consumable by WPF's <see cref="System.Windows.Interop.D3DImage"/>.
/// </summary>
/// <remarks>
/// Must be created and accessed from the WPF UI thread (same thread that owns the <c>D3DImage</c>).
/// </remarks>
public sealed unsafe class D3D9ExSurfaceBridge : IDisposable
{
    private readonly long _targetAdapterLuid;
    private readonly D3D9 _d3d9;
    private readonly Dictionary<nint, OpenedSurface> _surfaces = [];

    private IDirect3D9Ex* _d3d9Ex;
    private IDirect3DDevice9Ex* _device;
    private nint _deviceWindowHandle;
    private int _currentGeneration = -1;
    private bool _disposed;

    public D3D9ExSurfaceBridge(long targetAdapterLuid)
    {
        _targetAdapterLuid = targetAdapterLuid;
        // Always use GetDesktopWindow() — NEVER the WPF Window's HWND, which WPF's own wpfgfx D3D9Ex device owns.
        _deviceWindowHandle = GetDesktopWindow();
        _d3d9 = D3D9.GetApi(window: null);

        InitializeDevice();
    }

    public uint SelectedAdapterIndex { get; private set; }
    public string AdapterDiagnostic { get; private set; } = string.Empty;

    public bool IsDeviceHealthy()
    {
        if (_disposed || _device is null)
            return false;

        int hr = _device->CheckDeviceState(_deviceWindowHandle);
        return hr >= 0;
    }

    /// <summary>
    /// Recreates the underlying <see cref="IDirect3DDevice9Ex"/> (e.g., after display reset / RDP switch).
    /// All previously opened surfaces are released first.
    /// </summary>
    public void ResetDevice()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ReleaseCachedSurfaces();
        ReleaseDevice();
        InitializeDevice();
    }

    /// <summary>
    /// Opens (or retrieves from cache) the <see cref="IDirect3DSurface9"/> corresponding to a D3D11 shared handle.
    /// Whenever <paramref name="generation"/> advances (after a resize), all surfaces from older generations are released.
    /// </summary>
    public nint GetOrOpenSurface(nint sharedHandle, int width, int height, int generation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (sharedHandle == 0 || width <= 0 || height <= 0)
            return 0;

        if (_device is null)
            InitializeDevice();

        if (generation != _currentGeneration)
        {
            ReleaseCachedSurfaces();
            _currentGeneration = generation;
        }

        if (_surfaces.TryGetValue(sharedHandle, out OpenedSurface existing))
            return (nint)existing.Surface;

        IDirect3DTexture9* texture = null;
        void* handlePtr = (void*)sharedHandle;

        int hr = _device->CreateTexture(
            (uint)width,
            (uint)height,
            Levels: 1,
            Usage: D3D9.UsageRendertarget,
            Format: D3D9Format.A8R8G8B8,
            Pool: Pool.Default,
            ppTexture: &texture,
            pSharedHandle: &handlePtr);

        if (hr < 0 || texture is null)
            Marshal.ThrowExceptionForHR(hr);

        IDirect3DSurface9* surface = null;
        hr = texture->GetSurfaceLevel(0, &surface);
        if (hr < 0 || surface is null)
        {
            texture->Release();
            Marshal.ThrowExceptionForHR(hr);
        }

        _surfaces[sharedHandle] = new OpenedSurface(texture, surface);
        return (nint)surface;
    }

    public void ReleaseCachedSurfaces()
    {
        foreach (OpenedSurface entry in _surfaces.Values)
        {
            if (entry.Surface is not null)
                entry.Surface->Release();
            if (entry.Texture is not null)
                entry.Texture->Release();
        }

        _surfaces.Clear();
    }

    private void InitializeDevice()
    {
        IDirect3D9Ex* d3d9Ex = null;
        int hr = _d3d9.Direct3DCreate9Ex(D3D9.SdkVersion, &d3d9Ex);
        if (hr < 0 || d3d9Ex is null)
            Marshal.ThrowExceptionForHR(hr);

        _d3d9Ex = d3d9Ex;
        SelectedAdapterIndex = FindMatchingAdapter(_d3d9Ex, _targetAdapterLuid, out string diag);
        AdapterDiagnostic = diag;

        PresentParameters pp = new()
        {
            Windowed = true,
            SwapEffect = Swapeffect.Discard,
            HDeviceWindow = _deviceWindowHandle,
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            BackBufferFormat = D3D9Format.Unknown,
            PresentationInterval = 0x80000000, // D3DPRESENT_INTERVAL_IMMEDIATE
        };

        const uint behaviorFlags =
            D3D9.CreateHardwareVertexprocessing |
            D3D9.CreateMultithreaded |
            D3D9.CreateFpuPreserve;

        IDirect3DDevice9Ex* device = null;
        hr = _d3d9Ex->CreateDeviceEx(
            SelectedAdapterIndex,
            Devtype.Hal,
            _deviceWindowHandle,
            behaviorFlags,
            &pp,
            (Displaymodeex*)null,
            &device);

        if (hr < 0 || device is null)
        {
            ReleaseDevice();
            Marshal.ThrowExceptionForHR(hr);
        }

        _device = device;
    }

    private static uint FindMatchingAdapter(IDirect3D9Ex* d3d9Ex, long targetLuid, out string diagnostic)
    {
        uint count = d3d9Ex->GetAdapterCount();
        List<string> entries = [];
        uint matched = D3D9.AdapterDefault;

        for (uint i = 0; i < count; i++)
        {
            Luid luid = default;
            long candidate = 0;
            if (d3d9Ex->GetAdapterLUID(i, &luid) >= 0)
                candidate = Unsafe.BitCast<Luid, long>(luid);

            AdapterIdentifier9 id = default;
            string desc = "?";
            if (d3d9Ex->GetAdapterIdentifier(i, 0, &id) >= 0)
                desc = Marshal.PtrToStringAnsi((nint)id.Description) ?? "?";

            entries.Add($"#{i}={desc}(LUID={candidate:X})");
            if (targetLuid != 0 && candidate == targetLuid)
                matched = i;
        }

        diagnostic = $"targetLUID={targetLuid:X}, d3d9Count={count} [{string.Join(", ", entries)}], matched=#{matched}";
        return matched;
    }

    private void ReleaseDevice()
    {
        if (_device is not null)
        {
            _device->Release();
            _device = null;
        }

        if (_d3d9Ex is not null)
        {
            _d3d9Ex->Release();
            _d3d9Ex = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ReleaseCachedSurfaces();
        ReleaseDevice();
        _d3d9.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern nint GetDesktopWindow();

    private readonly struct OpenedSurface(IDirect3DTexture9* texture, IDirect3DSurface9* surface)
    {
        public IDirect3DTexture9* Texture { get; } = texture;
        public IDirect3DSurface9* Surface { get; } = surface;
    }
}
