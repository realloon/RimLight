using System.Numerics;
using System.Runtime.InteropServices;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Verse;
using Verse.Glow;
using Waylith.Math;
using Waylith.Rendering;

namespace RimLight.Rendering;

public sealed class RimLightMapComponent(Map map) : MapComponent(map), IDisposable {
    private const int MaxLights = 128;
    private const int FloatsPerLight = 8;

    private static readonly int WorldGridPropId = ShaderPropertyId.GetOrCreate("_RimLightWorldGrid");
    private static readonly int LightsPropId = ShaderPropertyId.GetOrCreate("_RimLightLights");
    private static readonly int LightingPropId = ShaderPropertyId.GetOrCreate("_RimLightLighting");
    private static readonly int EnvPropId = ShaderPropertyId.GetOrCreate("_RimLightEnv");
    private static readonly int PointPropId = ShaderPropertyId.GetOrCreate("_RimLightPoint");

    private static readonly AccessTools.FieldRef<GlowGrid, NativeList<GlowLight>> GlowLightsRef =
        AccessTools.FieldRefAccess<GlowGrid, NativeList<GlowLight>>("lights");

    private static Texture2D? _boundGridTexture;
    private static Texture2D? _boundLightsTexture;

    private Texture2D? _gridTexture;
    private Texture2D? _lightsTexture;
    private bool _gridDirty;
    private bool _eventsSubscribed;

    private bool[] _skyOpen = [];
    private bool[] _wallSkyLit = [];
    private bool[] _blockLight = [];
    private float[] _skyLight = [];
    private float[] _skyLightScratch = [];
    private Color32[] _pixels = [];

    private readonly float[] _lightFloats = new float[MaxLights * FloatsPerLight];
    private readonly byte[] _uploadedLightBytes = new byte[MaxLights * FloatsPerLight * sizeof(float)];
    private readonly List<(int Index, float DistSq)> _visibleCandidates = new(256);
    private int _uploadedLightCount = -1;

    public override void FinalizeInit() {
        base.FinalizeInit();
        if (_eventsSubscribed) {
            return;
        }

        map.events.DoorOpened += OnDoorStateChanged;
        map.events.DoorClosed += OnDoorStateChanged;
        _eventsSubscribed = true;
    }

    public void RebuildWorldGrid() {
        _gridDirty = false;

        var width = map.Size.x;
        var height = map.Size.z;
        var cellCount = width * height;

        EnsureGridBuffers(width, height, cellCount);

        var roofGrid = map.roofGrid;
        var edifices = map.edificeGrid.InnerArray;

        for (var i = 0; i < cellCount; i++) {
            var roof = roofGrid.RoofAt(i);
            var edifice = edifices[i];

            _skyOpen[i] = roof == null;
            _blockLight[i] = edifice is not Building_Door { Open: true } && edifice?.def.blockLight == true;
            _wallSkyLit[i] = false;
            _skyLight[i] = roof == null ? 1f : 0f;
        }

        // Light up exterior wall tops facing at least one unroofed cardinal neighbor
        for (var z = 0; z < height; z++) {
            var row = z * width;
            for (var x = 0; x < width; x++) {
                var idx = row + x;
                var roof = roofGrid.RoofAt(idx);
                if (roof == null || roof.isThickRoof) {
                    continue;
                }

                var edifice = edifices[idx];
                if (edifice == null || !edifice.def.holdsRoof ||
                    edifice.def.altitudeLayer == AltitudeLayer.DoorMoveable) {
                    continue;
                }

                var touchesOpenSky =
                    (x > 0 && _skyOpen[idx - 1]) ||
                    (x + 1 < width && _skyOpen[idx + 1]) ||
                    (z > 0 && _skyOpen[idx - width]) ||
                    (z + 1 < height && _skyOpen[idx + width]);

                _wallSkyLit[idx] = touchesOpenSky;
            }
        }

        // Wall-aware sky light spill through doorways and roof overhangs (3 diffusion passes)
        const int spillPasses = 3;
        const float spillDecay = 0.72f;
        for (var pass = 0; pass < spillPasses; pass++) {
            for (var z = 0; z < height; z++) {
                var row = z * width;
                for (var x = 0; x < width; x++) {
                    var idx = row + x;
                    if (_skyOpen[idx]) {
                        _skyLightScratch[idx] = 1f;
                        continue;
                    }

                    if (_blockLight[idx]) {
                        _skyLightScratch[idx] = 0f;
                        continue;
                    }

                    var sum = 0f;
                    var count = 0;

                    if (x > 0 && !_blockLight[idx - 1]) {
                        sum += _skyLight[idx - 1];
                        count++;
                    }

                    if (x + 1 < width && !_blockLight[idx + 1]) {
                        sum += _skyLight[idx + 1];
                        count++;
                    }

                    if (z > 0 && !_blockLight[idx - width]) {
                        sum += _skyLight[idx - width];
                        count++;
                    }

                    if (z + 1 < height && !_blockLight[idx + width]) {
                        sum += _skyLight[idx + width];
                        count++;
                    }

                    _skyLightScratch[idx] = count > 0 ? sum / count * spillDecay : 0f;
                }
            }

            (_skyLight, _skyLightScratch) = (_skyLightScratch, _skyLight);
        }

        for (var i = 0; i < cellCount; i++) {
            var roof = roofGrid.RoofAt(i);
            var r = (byte)(_skyOpen[i] || _wallSkyLit[i] ? 255 : 0);
            var g = (byte)(_blockLight[i] ? 255 : 0);
            var b = (byte)Math.Clamp((int)MathF.Round(_skyLight[i] * 255f), 0, 255);
            var a = (byte)(roof is { isThickRoof: true } ? 255 : 0);
            _pixels[i] = new Color32(r, g, b, a);
        }

        _gridTexture!.SetPixels32(_pixels);
        _gridTexture.Apply(updateMipmaps: false);
    }

