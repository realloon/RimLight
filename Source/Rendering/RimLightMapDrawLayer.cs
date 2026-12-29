using Verse;

namespace RimLight.Rendering;

public sealed class RimLightMapDrawLayer : MapDrawLayer {
    private readonly RimLightMapComponent _component;

    public override bool Visible => true;

    public RimLightMapDrawLayer(Map map) : base(map) {
        _component = map.GetComponent<RimLightMapComponent>();
        // MapDrawer.MapMeshDrawerUpdate_First never clears globalDirtyFlags in RimWorld 1.7, so subscribing via
        // relevantChangeTypes would trigger Regenerate() every single frame. Geometry updates are driven by MapEvents.
        relevantChangeTypes = 0UL;
    }

    public override void Regenerate() {
        _component.MarkWorldGridDirty();
        Dirty = false;
    }

    public override void DrawLayer() => _component.PublishShaderGlobals();
}