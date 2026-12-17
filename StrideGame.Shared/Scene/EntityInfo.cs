using Stride.Core.Mathematics;

namespace StrideGame.Scene;

/// <summary>
/// Metadata associated with a pickable entity in <see cref="DemoStrideGame"/>.
/// </summary>
public sealed record EntityInfo(
    string Id,
    string Name,
    string Kind,
    string Description,
    string Status,
    int Level,
    float Value,
    Vector3 Size,
    Vector3 WorldPosition,
    string AccentColorHex,
    bool IsSelected = false);
