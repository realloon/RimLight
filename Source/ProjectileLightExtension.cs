// ReSharper disable InconsistentNaming

using UnityEngine;
using Verse;

namespace RimLight;

// Uses DefModExtension (instead of a separate Def) so third-party mods can opt in via MayRequire
// without cross-mod duplicate resolution; omits a per-projectile radius because RC emitter disk
// size is governed by the cascade Nyquist penumbra bound rather than arbitrary per-def radii.
public sealed class ProjectileLightExtension : DefModExtension {
    public Color color = Color.white;
    public float intensity = 0.60f;
}