# StrideEmbedding

Embedding the Stride Game Engine in .NET Windows Forms, WPF and AvaloniaUI applications.

The WPF and AvaloniaUI heads use zero-copy GPU texture composition (`D3DImage` / Avalonia `ICompositionGpuInterop`) — no child `HwndHost` / `NativeControlHost`, no airspace issues, no overlay window — in both `--thread=background` and `--thread=ui` modes.

## Project Structure

- `StrideGame.Shared/` (`StrideGame.Shared`): framework-agnostic Stride host code shared by the WPF and Avalonia apps:
  - `Hosting/RenderThreadMode.cs` — `RenderThreadMode` (`Background` / `Ui`) and CLI argument parser (`LaunchOptions`).
  - `Interop/D3DImageGraphicsPresenter.cs` — custom Stride `GraphicsPresenter` copying Stride's Linear/sRGB backbuffer into D3D11 shared `B8G8R8A8_UNorm` texture(s) (single shared handle for WPF `D3DImage`; double-buffered `IDXGIKeyedMutex` + NT handle for Avalonia GPU interop).
  - `Scene/DemoStrideGame.cs` — procedural PBR 3D scene with rotating hero cube, pickable entity grid, raycasting, and camera controller.
  - `Scene/EntityInfo.cs` — generic metadata for pickable scene entities.
- `StrideGame.Wpf/`: **D3D11 → D3D9Ex → WPF `D3DImage`** sample (`Controls/StrideD3DImageHost`, `Interop/D3D9ExSurfaceBridge`, `Input/WpfInputSource`).
- `StrideGame.Avalonia/`: **D3D11 (NT Handle + `IDXGIKeyedMutex`) → Avalonia `ICompositionGpuInterop` / `CompositionDrawingSurface`** sample (`Controls/StrideAvaloniaHost`, `Input/AvaloniaInputSource`), mirroring the WPF sample feature-for-feature.
- `StrideGame.WinForms/`, `StrideGame.WpfAndWinForms/`, `StrideGame/`: original WinForms embedding PoC (Teapot demo).

## Running

### WPF

```powershell
# Default: WPF UI thread driven by CompositionTarget.Rendering (unshown GameContextWinforms, isUserManagingRun=true)
dotnet run --project StrideGame.Wpf

# Alternative: dedicated background thread using Stride GameContextHeadless (zero visible WinForms HWND)
dotnet run --project StrideGame.Wpf -- --thread=background
```

### AvaloniaUI Desktop

```powershell
# Default: Avalonia UI thread driven by TopLevel.RequestAnimationFrame (unshown GameContextWinforms, isUserManagingRun=true)
dotnet run --project StrideGame.Avalonia

# Alternative: dedicated background thread using Stride GameContextHeadless (zero visible WinForms HWND)
dotnet run --project StrideGame.Avalonia -- --thread=background
```

Optional smoke-test diagnostics (works on both WPF and Avalonia):
```powershell
dotnet run --project StrideGame.Avalonia -- --smoke-seconds=5 --log=C:\Temp\avalonia-poc.log
dotnet run --project StrideGame.Wpf -- --smoke-seconds=5 --log=C:\Temp\wpf-poc.log
```

## What to Test Manually (Both WPF & Avalonia)

1. **In-page modal dialog over live 3D**: click **Inspect Entity (Open Overlay Dialog)** or right-click any 3D box → **Inspect Entity**.
   - The semi-transparent smoke backdrop and SplitView-style dialog render directly over the live spinning 3D cube.
   - Drag the dialog title bar and resize from the bottom-right grip — zero airspace clipping.
   - Type in the textboxes — keyboard input (including WASD) does not leak to the 3D camera.
   - Press `Esc` to close the dialog and return focus to the 3D view.
2. **Native HUD**: the top-left telemetry overlay and top-right simulation panel are plain WPF / Avalonia `Border` elements layered directly on top of the 3D surface.
3. **Host UI → Stride input**:
   - Left-drag: orbit/rotate camera (`Input.LockMousePosition()` via pointer/mouse capture + hidden cursor + recenter).
   - Middle-drag: pan.
   - Mouse wheel: zoom.
   - `WASD` / `QE` / Arrow keys (+ `Shift` for speed): fly camera.
   - Hover / Left-click: raycast highlight & selection (with hover tooltip).
   - Right-click: native `ContextMenu`.
