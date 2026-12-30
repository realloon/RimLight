// ReSharper disable InconsistentNaming

using UnityEngine;
using Verse;

namespace RimLight;

/// <summary>
/// Attaches a dynamic Radiance Cascades light to a projectile <see cref="ThingDef"/>.
/// </summary>
public sealed class ProjectileLightExtension : DefModExtension {
    /// <summary>Light color in sRGB.</summary>
    public Color color = Color.white;

    /// <summary>Relative light intensity (typical range 0.3–1.2).</summary>
    public float intensity = 0.60f;
}