    public void PublishShaderGlobals() {
        if (_gridDirty) {
            RebuildWorldGrid();
        }

        if (_gridTexture == null) {
            return;
        }

        if (_boundGridTexture != _gridTexture) {
            GlobalShaderState.SetTexture(WorldGridPropId, _gridTexture);
            _boundGridTexture = _gridTexture;
        }

        var s = RimLightMod.Settings;
        var takeover = s.Enabled && s.LightingEnabled;
        var lightCount = takeover && s.PointLightsEnabled ? UpdateLightsTexture(s.PointLightRadiusScale) : 0;

        if (_lightsTexture != null && _boundLightsTexture != _lightsTexture) {
            GlobalShaderState.SetTexture(LightsPropId, _lightsTexture);
            _boundLightsTexture = _lightsTexture;
        }

        GlobalShaderState.SetVector(LightingPropId,
            new Vector4(takeover ? 1f : 0f, s.SkyLightEnabled ? 1f : 0f, s.SkyLightIntensity, s.NightDarkness));
        GlobalShaderState.SetVector(EnvPropId, new Vector4(s.IndoorAmbient, map.skyManager.CurSkyGlow, 0f, 0f));
        GlobalShaderState.SetVector(PointPropId, new Vector4(
            lightCount,
            s.PointLightIntensity,
            s.PointLightRadiusScale,
            s.PointLightShadowsEnabled ? s.PointLightShadowSoftness : -1f));
    }

    public void Dispose() {
        if (_eventsSubscribed) {
            map.events.DoorOpened -= OnDoorStateChanged;
            map.events.DoorClosed -= OnDoorStateChanged;
            _eventsSubscribed = false;
        }

        DisposeGridTexture();

        if (_lightsTexture != null) {
            if (_boundLightsTexture == _lightsTexture) {
                GlobalShaderState.SetTexture(LightsPropId, Texture2D.whiteTexture);
                _boundLightsTexture = null;
            }

            _lightsTexture.Dispose();
            _lightsTexture = null;
        }
    }

    private void OnDoorStateChanged(Building_Door door) => _gridDirty = true;