4. **Tab switching & resize**:
   - Switch to **Second Tab** and back — Stride pauses while unloaded and resumes seamlessly.
   - Resize window, maximize/restore, move between DPI monitors, lock screen (`Win+L`) to exercise surface/device recovery.

## Key Findings Captured During PoC Validation

1. **Stride `4.4.3` + Silk.NET `2.23.0`**:
   - Stride's `TextureOptions.Shared` / `TextureOptions.SharedKeyedMutex | TextureOptions.SharedNtHandle`, public `GraphicsDevice.Presenter` setter, `GraphicsPresenter.EndDraw(CommandList, present)`, `CommandList.Flush()`, and `GameContextHeadless` all work out of the box with zero Stride modifications.
   - `Silk.NET.Direct3D9` `2.23.0` (WPF only) and `Silk.NET.Direct3D11` `2.23.0` (Shared) align with Stride `4.4.3`'s `Silk.NET.Core` / `Silk.NET.DXGI` `2.23.0` with zero extra native binaries.
2. **WPF D3D9Ex quirks already handled**:
   - Never pass the WPF `MainWindow` HWND to `IDirect3D9Ex.CreateDeviceEx` — use `GetDesktopWindow()` so it does not collide with WPF's own `wpfgfx` swapchain on the window.
   - Match D3D9Ex adapter ordinal to Stride's `GraphicsDevice.Adapter.AdapterUid` via `GetAdapterLUID` (essential on dual-GPU laptops).
   - Use **one** persistent shared `B8G8R8A8_UNorm` texture per viewport size (`SetBackBuffer` only on attach/resize, not every frame) and copy Stride's Linear/sRGB `B8G8R8A8_UNorm_SRgb` `BackBuffer` into it in `EndDraw` before `commandList.Flush()`.
   - Use `_d3dImage.Lock()` inside `CompositionTarget.Rendering` rather than `_d3dImage.TryLock(shortTimeout)`: in WPF's `D3DImage.LockImpl`, a timed-out `TryLock` leaks `_lockCount++` without a matching `Unlock()`, permanently wedging the `D3DImage`.
3. **Avalonia `ICompositionGpuInterop` (ANGLE D3D11) findings**:
   - On Windows, Avalonia's ANGLE backend reports `SupportedImageHandleTypes = [D3D11TextureGlobalSharedHandle, D3D11TextureNtHandle]` with `SynchronizationCapabilities = KeyedMutex` (no D3D9Ex bridge required!).
   - Stride's `Texture.InitializeFromImpl` creates NT shared handles with `DXGI_SHARED_RESOURCE_WRITE` only (missing `DXGI_SHARED_RESOURCE_READ`), which makes ANGLE's `OpenSharedResource1` fail. `D3DImageGraphicsPresenter` creates an unnamed NT handle via `IDXGIResource1.CreateSharedHandle` with `DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE` and double-buffers two keyed-mutex slots so Stride and Avalonia's compositor ping-pong cleanly at full 60 FPS without blocking.
   - Acquire `ElementComposition.GetElementVisual(...)` on `Loaded` (not `AttachedToVisualTree`, which fires before visual creation).
4. **Engine shaders without `.sdscene`**:
   - In Stride 4.4, `Stride.Core.Assets.CompilerApp` was renamed to **`Stride.AssetCompiler`** (`IncludeAssets="build;buildTransitive"`), which bundles built-in engine shaders (`ShaderBase`, `StrideForwardShadingEffect`) into `data/` on build.
5. **UI-thread mode (`isUserManagingRun: true`)**:
   - `GameWindowHeadless.Run()` always runs a blocking loop and ignores `IsUserManagingRun`. UI-thread mode in both WPF and Avalonia uses an unshown, unparented `GameForm` (not a bare `Control`, because `PointerWinforms` requires `FindForm() != null`) with `GameContextWinforms(..., isUserManagingRun: true)`.
