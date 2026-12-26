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
    private const float MaxSafeDist = 63.75f;
    private const float DistQuantScale = 4f;
    private const float CellMargin = 1.42f;

    private static readonly int WorldGridPropId = ShaderPropertyId.GetOrCreate("_RimLightWorldGrid");
    private static readonly int DistGridPropId = ShaderPropertyId.GetOrCreate("_RimLightDistGrid");
    private static readonly int LightsPropId = ShaderPropertyId.GetOrCreate("_RimLightLights");
    private static readonly int LightingPropId = ShaderPropertyId.GetOrCreate("_RimLightLighting");
    private static readonly int EnvPropId = ShaderPropertyId.GetOrCreate("_RimLightEnv");
    private static readonly int PointPropId = ShaderPropertyId.GetOrCreate("_RimLightPoint");
    private static readonly int SunPropId = ShaderPropertyId.GetOrCreate("_RimLightSun");
    private static readonly int SunStylePropId = ShaderPropertyId.GetOrCreate("_RimLightSunStyle");
    private static readonly int CastVectPropId = ShaderPropertyId.GetOrCreate("_CastVect");

    private static readonly AccessTools.FieldRef<GlowGrid, NativeList<GlowLight>> GlowLightsRef =
        AccessTools.FieldRefAccess<GlowGrid, NativeList<GlowLight>>("lights");

    private static Texture2D? _boundGridTexture;
    private static Texture2D? _boundDistTexture;
    private static Texture2D? _boundLightsTexture;

    private Texture2D? _gridTexture;
    private Texture2D? _distTexture;
    private Texture2D? _lightsTexture;
    private bool _gridDirty;
    private bool _eventsSubscribed;

    private bool[] _skyOpen = [];
    private bool[] _wallSkyLit = [];
    private bool[] _blockLight = [];
    private float[] _skyLight = [];
    private float[] _skyLightScratch = [];
    private float[] _wallDist = [];
    private float[] _casterDist = [];
    private float[] _wallSafeDist = [];
    private Color32[] _pixels = [];
    private Color32[] _distPixels = [];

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

        // Light up exterior wall/rock tops facing any unroofed neighbor (including diagonal cliff corners & thick mountain edges)
        for (var z = 0; z < height; z++) {
            var row = z * width;
            for (var x = 0; x < width; x++) {
                var idx = row + x;
                if (_skyOpen[idx] || !_blockLight[idx]) {
                    continue;
                }

                var edifice = edifices[idx];
                if (edifice == null || edifice.def.altitudeLayer == AltitudeLayer.DoorMoveable) {
                    continue;
                }

                var touchesOpenSky = false;
                var zMin = Math.Max(0, z - 1);
                var zMax = Math.Min(height - 1, z + 1);
                var xMin = Math.Max(0, x - 1);
                var xMax = Math.Min(width - 1, x + 1);

                for (var nz = zMin; nz <= zMax && !touchesOpenSky; nz++) {
                    var nRow = nz * width;
                    for (var nx = xMin; nx <= xMax; nx++) {
                        if (_skyOpen[nRow + nx]) {
                            touchesOpenSky = true;
                            break;
                        }
                    }
                }

                _wallSkyLit[idx] = touchesOpenSky;
            }
        }

        // Wall-aware sky light bounce through doorways and roof overhangs (max-propagate + gentle wall-aware smooth)
        const int bounceSteps = 10;
        const float cardinalDecay = 0.80f;
        const float diagonalDecay = 0.70f;
        for (var pass = 0; pass < bounceSteps; pass++) {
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

                    var best = _skyLight[idx];
                    var openLeft = x > 0 && !_blockLight[idx - 1];
                    var openRight = x + 1 < width && !_blockLight[idx + 1];
                    var openDown = z > 0 && !_blockLight[idx - width];
                    var openUp = z + 1 < height && !_blockLight[idx + width];

                    if (openLeft) {
                        best = MathF.Max(best, _skyLight[idx - 1] * cardinalDecay);
                    }

                    if (openRight) {
                        best = MathF.Max(best, _skyLight[idx + 1] * cardinalDecay);
                    }

                    if (openDown) {
                        best = MathF.Max(best, _skyLight[idx - width] * cardinalDecay);
                    }

                    if (openUp) {
                        best = MathF.Max(best, _skyLight[idx + width] * cardinalDecay);
                    }

                    // Diagonal bounce only through non-blocked corner pairs (prevents leaking diagonally past wall corners)
                    if (openLeft && openDown && !_blockLight[idx - width - 1]) {
                        best = MathF.Max(best, _skyLight[idx - width - 1] * diagonalDecay);
                    }

                    if (openRight && openDown && !_blockLight[idx - width + 1]) {
                        best = MathF.Max(best, _skyLight[idx - width + 1] * diagonalDecay);
                    }

                    if (openLeft && openUp && !_blockLight[idx + width - 1]) {
                        best = MathF.Max(best, _skyLight[idx + width - 1] * diagonalDecay);
                    }

                    if (openRight && openUp && !_blockLight[idx + width + 1]) {
                        best = MathF.Max(best, _skyLight[idx + width + 1] * diagonalDecay);
                    }

                    _skyLightScratch[idx] = best;
                }
            }

            (_skyLight, _skyLightScratch) = (_skyLightScratch, _skyLight);
        }

        // One wall-aware smoothing pass rounds out octagonal contours into a natural radial light cone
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
                var weight = 0f;
                var openLeft = x > 0 && !_blockLight[idx - 1];
                var openRight = x + 1 < width && !_blockLight[idx + 1];
                var openDown = z > 0 && !_blockLight[idx - width];
                var openUp = z + 1 < height && !_blockLight[idx + width];

                if (openLeft) {
                    sum += _skyLight[idx - 1];
                    weight += 1f;
                }

                if (openRight) {
                    sum += _skyLight[idx + 1];
                    weight += 1f;
                }

                if (openDown) {
                    sum += _skyLight[idx - width];
                    weight += 1f;
                }

                if (openUp) {
                    sum += _skyLight[idx + width];
                    weight += 1f;
                }

                if (openLeft && openDown && !_blockLight[idx - width - 1]) {
                    sum += _skyLight[idx - width - 1] * 0.5f;
                    weight += 0.5f;
                }

                if (openRight && openDown && !_blockLight[idx - width + 1]) {
                    sum += _skyLight[idx - width + 1] * 0.5f;
                    weight += 0.5f;
                }

                if (openLeft && openUp && !_blockLight[idx + width - 1]) {
                    sum += _skyLight[idx + width - 1] * 0.5f;
                    weight += 0.5f;
                }

                if (openRight && openUp && !_blockLight[idx + width + 1]) {
                    sum += _skyLight[idx + width + 1] * 0.5f;
                    weight += 0.5f;
                }

                _skyLightScratch[idx] = weight > 0f
                    ? _skyLight[idx] * 0.5f + sum / weight * 0.5f
                    : _skyLight[idx];
            }
        }

        (_skyLight, _skyLightScratch) = (_skyLightScratch, _skyLight);

        const float initDist = MaxSafeDist + CellMargin;
        for (var i = 0; i < cellCount; i++) {
            var roof = roofGrid.RoofAt(i);
            var edifice = edifices[i];
            var sunHeight = roof != null
                ? 1f
                : edifice is Building_Door { Open: true }
                    ? 0f
                    : edifice?.def.staticSunShadowHeight ?? 0f;

            var r = (byte)(_skyOpen[i] || _wallSkyLit[i] ? 255 : 0);
            var g = (byte)(_blockLight[i] ? 255 : 0);
            var b = (byte)Math.Clamp((int)MathF.Round(_skyLight[i] * 255f), 0, 255);
            var a = (byte)Math.Clamp((int)MathF.Round(sunHeight * 255f), 0, 255);
            _pixels[i] = new Color32(r, g, b, a);

            _wallDist[i] = _blockLight[i] ? 0f : initDist;
            _casterDist[i] = sunHeight > 0.001f ? 0f : initDist;
        }

        ComputeDistanceField(_wallDist, width, height);
        ComputeDistanceField(_casterDist, width, height);

        for (var i = 0; i < cellCount; i++) {
            var safeWall = MathF.Max(0f, _wallDist[i] - CellMargin);
            var safeCaster = MathF.Max(0f, _casterDist[i] - CellMargin);
            var wallQuant = (byte)Math.Clamp((int)MathF.Floor(safeWall * DistQuantScale), 0, 255);
            var casterQuant = (byte)Math.Clamp((int)MathF.Floor(safeCaster * DistQuantScale), 0, 255);
            _wallSafeDist[i] = wallQuant / DistQuantScale;
            _distPixels[i] = new Color32(wallQuant, casterQuant, 0, 255);
        }

        _gridTexture!.SetPixels32(_pixels);
        _gridTexture.Apply(updateMipmaps: false);

        _distTexture!.SetPixels32(_distPixels);
        _distTexture.Apply(updateMipmaps: false);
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

        if (_distTexture != null && _boundDistTexture != _distTexture) {
            GlobalShaderState.SetTexture(DistGridPropId, _distTexture);
            _boundDistTexture = _distTexture;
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

        PublishSunGlobals(s, takeover);
    }

    private void PublishSunGlobals(RimLightSettings s, bool takeover) {
        var sunActive = takeover && s.SkyLightEnabled && s.SunShadowsEnabled;
        var suppressVanillaSun = takeover && (!s.SkyLightEnabled || s.SunShadowsEnabled);
        var castX = 0f;
        var castZ = -1.5f;
        var effectiveStrength = 0f;
        var celestialGlow = GenCelestial.CurCelestialSunGlow(map);

        if (sunActive && map.Biome?.disableShadows != true) {
            if (GlobalShaderState.TryGetVector(CastVectPropId, out var castVect)) {
                castX = castVect.X;
                castZ = castVect.Z;
                effectiveStrength = castVect.W;
            } else {
                var info = GenCelestial.GetLightSourceInfo(map, GenCelestial.LightType.Shadow);
                castX = info.vector.x;
                castZ = info.vector.y;
                effectiveStrength = info.intensity;
            }

            var shadowColor = map.skyManager.CurSky.colors.shadow;
            var shadowLum = shadowColor.r * 0.299f + shadowColor.g * 0.587f + shadowColor.b * 0.114f;
            var weatherFactor = Math.Clamp((1f - shadowLum) / 0.58f, 0f, 1f);
            effectiveStrength *= weatherFactor;
        }

        GlobalShaderState.SetVector(SunPropId,
            new Vector4(castX, castZ, suppressVanillaSun ? 1f : 0f, effectiveStrength));
        GlobalShaderState.SetVector(SunStylePropId,
            new Vector4(s.SunShadowStrength, s.SunShadowSoftness, s.DawnDuskTint, celestialGlow));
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
        var cellIdx = map.cellIndices.CellToIndex(light.position);
        var lightSafeDist = (uint)cellIdx < (uint)_wallSafeDist.Length ? _wallSafeDist[cellIdx] : 0f;

        _lightFloats[o] = light.position.x + 0.5f;
        _lightFloats[o + 1] = light.position.z + 0.5f;
        _lightFloats[o + 2] = light.glowRadius;
        _lightFloats[o + 3] = lightSafeDist;
        _lightFloats[o + 4] = light.glowColor.r / 255f;
        _lightFloats[o + 5] = light.glowColor.g / 255f;
        _lightFloats[o + 6] = light.glowColor.b / 255f;
        _lightFloats[o + 7] = 0f;
    }

    // Two-pass Chamfer distance transform with weights (0.92, 1.30), proven <= exact Euclidean distance everywhere
    private static void ComputeDistanceField(float[] dist, int width, int height) {
        const float cardinal = 0.92f;
        const float diagonal = 1.30f;

        for (var z = 0; z < height; z++) {
            var row = z * width;
            var prevRow = row - width;
            for (var x = 0; x < width; x++) {
                var idx = row + x;
                var d = dist[idx];
                if (d == 0f) {
                    continue;
                }

                if (x > 0) {
                    d = MathF.Min(d, dist[idx - 1] + cardinal);
                }

                if (z > 0) {
                    d = MathF.Min(d, dist[prevRow + x] + cardinal);
                    if (x > 0) {
                        d = MathF.Min(d, dist[prevRow + x - 1] + diagonal);
                    }

                    if (x + 1 < width) {
                        d = MathF.Min(d, dist[prevRow + x + 1] + diagonal);
                    }
                }

                dist[idx] = d;
            }
        }

        for (var z = height - 1; z >= 0; z--) {
            var row = z * width;
            var nextRow = row + width;
            for (var x = width - 1; x >= 0; x--) {
                var idx = row + x;
                var d = dist[idx];
                if (d == 0f) {
                    continue;
                }

                if (x + 1 < width) {
                    d = MathF.Min(d, dist[idx + 1] + cardinal);
                }

                if (z + 1 < height) {
                    d = MathF.Min(d, dist[nextRow + x] + cardinal);
                    if (x > 0) {
                        d = MathF.Min(d, dist[nextRow + x - 1] + diagonal);
                    }

                    if (x + 1 < width) {
                        d = MathF.Min(d, dist[nextRow + x + 1] + diagonal);
                    }
                }

                dist[idx] = d;
            }
        }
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

        _distTexture = new Texture2D(
            width,
            height,
            LoadedTextureFormat.Rgba32,
            mipChain: false,
            linear: true) {
            Name = "RimLightDistGrid",
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };

        _skyOpen = new bool[cellCount];
        _wallSkyLit = new bool[cellCount];
        _blockLight = new bool[cellCount];
        _skyLight = new float[cellCount];
        _skyLightScratch = new float[cellCount];
        _wallDist = new float[cellCount];
        _casterDist = new float[cellCount];
        _wallSafeDist = new float[cellCount];
        _pixels = new Color32[cellCount];
        _distPixels = new Color32[cellCount];
    }

    private void DisposeGridTexture() {
        if (_gridTexture != null) {
            if (_boundGridTexture == _gridTexture) {
                GlobalShaderState.SetTexture(WorldGridPropId, Texture2D.whiteTexture);
                _boundGridTexture = null;
            }

            _gridTexture.Dispose();
            _gridTexture = null;
        }

        if (_distTexture != null) {
            if (_boundDistTexture == _distTexture) {
                GlobalShaderState.SetTexture(DistGridPropId, Texture2D.whiteTexture);
                _boundDistTexture = null;
            }

            _distTexture.Dispose();
            _distTexture = null;
        }
    }
}