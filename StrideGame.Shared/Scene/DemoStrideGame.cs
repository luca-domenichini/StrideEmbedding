using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Games;
using Stride.Graphics;
using Stride.Input;
using Stride.Rendering;
using Stride.Rendering.Colors;
using Stride.Rendering.Compositing;
using Stride.Rendering.Lights;
using Stride.Rendering.Materials;
using Stride.Rendering.Materials.ComputeColors;
using Stride.Rendering.ProceduralModels;
using StrideGame.Interop;
using StrideColor = Stride.Core.Mathematics.Color;

namespace StrideGame.Scene;

public readonly record struct SceneStats(
    double Fps,
    int BackBufferWidth,
    int BackBufferHeight,
    string AdapterName,
    string? HoveredEntity,
    string? SelectedEntity,
    Vector3 CameraPosition,
    int FrameCount);

/// <summary>
/// Procedural 3D Stride <see cref="Game"/> rendering into <see cref="D3DImageGraphicsPresenter"/>.
/// Exercises Linear/sRGB PBR lighting, rotating boxes, raycast picking, orbit/pan/zoom/WASD camera,
/// and right-click context menu events with zero compiled <c>.sdscene</c> assets.
/// </summary>
public sealed class DemoStrideGame : Game
{
    private readonly InputSourceBase _inputSource;
    private readonly bool _useKeyedMutex;
    private readonly object _resizeLock = new();
    private readonly List<PickableItem> _pickables = [];

    private D3DImageGraphicsPresenter? _d3dPresenter;
    private CameraComponent? _camera;
    private Entity? _cameraEntity;
    private Entity? _heroCube;
    private Material? _hoverMaterial;
    private Material? _selectedMaterial;

    private int _pendingWidth;
    private int _pendingHeight;
    private bool _resizePending;

    private float _yaw = 0.6683f;
    private float _pitch = -0.3632f;
    private PickableItem? _hoveredItem;
    private bool _hoveredWasSelected;
    private string? _hoveredName;
    private string? _selectedName;
    private volatile bool _pointerInside;
    private int _frameCounter;
    private double _fpsAccumSeconds;
    private int _fpsFrames;
    private double _currentFps;
    private double _statsTimer;

    public DemoStrideGame(InputSourceBase inputSource, int initialWidth, int initialHeight, bool useKeyedMutex = false)
    {
        _inputSource = inputSource;
        _useKeyedMutex = useKeyedMutex;
        AutoLoadDefaultSettings = false;
        MakeWindowVisibleOnRun = false;
        IsFixedTimeStep = false;
        TreatNotFocusedLikeMinimized = false;
        DrawWhileMinimized = true;
        WindowMinimumUpdateRate.MinimumElapsedTime = TimeSpan.FromSeconds(1.0 / 60.0);

        GraphicsDeviceManager.PreferredBackBufferWidth = Math.Max(1, initialWidth);
        GraphicsDeviceManager.PreferredBackBufferHeight = Math.Max(1, initialHeight);
        GraphicsDeviceManager.PreferredBackBufferFormat = PixelFormat.B8G8R8A8_UNorm;
        GraphicsDeviceManager.PreferredDepthStencilFormat = PixelFormat.D24_UNorm_S8_UInt;
        GraphicsDeviceManager.PreferredColorSpace = ColorSpace.Linear;
        GraphicsDeviceManager.SynchronizeWithVerticalRetrace = false;
        GraphicsDeviceManager.DeviceCreationFlags |= DeviceCreationFlags.BgraSupport;

        GraphicsDeviceManager.DeviceCreated += OnGraphicsDeviceCreated;
    }

    public bool AnimateScene { get; set; } = true;