    private int UpdateLightsTexture(float radiusScale) {
        EnsureLightsTexture();

        var lights = GlowLightsRef(map.glowGrid);
        var count = 0;

        if (lights.IsCreated && lights.Length > 0) {
            if (lights.Length <= MaxLights) {
                for (var i = 0; i < lights.Length; i++) {
                    var light = lights[i];
                    if (IsValidLight(in light)) {
                        WriteLight(count++, in light);
                    }
                }
            } else {
                var view = Find.CameraDriver.CurrentViewRect;
                var centerX = (view.minX + view.maxX) * 0.5f;
                var centerZ = (view.minZ + view.maxZ) * 0.5f;
                _visibleCandidates.Clear();

                for (var i = 0; i < lights.Length; i++) {
                    var light = lights[i];
                    if (!IsValidLight(in light)) {
                        continue;
                    }

                    var pad = (int)MathF.Ceiling(light.glowRadius * radiusScale) + 2;
                    if (light.position.x + pad < view.minX || light.position.x - pad > view.maxX ||
                        light.position.z + pad < view.minZ || light.position.z - pad > view.maxZ) {
                        continue;
                    }

                    var dx = light.position.x + 0.5f - centerX;
                    var dz = light.position.z + 0.5f - centerZ;
                    _visibleCandidates.Add((i, dx * dx + dz * dz));
                }

                if (_visibleCandidates.Count > MaxLights) {
                    _visibleCandidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));
                }

                var take = Math.Min(_visibleCandidates.Count, MaxLights);
                for (var i = 0; i < take; i++) {
                    var light = lights[_visibleCandidates[i].Index];
                    WriteLight(count++, in light);
                }
            }
        }

        var activeBytes = count * FloatsPerLight * sizeof(float);
        var srcBytes = MemoryMarshal.AsBytes(_lightFloats.AsSpan(0, count * FloatsPerLight));

        if (count != _uploadedLightCount || !srcBytes.SequenceEqual(_uploadedLightBytes.AsSpan(0, activeBytes))) {
            srcBytes.CopyTo(_uploadedLightBytes);
            _uploadedLightCount = count;
            _lightsTexture!.ReplaceCpuData(
                2,
                MaxLights,
                LoadedTextureFormat.RgbaFloat,
                [_uploadedLightBytes],
                1,
                linear: true);
        }

        return count;
    }

    private static bool IsValidLight(in GlowLight light) =>
        light.glowRadius > 0.01f && (light.glowColor.r > 0 || light.glowColor.g > 0 || light.glowColor.b > 0);

    private void WriteLight(int slot, in GlowLight light) {
        var o = slot * FloatsPerLight;
        _lightFloats[o] = light.position.x + 0.5f;
        _lightFloats[o + 1] = light.position.z + 0.5f;
        _lightFloats[o + 2] = light.glowRadius;
        _lightFloats[o + 3] = light.overlightRadius;
        _lightFloats[o + 4] = light.glowColor.r / 255f;
        _lightFloats[o + 5] = light.glowColor.g / 255f;
        _lightFloats[o + 6] = light.glowColor.b / 255f;
        _lightFloats[o + 7] = 0f;
    }

    private void EnsureLightsTexture() {
        if (_lightsTexture != null) {
            return;
        }

        _lightsTexture = new Texture2D(
            2,
            MaxLights,
            LoadedTextureFormat.RgbaFloat,
            mipChain: false,
            linear: true) {
            Name = "RimLightLights",
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };
    }

    private void EnsureGridBuffers(int width, int height, int cellCount) {
        if (_gridTexture != null && _gridTexture.width == width && _gridTexture.height == height) {
            return;
        }

        DisposeGridTexture();

        _gridTexture = new Texture2D(
            width,
            height,
            LoadedTextureFormat.Rgba32,
            mipChain: false,
            linear: true) {
            Name = "RimLightWorldGrid",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        _skyOpen = new bool[cellCount];
        _wallSkyLit = new bool[cellCount];
        _blockLight = new bool[cellCount];
        _skyLight = new float[cellCount];
        _skyLightScratch = new float[cellCount];
        _pixels = new Color32[cellCount];
    }

    private void DisposeGridTexture() {
        if (_gridTexture == null) {
            return;
        }

        if (_boundGridTexture == _gridTexture) {
            GlobalShaderState.SetTexture(WorldGridPropId, Texture2D.whiteTexture);
            _boundGridTexture = null;
        }

        _gridTexture.Dispose();
        _gridTexture = null;
    }
}