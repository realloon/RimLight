using RimWorld;
using Verse;

namespace RimLight.Rendering;

public sealed class RimLightMapDrawLayer : MapDrawLayer {
    private readonly RimLightMapComponent _component;

    public override bool Visible => true;

    public RimLightMapDrawLayer(Map map) : base(map) {
        _component = map.GetComponent<RimLightMapComponent>();
        relevantChangeTypes = (ulong)MapMeshFlagDefOf.Roofs | (ulong)MapMeshFlagDefOf.Buildings;
    }

    public override void Regenerate() {
        _component.RebuildWorldGrid();
        Dirty = false;
    }

    public override void DrawLayer() => _component.PublishShaderGlobals();
}