    /// <summary>When set in background-thread mode, pauses ticking until reset.</summary>
    public bool IsPaused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (!value)
                _resumeSignal.Set();
            else
                _resumeSignal.Reset();
        }
    }

    private volatile bool _paused;
    private readonly ManualResetEventSlim _resumeSignal = new(initialState: true);

    public event Action<D3DImageGraphicsPresenter, long, string>? PresenterReady;
    public event Action<SharedFrameInfo>? FramePresented;
    public event Action<SceneStats>? StatsUpdated;
    public event Action<EntityInfo?>? HoveredEntityChanged;
    public event Action<string?>? RightClickRequested;

    public void SetPointerInside(bool isInside)
    {
        _pointerInside = isInside;
    }

    public void RequestResize(int pixelWidth, int pixelHeight)
    {
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);

        lock (_resizeLock)
        {
            _pendingWidth = pixelWidth;
            _pendingHeight = pixelHeight;
            _resizePending = true;
        }
    }

    private void OnGraphicsDeviceCreated(object? sender, EventArgs e)
    {
        GraphicsDevice device = GraphicsDeviceManager.GraphicsDevice;
        GraphicsPresenter? previous = device.Presenter;

        PresentationParameters parameters = previous is not null
            ? previous.Description.Clone()
            : new PresentationParameters(
                GraphicsDeviceManager.PreferredBackBufferWidth,
                GraphicsDeviceManager.PreferredBackBufferHeight,
                null,
                PixelFormat.B8G8R8A8_UNorm);

        parameters.BackBufferFormat = PixelFormat.B8G8R8A8_UNorm;
        parameters.DepthStencilFormat = PixelFormat.D24_UNorm_S8_UInt;
        parameters.PresentationInterval = PresentInterval.Immediate;

        _d3dPresenter = new D3DImageGraphicsPresenter(device, parameters, _useKeyedMutex);
        _d3dPresenter.FramePresented += info => FramePresented?.Invoke(info);

        device.Presenter = _d3dPresenter;
        previous?.Dispose();

        // Keep GameWindowHeadless from throttling to MinimizedMinimumUpdateRate (15 FPS).
        if (Window is not null)
            Window.Visible = true;

        PresenterReady?.Invoke(_d3dPresenter, device.Adapter.AdapterUid, device.Adapter.Description);
    }

    protected override void Initialize()
    {
        base.Initialize();

        // Replace default WinForms/gamepad input sources with our host UI input source.
        foreach (IInputSource existing in Input.Sources.ToArray())
        {
            Input.Sources.Remove(existing);
            existing.Dispose();
        }

        Input.Sources.Add(_inputSource);
    }

    protected override async Task LoadContent()
    {
        await base.LoadContent();

        _camera = new CameraComponent
        {
            NearClipPlane = 0.1f,
            FarClipPlane = 200f,
            VerticalFieldOfView = 45f,
        };

        SceneSystem.GraphicsCompositor = GraphicsCompositorHelper.CreateDefault(
            enablePostEffects: false,
            camera: _camera,
            clearColor: new Color4(0.11f, 0.14f, 0.19f, 1.0f),
            graphicsProfile: GraphicsProfile.Level_10_0);

        Stride.Engine.Scene scene = new();

        _cameraEntity = new Entity("Camera") { _camera };
        _cameraEntity.Transform.Position = new Vector3(7.5f, 6.2f, 9.5f);
        ApplyCameraOrientation();
        scene.Entities.Add(_cameraEntity);

        // Directional key light + soft ambient fill
        Entity keyLight = new("KeyLight")
        {
            new LightComponent
            {
                Intensity = 1.6f,
                Type = new LightDirectional { Color = new ColorRgbProvider(StrideColor.White) },
            }
        };
        keyLight.Transform.Rotation = Quaternion.RotationYawPitchRoll(0.6f, -0.85f, 0f);
        scene.Entities.Add(keyLight);

        Entity ambientLight = new("AmbientLight")
        {
            new LightComponent
            {
                Intensity = 0.35f,
                Type = new LightAmbient { Color = new ColorRgbProvider(new StrideColor(190, 210, 255)) },
            }
        };
        scene.Entities.Add(ambientLight);

        // Floor plane
        Material floorMat = CreatePbrMaterial(new StrideColor(58, 66, 78), 0.1f, 0.85f);
        Model floorModel = new PlaneProceduralModel { Size = new Vector2(20f, 20f) }.Generate(Services);
        floorModel.Materials.Add(floorMat);
        scene.Entities.Add(new Entity("Floor") { new ModelComponent(floorModel) });

        _hoverMaterial = CreatePbrMaterial(new StrideColor(255, 205, 65), 0.2f, 0.35f);
        _selectedMaterial = CreatePbrMaterial(new StrideColor(70, 220, 140), 0.2f, 0.3f);

        // Grid of pickable generic scene objects
        StrideColor[] palette =
        [
            new StrideColor(56, 132, 230),
            new StrideColor(225, 92, 68),
            new StrideColor(68, 178, 168),
            new StrideColor(168, 108, 224),
        ];

        string[] paletteHex =
        [
            "#3884E6",
            "#E15C44",
            "#44B2A8",
            "#A86CE0",
        ];

        (string Kind, string Description, string Status)[] catalog =
        [
            ("Standard", "Standard pickable scene object.", "Idle"),
            ("Rare", "High-value pickable scene object.", "Active"),
            ("Energy", "Charged pickable scene object.", "Charging"),
            ("Priority", "Priority pickable scene object.", "Ready"),
        ];

        int index = 0;
        for (int gx = -2; gx <= 2; gx++)
        {
            for (int gz = -2; gz <= 2; gz++)
            {
                if (gx == 0 && gz == 0)
                    continue;

                float height = 0.8f + ((index % 3) * 0.45f);
                int paletteIdx = index % palette.Length;
                Material baseMat = CreatePbrMaterial(palette[paletteIdx], 0.15f, 0.45f);
                Vector3 size = new(1.1f, height, 1.1f);
                Model cubeModel = new CubeProceduralModel { Size = size }.Generate(Services);
                cubeModel.Materials.Add(baseMat);

                string id = $"OBJ-{index + 1:00}";
                string name = $"{id} ({gx:+0;-0;0},{gz:+0;-0;0})";
                Vector3 position = new(gx * 2.1f, height * 0.5f, gz * 2.1f);
                Entity box = new(name) { new ModelComponent(cubeModel) };
                box.Transform.Position = position;
                scene.Entities.Add(box);

                (string kind, string description, string status) = catalog[paletteIdx];
                EntityInfo entityInfo = new(
                    Id: id,
                    Name: name,
                    Kind: kind,
                    Description: description,
                    Status: status,
                    Level: 1 + (index % 5),
                    Value: MathF.Round(10f + (height * 120f) + ((index % 5) * 12.5f), 1),
                    Size: size,
                    WorldPosition: position,
                    AccentColorHex: paletteHex[paletteIdx]);

                _pickables.Add(new PickableItem(box, cubeModel, baseMat, size * 0.5f, entityInfo));
                index++;
            }
        }

        // Rotating hero cube in the center so live 3D motion behind dialogs is unmistakably obvious
        Material heroMat = CreatePbrMaterial(new StrideColor(255, 138, 42), 0.35f, 0.25f);
        Vector3 heroSize = new(1.5f, 1.5f, 1.5f);
        Model heroModel = new CubeProceduralModel { Size = heroSize }.Generate(Services);
        heroModel.Materials.Add(heroMat);
        Vector3 heroPosition = new(0f, 1.6f, 0f);
        _heroCube = new Entity("Hero Cube (Live Spinning)") { new ModelComponent(heroModel) };
        _heroCube.Transform.Position = heroPosition;
        scene.Entities.Add(_heroCube);
        EntityInfo heroData = new(
            Id: "HERO",
            Name: _heroCube.Name,
            Kind: "Demo",
            Description: "Animated hero object for live 3D overlay checks.",
            Status: "Moving",
            Level: 10,
            Value: 999.0f,
            Size: heroSize,
            WorldPosition: heroPosition,
            AccentColorHex: "#FF8A2A");
        _pickables.Add(new PickableItem(_heroCube, heroModel, heroMat, new Vector3(0.9f, 0.9f, 0.9f), heroData));

        SceneSystem.SceneInstance = new SceneInstance(Services, scene);
    }

    protected override void RawTickProducer()
    {
        if (_paused && !IsExiting)
        {
            _resumeSignal.Wait(100);
            return;
        }

        base.RawTickProducer();
    }

    protected override void Destroy()
    {
        _resumeSignal.Set();
        base.Destroy();
        _resumeSignal.Dispose();
    }

    protected override void Update(GameTime gameTime)
    {
        ApplyPendingResize();

        base.Update(gameTime);

        float dt = (float)Math.Clamp(gameTime.Elapsed.TotalSeconds, 0.0, 0.1);

        if (AnimateScene && _heroCube is not null)
        {
            _heroCube.Transform.Rotation *= Quaternion.RotationYawPitchRoll(dt * 1.1f, dt * 0.55f, 0f);
            _heroCube.Transform.Position = new Vector3(0f, 1.6f + MathF.Sin((float)gameTime.Total.TotalSeconds * 2.0f) * 0.25f, 0f);
        }

        UpdateCamera(dt);
        UpdatePicking();
        UpdateStats(gameTime);
    }

    private void ApplyPendingResize()
    {
        int width;
        int height;
        lock (_resizeLock)
        {
            if (!_resizePending)
                return;

            width = _pendingWidth;
            height = _pendingHeight;
            _resizePending = false;
        }

        if (_d3dPresenter is null)
            return;

        if (_d3dPresenter.Description.BackBufferWidth == width &&
            _d3dPresenter.Description.BackBufferHeight == height)
            return;

        GraphicsDeviceManager.PreferredBackBufferWidth = width;
        GraphicsDeviceManager.PreferredBackBufferHeight = height;
        GraphicsDeviceManager.ApplyChanges();
        Window?.SetSize(new Int2(width, height));
    }

    private void UpdateCamera(float dt)
    {
        if (_cameraEntity is null)
            return;

        // Left-drag orbit/look with LockMousePosition (mirrors SmartStore's CameraController)
        if (Input.IsMouseButtonDown(MouseButton.Left))
        {
            Input.LockMousePosition();
            _yaw -= Input.MouseDelta.X * 2.2f;
            _pitch = Math.Clamp(_pitch - (Input.MouseDelta.Y * 2.2f), -1.45f, 1.45f);
            ApplyCameraOrientation();
        }
        else
        {
            Input.UnlockMousePosition();
        }

        Matrix rot = Matrix.RotationQuaternion(_cameraEntity.Transform.Rotation);
        Vector3 forward = Vector3.Normalize(rot.Forward);
        Vector3 right = Vector3.Normalize(rot.Right);
        Vector3 move = Vector3.Zero;

        float speed = (Input.IsKeyDown(Keys.LeftShift) || Input.IsKeyDown(Keys.RightShift)) ? 14f : 5.5f;

        if (Input.IsKeyDown(Keys.W) || Input.IsKeyDown(Keys.Up)) move += forward;
        if (Input.IsKeyDown(Keys.S) || Input.IsKeyDown(Keys.Down)) move -= forward;
        if (Input.IsKeyDown(Keys.D) || Input.IsKeyDown(Keys.Right)) move += right;
        if (Input.IsKeyDown(Keys.A) || Input.IsKeyDown(Keys.Left)) move -= right;
        if (Input.IsKeyDown(Keys.E)) move += Vector3.UnitY;
        if (Input.IsKeyDown(Keys.Q)) move -= Vector3.UnitY;

        if (move.LengthSquared() > 0)
            _cameraEntity.Transform.Position += Vector3.Normalize(move) * speed * dt;

        // Middle-drag pan
        if (Input.IsMouseButtonDown(MouseButton.Middle) && Input.MouseDelta.LengthSquared() > 0)
        {
            _cameraEntity.Transform.Position += (-right * Input.MouseDelta.X + Vector3.UnitY * Input.MouseDelta.Y) * 10f;
        }

        // Wheel zoom along camera forward
        if (Input.MouseWheelDelta != 0)
        {
            _cameraEntity.Transform.Position += forward * (Input.MouseWheelDelta * 1.1f);
        }

        if (Input.IsKeyPressed(Keys.Escape))
        {
            _selectedName = null;
            RefreshPickableMaterials();
        }
    }

    private void UpdatePicking()
    {
        if (_camera is null || _cameraEntity is null)
            return;

        if (!_pointerInside || Input.IsMousePositionLocked || Input.IsMouseButtonDown(MouseButton.Middle))
        {
            bool materialChangedWhileLocked = false;
            if (_pointerInside && Input.IsMouseButtonPressed(MouseButton.Left))
            {
                _selectedName = _hoveredName;
                materialChangedWhileLocked = true;
            }

            if (_hoveredItem is not null)
            {
                _hoveredItem = null;
                _hoveredWasSelected = false;
                _hoveredName = null;
                materialChangedWhileLocked = true;
                HoveredEntityChanged?.Invoke(null);
            }

            if (materialChangedWhileLocked)
                RefreshPickableMaterials();

            return;
        }

        Ray ray = CreateMouseRay(Input.MousePosition);
        PickableItem? closest = null;
        float closestDist = float.MaxValue;

        foreach (PickableItem item in _pickables)
        {
            Vector3 center = item.Entity.Transform.Position;
            BoundingBox box = new(center - item.HalfExtents, center + item.HalfExtents);
            if (ray.Intersects(ref box, out float distance) && distance < closestDist)
            {
                closestDist = distance;
                closest = item;
            }
        }

        string? newHover = closest?.Entity.Name;
        bool hoverChanged = !ReferenceEquals(closest, _hoveredItem);
        bool materialChanged = newHover != _hoveredName;
        _hoveredItem = closest;
        _hoveredName = newHover;

        if (Input.IsMouseButtonPressed(MouseButton.Left))
        {
            _selectedName = newHover;
            materialChanged = true;
        }

        if (Input.IsMouseButtonPressed(MouseButton.Right))
        {
            _selectedName = newHover ?? _selectedName;
            materialChanged = true;
            RightClickRequested?.Invoke(newHover);
        }

        if (materialChanged)
            RefreshPickableMaterials();

        bool isSelected = closest is not null && closest.Entity.Name == _selectedName;
        if (hoverChanged || (closest is not null && isSelected != _hoveredWasSelected))
        {
            _hoveredWasSelected = isSelected;
            EntityInfo? hoveredData = closest is null
                ? null
                : closest.Info with
                {
                    WorldPosition = closest.Entity.Transform.Position,
                    IsSelected = isSelected,
                };
            HoveredEntityChanged?.Invoke(hoveredData);
        }
    }

    private void RefreshPickableMaterials()
    {
        foreach (PickableItem item in _pickables)
        {
            Material mat = item.BaseMaterial;
            if (item.Entity.Name == _selectedName && _selectedMaterial is not null)
                mat = _selectedMaterial;
            else if (item.Entity.Name == _hoveredName && _hoverMaterial is not null)
                mat = _hoverMaterial;

            item.Model.Materials[0] = mat;
        }
    }

    private Ray CreateMouseRay(Vector2 normalizedMouse)
    {
        Matrix invViewProj = Matrix.Invert(_camera!.ViewProjectionMatrix);
        float ndcX = (normalizedMouse.X * 2f) - 1f;
        float ndcY = 1f - (normalizedMouse.Y * 2f);

        Vector3 nearPoint = Vector3.TransformCoordinate(new Vector3(ndcX, ndcY, 0f), invViewProj);
        Vector3 farPoint = Vector3.TransformCoordinate(new Vector3(ndcX, ndcY, 1f), invViewProj);

        return new Ray(nearPoint, Vector3.Normalize(farPoint - nearPoint));
    }

    private void ApplyCameraOrientation()
    {
        if (_cameraEntity is not null)
            _cameraEntity.Transform.Rotation = Quaternion.RotationYawPitchRoll(_yaw, _pitch, 0f);
    }

    private void UpdateStats(GameTime gameTime)
    {
        _frameCounter++;
        _fpsFrames++;
        _fpsAccumSeconds += gameTime.Elapsed.TotalSeconds;
        _statsTimer += gameTime.Elapsed.TotalSeconds;

        if (_fpsAccumSeconds >= 0.5)
        {
            _currentFps = _fpsFrames / _fpsAccumSeconds;
            _fpsFrames = 0;
            _fpsAccumSeconds = 0;
        }

        if (_statsTimer >= 0.15 && _d3dPresenter is not null)
        {
            _statsTimer = 0;
            StatsUpdated?.Invoke(new SceneStats(
                _currentFps,
                _d3dPresenter.Description.BackBufferWidth,
                _d3dPresenter.Description.BackBufferHeight,
                GraphicsDevice.Adapter.Description,
                _hoveredName,
                _selectedName,
                _cameraEntity?.Transform.Position ?? Vector3.Zero,
                _frameCounter));
        }
    }

    private Material CreatePbrMaterial(StrideColor color, float metalness, float roughness) =>
        Material.New(GraphicsDevice, new MaterialDescriptor
        {
            Attributes =
            {
                Diffuse = new MaterialDiffuseMapFeature(new ComputeColor(color)),
                DiffuseModel = new MaterialDiffuseLambertModelFeature(),
                Specular = new MaterialMetalnessMapFeature(new ComputeFloat(metalness)),
                SpecularModel = new MaterialSpecularMicrofacetModelFeature(),
                MicroSurface = new MaterialGlossinessMapFeature(new ComputeFloat(1f - roughness)),
            },
        });

    private sealed record PickableItem(Entity Entity, Model Model, Material BaseMaterial, Vector3 HalfExtents, EntityInfo Info);
}
