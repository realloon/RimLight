using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RimWorld;
using Unity.Collections;
using Verse;
using Verse.Glow;
using Waylith.Math;
using Waylith.Rendering;

namespace RimLight.Rendering;

[StructLayout(LayoutKind.Sequential)]
internal struct ProjectileLightGpu {
    public float PosX;
    public float PosZ;
    public float Radius;
    public float Pad0;
    public float R;
    public float G;
    public float B;
    public float Pad1;
}

public sealed class RimLightMapComponent(Map map) : MapComponent(map), IDisposable {
    private enum GridDirtyState {
        Clean,
        Bounded,
        Unbounded
    }

    private readonly record struct LightReach(int X, int Z, float ReachSq);

    private const float MaxSafeDist = 63.75f;
    private const float DistQuantScale = 4f;
    private const float CellMargin = 1.42f;
    private const float MaxEmissiveHdr = 16f;
    private const int SkyBounceSteps = 10;
    private const float SkyCardinalDecay = 0.80f;

    private const float SkyDiagonalDecay = 0.70f;
    internal const float DoorFadeDurationSec = 0.24f;

    // Late-game multi-Centipede charge blaster bursts easily exceed 16-64 simultaneous projectiles.
    internal const int MaxDynamicLights = 256;

    private static readonly int WorldGridPropId = ShaderPropertyId.GetOrCreate("_RimLightWorldGrid");
    private static readonly int PrevWorldGridPropId = ShaderPropertyId.GetOrCreate("_RimLightPrevWorldGrid");
    private static readonly int DistGridPropId = ShaderPropertyId.GetOrCreate("_RimLightDistGrid");
    private static readonly int LightingPropId = ShaderPropertyId.GetOrCreate("_RimLightLighting");
    private static readonly int EnvPropId = ShaderPropertyId.GetOrCreate("_RimLightEnv");
    private static readonly int PointPropId = ShaderPropertyId.GetOrCreate("_RimLightPoint");
    private static readonly int SunPropId = ShaderPropertyId.GetOrCreate("_RimLightSun");
    private static readonly int SunStylePropId = ShaderPropertyId.GetOrCreate("_RimLightSunStyle");
    private static readonly int CastVectPropId = ShaderPropertyId.GetOrCreate("_CastVect");

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lights")]
    private static extern ref NativeList<GlowLight> GetGlowLights(GlowGrid grid);

    private static Texture2D? _boundGridTexture;
    private static Texture2D? _boundPrevGridTexture;
    private static Texture2D? _boundDistTexture;

    private Texture2D? _gridTexture;
    private Texture2D? _prevGridTexture;
    private Texture2D? _distTexture;
    private Texture2D? _emissiveTexture;
    private Texture2D? _waterTexture;
    private bool _waterGridDirty = true;
    private bool _distGridDirty = true;
    private float _groundWetness;
    private bool _wetnessInitialized;
    private int _snowRefreshTicks;
    private float _lastTotalSnow;
    private float _skyFadeProgress = 1f;
    private bool _skyFadeStartedThisFrame;
    private GridDirtyState _gridDirtyState;
    private int _fullDirtyMinX;
    private int _fullDirtyMinZ;
    private int _fullDirtyMaxX;
    private int _fullDirtyMaxZ;
    private readonly List<IntVec3> _dirtyDoorCells = [];
    private bool _eventsSubscribed;

    private bool[] _skyOpen = [];
    private bool[] _blockLight = [];
    private float[] _skyLightRaw = [];
    private float[] _skyLightScratch = [];
    private float[] _casterDist = [];
    private Color32[] _pixels = [];
    private Color32[] _distPixels = [];
    private float[] _emissiveAccum = [];
    private Color32[] _emissivePixels = [];
    private int[] _emissiveStamp = [];
    private int _emissiveFrameStamp;
    private List<int> _prevLitCells = [];
    private List<int> _curLitCells = [];
    private readonly List<LightReach> _activeLightBounds = [];
    private byte[] _waterDepthRaw = [];
    private Color32[] _waterPixels = [];
    private readonly ProjectileLightGpu[] _dynamicLights = new ProjectileLightGpu[MaxDynamicLights];
    private readonly float[] _dynamicLightDistSq = new float[MaxDynamicLights];
    private bool _emissiveUploaded;
    private bool _hasStaticLights;
    private bool _giWindowInit;

    internal Texture2D? WorldGridTexture => _gridTexture;
    internal Texture2D? EmissiveGridTexture => _emissiveTexture;
    internal Texture2D? WaterGridTexture => _waterTexture;
    internal bool HasWater { get; private set; }
    internal float GroundWetness => _groundWetness;
    internal ReadOnlySpan<ProjectileLightGpu> ActiveDynamicLights => _dynamicLights.AsSpan(0, DynamicLightCount);
    internal int DynamicLightCount { get; private set; }
    internal int WorldGridVersion { get; private set; }
    internal int DoorClosedVersion { get; private set; }
    internal int EmissiveGridVersion { get; private set; }
    internal float GiOriginX { get; private set; }
    internal float GiOriginZ { get; private set; }
    internal float GiSpanX { get; private set; }
    internal float GiSpanZ { get; private set; }
    internal int GiCascadeW { get; private set; } = 512;
    internal int GiCascadeH { get; private set; } = 512;
    internal bool GiWindowReady { get; private set; }

    public override void FinalizeInit() {
        base.FinalizeInit();
        if (!_wetnessInitialized) {
            _groundWetness = ComputeTargetWetness();
            _wetnessInitialized = true;
        }

        if (_eventsSubscribed) {
            return;
        }

        map.events.BuildingSpawned += OnBuildingChanged;
        map.events.BuildingDespawned += OnBuildingChanged;
        map.events.DoorOpened += OnDoorStateChanged;
        map.events.DoorClosed += OnDoorStateChanged;
        map.events.RoofChanged += OnRoofChanged;
        map.events.TerrainChanged += OnTerrainChanged;
        map.events.CellFogChanged += OnCellFogChanged;
        map.events.MapFogged += OnMapFogged;
        _eventsSubscribed = true;
    }

    public override void ExposeData() {
        base.ExposeData();
        Scribe_Values.Look(ref _groundWetness, "groundWetness");
        if (Scribe.mode == LoadSaveMode.PostLoadInit && _groundWetness > 0f) {
            _wetnessInitialized = true;
        }
    }

    public override void MapComponentTick() {
        var target = ComputeTargetWetness();
        if (target > 0f) {
            _groundWetness = _groundWetness < target
                ? MathF.Min(target, _groundWetness + 0.0014f)
                : MathF.Max(target, _groundWetness - 0.0004f);
        } else if (_groundWetness > 0f) {
            // Dry gently over ~1.4 game hours after rain stops.
            _groundWetness = MathF.Max(0f, _groundWetness - 0.00028f);
        }

        // Poll O(1) TotalDepth so snowmelt and manual clearing refresh the wetness mask too.
        if (++_snowRefreshTicks >= 60) {
            _snowRefreshTicks = 0;
            if (MathF.Abs(map.snowGrid.TotalDepth - _lastTotalSnow) > 0.1f) {
                _waterGridDirty = true;
            }
        }
    }

    private float ComputeTargetWetness() {
        var rainRate = map.weatherManager.RainRate;
        var snowRate = map.weatherManager.SnowRate;
        return rainRate > 0.01f && rainRate >= snowRate && map.mapTemperature.OutdoorTemp > -1f
            ? Math.Clamp(rainRate * 1.5f, 0f, 1f)
            : 0f;
    }

    internal void MarkWorldGridDirty() => _gridDirtyState = GridDirtyState.Unbounded;

    internal static float AdvanceDoorFade(float progress) {
        var rate = Math.Clamp(Find.TickManager.TickRateMultiplier, 0.5f, 2.5f);
        var dt = MathF.Min(UnityEngine.Time.unscaledDeltaTime, 0.05f);
        return MathF.Min(1f, progress + dt * rate / DoorFadeDurationSec);
    }

    internal static float SmoothDoorFade(float progress) =>
        progress >= 1f ? 1f : progress * progress * (3f - 2f * progress);

    // Always-passable doors (e.g. Odyssey VacBarrier) keep Open == false while FreePassage == true.
    private static bool IsOpenDoor(Building? edifice) =>
        edifice is Building_Door { Open: true } or Building_Door { FreePassage: true };

    private static void ClassifyCellOptics(
        Building? edifice,
        RoofDef? roof,
        out bool blockLight,
        out byte blockG,
        out byte sunHeightA) {
        var openDoor = IsOpenDoor(edifice);
        blockLight = !openDoor && edifice?.def.blockLight == true;
        // G: 0 = open air/open door, 180 = closed door (still > 0.5 opaque), 255 = solid wall/rock
        blockG = blockLight
            ? edifice is Building_Door ? (byte)180 : (byte)255
            : (byte)0;
        var sunHeight = roof != null
            ? 1f
            : openDoor
                ? 0f
                : edifice?.def.staticSunShadowHeight ?? 0f;
        sunHeightA = (byte)Math.Clamp((int)MathF.Round(sunHeight * 255f), 0, 255);
    }

    public void RebuildWorldGrid() {
        var initialBuild = _gridTexture == null;
        var affectsGi = initialBuild
                        || _gridDirtyState == GridDirtyState.Unbounded
                        || IntersectsGiWindow(_fullDirtyMinX, _fullDirtyMinZ, _fullDirtyMaxX, _fullDirtyMaxZ);

        _gridDirtyState = GridDirtyState.Clean;
        _dirtyDoorCells.Clear();

        var width = map.Size.x;
        var height = map.Size.z;
        var cellCount = width * height;

        EnsureGridBuffers(width, height, cellCount);

        var roofGrid = map.roofGrid;
        var edifices = map.edificeGrid.InnerArray;

        for (var i = 0; i < cellCount; i++) {
            var roof = roofGrid.RoofAt(i);
            var edifice = edifices[i];
            var skyOpen = roof == null;
            ClassifyCellOptics(edifice, roof, out var blockLight, out var g, out var a);

            _skyOpen[i] = skyOpen;
            _blockLight[i] = blockLight;
            _skyLightRaw[i] = skyOpen ? 1f : 0f;
            _pixels[i] = new Color32((byte)(skyOpen ? 255 : 0), g, 0, a);
        }

        // Light exterior wall/rock tops touching unroofed sky.
        for (var z = 0; z < height; z++) {
            var row = z * width;
            for (var x = 0; x < width; x++) {
                var idx = row + x;
                if (_skyOpen[idx] || !_blockLight[idx]) {
                    continue;
                }

                var edifice = edifices[idx];
                if (edifice is null or Building_Door) {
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

                if (touchesOpenSky) {
                    var p = _pixels[idx];
                    _pixels[idx] = new Color32(255, p.g, p.b, p.a);
                }
            }
        }

        PropagateSkyLightRegion(0, 0, width - 1, height - 1, width, height, fullMap: true);
        SmoothSkyLightRegion(0, 0, width - 1, height - 1, width, height);

        _skyFadeProgress = 1f;
        _skyFadeStartedThisFrame = false;
        _gridTexture!.SetPixels32(_pixels);
        _gridTexture.Apply(updateMipmaps: false);
        _distGridDirty = true;

        if (affectsGi) {
            WorldGridVersion++;
        }
    }

    // Incremental door path: interior doors touch 1 cell; exterior doors update a +/-10 tile sky patch.
    private void ApplyDirtyDoors() {
        var width = map.Size.x;
        var height = map.Size.z;
        var roofGrid = map.roofGrid;
        var edifices = map.edificeGrid.InnerArray;

        var anyChanged = false;
        var anyInGiWindow = false;
        var anyDoorClosed = false;
        var anyDoorClosedInGiWindow = false;
        var needsDistRebuild = false;
        var hasSkyDirty = false;
        var skyMinX = width;
        var skyMinZ = height;
        var skyMaxX = -1;
        var skyMaxZ = -1;

        for (var i = 0; i < _dirtyDoorCells.Count; i++) {
            var cell = _dirtyDoorCells[i];
            var x = cell.x;
            var z = cell.z;
            if ((uint)x >= (uint)width || (uint)z >= (uint)height) {
                continue;
            }

            var idx = z * width + x;
            ClassifyCellOptics(edifices[idx], roofGrid.RoofAt(idx), out var newBlock, out var newG, out var newA);

            var oldPixel = _pixels[idx];
            if (newBlock == _blockLight[idx] && newG == oldPixel.g && newA == oldPixel.a) {
                continue;
            }

            var closedNow = !_blockLight[idx] && newBlock;
            anyChanged = true;
            if (closedNow) {
                anyDoorClosed = true;
            }

            if (IntersectsGiWindow(x, z, x, z) && DoorAffectsPointLights(x, z)) {
                anyInGiWindow = true;
                if (closedNow) {
                    anyDoorClosedInGiWindow = true;
                }
            }

            _blockLight[idx] = newBlock;
            _pixels[idx] = new Color32(oldPixel.r, newG, oldPixel.b, newA);

            if (newA != oldPixel.a) {
                needsDistRebuild = true;
            }

            if (HasSkyLightNearby(x, z, width, height)) {
                hasSkyDirty = true;
                if (x < skyMinX) {
                    skyMinX = x;
                }

                if (x > skyMaxX) {
                    skyMaxX = x;
                }

                if (z < skyMinZ) {
                    skyMinZ = z;
                }

                if (z > skyMaxZ) {
                    skyMaxZ = z;
                }
            }
        }

        _dirtyDoorCells.Clear();
        if (!anyChanged) {
            return;
        }

        if (hasSkyDirty) {
            var pMinX = Math.Max(0, skyMinX - SkyBounceSteps);
            var pMinZ = Math.Max(0, skyMinZ - SkyBounceSteps);
            var pMaxX = Math.Min(width - 1, skyMaxX + SkyBounceSteps);
            var pMaxZ = Math.Min(height - 1, skyMaxZ + SkyBounceSteps);

            for (var z = pMinZ; z <= pMaxZ; z++) {
                var row = z * width;
                for (var x = pMinX; x <= pMaxX; x++) {
                    var idx = row + x;
                    _skyLightRaw[idx] = _skyOpen[idx] ? 1f : 0f;
                }
            }

            PropagateSkyLightRegion(pMinX, pMinZ, pMaxX, pMaxZ, width, height, fullMap: false);

            var sMinX = Math.Max(0, pMinX - 1);
            var sMinZ = Math.Max(0, pMinZ - 1);
            var sMaxX = Math.Min(width - 1, pMaxX + 1);
            var sMaxZ = Math.Min(height - 1, pMaxZ + 1);
            SmoothSkyLightRegion(sMinX, sMinZ, sMaxX, sMaxZ, width, height);
        }

        // Swap double-buffer on exterior door close so LightOverlay can fade pre-close sky spill with zero extra Apply().
        if (anyDoorClosed && hasSkyDirty && _prevGridTexture != null) {
            (_prevGridTexture, _gridTexture) = (_gridTexture, _prevGridTexture);
            _skyFadeProgress = 0f;
            _skyFadeStartedThisFrame = true;
        }

        _gridTexture!.SetPixels32(_pixels);
        _gridTexture.Apply(updateMipmaps: false);

        if (needsDistRebuild) {
            _distGridDirty = true;
        }

        if (anyInGiWindow) {
            WorldGridVersion++;
        }

        if (anyDoorClosedInGiWindow) {
            DoorClosedVersion++;
        }
    }

    private bool HasSkyLightNearby(int x, int z, int width, int height) {
        var zMin = Math.Max(0, z - 1);
        var zMax = Math.Min(height - 1, z + 1);
        var xMin = Math.Max(0, x - 1);
        var xMax = Math.Min(width - 1, x + 1);

        for (var nz = zMin; nz <= zMax; nz++) {
            var row = nz * width;
            for (var nx = xMin; nx <= xMax; nx++) {
                var idx = row + nx;
                if (_skyOpen[idx] || _skyLightRaw[idx] > 0.001f) {
                    return true;
                }
            }
        }

        return false;
    }

    private void PropagateSkyLightRegion(int x0, int z0, int x1, int z1, int width, int height, bool fullMap) {
        for (var pass = 0; pass < SkyBounceSteps; pass++) {
            for (var z = z0; z <= z1; z++) {
                var row = z * width;
                for (var x = x0; x <= x1; x++) {
                    var idx = row + x;
                    if (_skyOpen[idx]) {
                        _skyLightScratch[idx] = 1f;
                        continue;
                    }

                    if (_blockLight[idx]) {
                        _skyLightScratch[idx] = 0f;
                        continue;
                    }

                    var best = _skyLightRaw[idx];
                    var openLeft = x > 0 && !_blockLight[idx - 1];
                    var openRight = x + 1 < width && !_blockLight[idx + 1];
                    var openDown = z > 0 && !_blockLight[idx - width];
                    var openUp = z + 1 < height && !_blockLight[idx + width];

                    if (openLeft) {
                        best = MathF.Max(best, _skyLightRaw[idx - 1] * SkyCardinalDecay);
                    }

                    if (openRight) {
                        best = MathF.Max(best, _skyLightRaw[idx + 1] * SkyCardinalDecay);
                    }

                    if (openDown) {
                        best = MathF.Max(best, _skyLightRaw[idx - width] * SkyCardinalDecay);
                    }

                    if (openUp) {
                        best = MathF.Max(best, _skyLightRaw[idx + width] * SkyCardinalDecay);
                    }

                    // Gate diagonal bounce on both adjacent cardinals to prevent wall-corner leaks.
                    if (openLeft && openDown && !_blockLight[idx - width - 1]) {
                        best = MathF.Max(best, _skyLightRaw[idx - width - 1] * SkyDiagonalDecay);
                    }

                    if (openRight && openDown && !_blockLight[idx - width + 1]) {
                        best = MathF.Max(best, _skyLightRaw[idx - width + 1] * SkyDiagonalDecay);
                    }

                    if (openLeft && openUp && !_blockLight[idx + width - 1]) {
                        best = MathF.Max(best, _skyLightRaw[idx + width - 1] * SkyDiagonalDecay);
                    }

                    if (openRight && openUp && !_blockLight[idx + width + 1]) {
                        best = MathF.Max(best, _skyLightRaw[idx + width + 1] * SkyDiagonalDecay);
                    }

                    _skyLightScratch[idx] = best;
                }
            }

            if (fullMap) {
                (_skyLightRaw, _skyLightScratch) = (_skyLightScratch, _skyLightRaw);
            } else {
                // Copy back only the dirty patch so distant doorways' sky spill stays intact in _skyLightRaw.
                var spanLen = x1 - x0 + 1;
                for (var z = z0; z <= z1; z++) {
                    var start = z * width + x0;
                    _skyLightScratch.AsSpan(start, spanLen).CopyTo(_skyLightRaw.AsSpan(start, spanLen));
                }
            }
        }
    }

    private void SmoothSkyLightRegion(int x0, int z0, int x1, int z1, int width, int height) {
        for (var z = z0; z <= z1; z++) {
            var row = z * width;
            for (var x = x0; x <= x1; x++) {
                var idx = row + x;
                float smoothed;
                if (_skyOpen[idx]) {
                    smoothed = 1f;
                } else if (_blockLight[idx]) {
                    smoothed = 0f;
                } else {
                    var sum = 0f;
                    var weight = 0f;
                    var openLeft = x > 0 && !_blockLight[idx - 1];
                    var openRight = x + 1 < width && !_blockLight[idx + 1];
                    var openDown = z > 0 && !_blockLight[idx - width];
                    var openUp = z + 1 < height && !_blockLight[idx + width];

                    if (openLeft) {
                        sum += _skyLightRaw[idx - 1];
                        weight += 1f;
                    }

                    if (openRight) {
                        sum += _skyLightRaw[idx + 1];
                        weight += 1f;
                    }

                    if (openDown) {
                        sum += _skyLightRaw[idx - width];
                        weight += 1f;
                    }

                    if (openUp) {
                        sum += _skyLightRaw[idx + width];
                        weight += 1f;
                    }

                    if (openLeft && openDown && !_blockLight[idx - width - 1]) {
                        sum += _skyLightRaw[idx - width - 1] * 0.5f;
                        weight += 0.5f;
                    }

                    if (openRight && openDown && !_blockLight[idx - width + 1]) {
                        sum += _skyLightRaw[idx - width + 1] * 0.5f;
                        weight += 0.5f;
                    }

                    if (openLeft && openUp && !_blockLight[idx + width - 1]) {
                        sum += _skyLightRaw[idx + width - 1] * 0.5f;
                        weight += 0.5f;
                    }

                    if (openRight && openUp && !_blockLight[idx + width + 1]) {
                        sum += _skyLightRaw[idx + width + 1] * 0.5f;
                        weight += 0.5f;
                    }

                    smoothed = weight > 0f
                        ? _skyLightRaw[idx] * 0.5f + sum / weight * 0.5f
                        : _skyLightRaw[idx];
                }

                var old = _pixels[idx];
                var b = (byte)Math.Clamp((int)MathF.Round(smoothed * 255f), 0, 255);
                _pixels[idx] = new Color32(old.r, old.g, b, old.a);
            }
        }
    }

    private void RebuildDistGrid(int width, int height, int cellCount) {
        _distGridDirty = false;
        const float initDist = MaxSafeDist + CellMargin;
        for (var i = 0; i < cellCount; i++) {
            _casterDist[i] = _pixels[i].a > 0 ? 0f : initDist;
        }

        ComputeDistanceField(_casterDist, width, height);

        for (var i = 0; i < cellCount; i++) {
            var safeCaster = MathF.Max(0f, _casterDist[i] - CellMargin);
            var casterQuant = (byte)Math.Clamp((int)MathF.Floor(safeCaster * DistQuantScale), 0, 255);
            _distPixels[i] = new Color32(casterQuant, 0, 0, 255);
        }

        _distTexture!.SetPixels32(_distPixels);
        _distTexture.Apply(updateMipmaps: false);
    }

    public void PublishShaderGlobals() {
        var s = RimLightMod.Settings;
        var takeover = s.Enabled && s.LightingEnabled;
        var useRc = takeover && s.PointLightsEnabled;
        var needWetness = s.Enabled
                          && s.RainWetnessEnabled
                          && s.RainWetnessStrength > 0.001f
                          && _groundWetness > 0.001f;
        var needWorldGrid = takeover || needWetness;
        var needWaterGrid = useRc || needWetness;
        var needDistGrid = takeover && s.SkyLightEnabled && s.SunShadowsEnabled && map.Biome?.disableShadows != true;

        if (useRc) {
            UpdateRadianceWindow();
        }

        if (needWorldGrid) {
            if (_gridDirtyState != GridDirtyState.Clean || _gridTexture == null) {
                RebuildWorldGrid();
            } else if (_dirtyDoorCells.Count > 0) {
                ApplyDirtyDoors();
            }
        } else if (_dirtyDoorCells.Count > 0) {
            // Avoid unbounded list growth while lighting/wetness are disabled; rebuild once when re-enabled.
            MarkWorldGridDirty();
            _dirtyDoorCells.Clear();
        }

        if (needDistGrid && _distGridDirty && _gridTexture != null) {
            RebuildDistGrid(map.Size.x, map.Size.z, map.Size.x * map.Size.z);
        }

        if (needWaterGrid && (_waterGridDirty || _waterTexture == null)) {
            RebuildWaterGrid();
        }

        if (needWorldGrid && _gridTexture != null) {
            if (_boundGridTexture != _gridTexture) {
                GlobalShaderState.SetTexture(WorldGridPropId, _gridTexture);
                _boundGridTexture = _gridTexture;
            }

            if (_skyFadeStartedThisFrame) {
                _skyFadeStartedThisFrame = false;
            } else if (_skyFadeProgress < 1f && !Find.TickManager.Paused) {
                _skyFadeProgress = AdvanceDoorFade(_skyFadeProgress);
            }

            var prevGridToBind = _skyFadeProgress < 1f && _prevGridTexture?.GpuResource != null
                ? _prevGridTexture
                : _gridTexture;
            if (_boundPrevGridTexture != prevGridToBind) {
                GlobalShaderState.SetTexture(PrevWorldGridPropId, prevGridToBind);
                _boundPrevGridTexture = prevGridToBind;
            }

            if (needDistGrid && _distTexture != null && _boundDistTexture != _distTexture) {
                GlobalShaderState.SetTexture(DistGridPropId, _distTexture);
                _boundDistTexture = _distTexture;
            }
        }

        if (useRc && _gridTexture != null) {
            UpdateEmissiveGrid(s.PointLightRadiusScale, s.PointLightIntensity);
            if (s.ProjectileLightsEnabled) {
                CollectDynamicLights(s.PointLightRadiusScale);
            } else {
                DynamicLightCount = 0;
            }

            if (!_hasStaticLights && DynamicLightCount == 0) {
                GiWindowReady = false;
            }
        } else {
            GiWindowReady = false;
            DynamicLightCount = 0;
        }

        var skyFadeT = SmoothDoorFade(_skyFadeProgress);

        GlobalShaderState.SetVector(LightingPropId,
            new Vector4(takeover ? 1f : 0f, s.SkyLightEnabled ? 1f : 0f, s.SkyLightIntensity, s.NightDarkness));
        GlobalShaderState.SetVector(EnvPropId, new Vector4(s.IndoorAmbient, map.skyManager.CurSkyGlow, skyFadeT, 0f));
        GlobalShaderState.SetVector(PointPropId, new Vector4(
            useRc ? 1f : 0f,
            s.PointLightIntensity,
            s.PointLightRadiusScale,
            GiWindowReady ? 1f : 0f));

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
            map.events.BuildingSpawned -= OnBuildingChanged;
            map.events.BuildingDespawned -= OnBuildingChanged;
            map.events.DoorOpened -= OnDoorStateChanged;
            map.events.DoorClosed -= OnDoorStateChanged;
            map.events.RoofChanged -= OnRoofChanged;
            map.events.TerrainChanged -= OnTerrainChanged;
            map.events.CellFogChanged -= OnCellFogChanged;
            map.events.MapFogged -= OnMapFogged;
            _eventsSubscribed = false;
        }

        DisposeGridTexture();
    }

    private void OnTerrainChanged(IntVec3 _) => _waterGridDirty = true;

    private void OnCellFogChanged(IntVec3 _, bool __) => _waterGridDirty = true;

    private void OnMapFogged() => _waterGridDirty = true;

    private void RebuildWaterGrid() {
        _waterGridDirty = false;
        var width = map.Size.x;
        var height = map.Size.z;
        var cellCount = width * height;
        EnsureGridBuffers(width, height, cellCount);

        var terrainGrid = map.terrainGrid;
        var fogGrid = map.fogGrid;
        var snowGrid = map.snowGrid;
        _lastTotalSnow = snowGrid.TotalDepth;
        var hasWater = false;

        for (var i = 0; i < cellCount; i++) {
            var terrain = terrainGrid.TerrainAt(i);
            if (fogGrid.IsFogged(i) || terrain == null) {
                _waterDepthRaw[i] = 0;
                _waterPixels[i] = new Color32(0, 0, 0, 255);
                continue;
            }

            // Filter by waterDepthMaterial so Marsh (tagged Water, land-shaded) is excluded.
            if (terrain.waterDepthMaterial != null) {
                var depth = terrain.passability == Traversability.Impassable
                    ? (byte)255
                    : terrain.pathCost >= 40
                        ? (byte)184
                        : (byte)112;
                _waterDepthRaw[i] = depth;
                hasWater = true;
            } else {
                _waterDepthRaw[i] = 0;
                // Deep snow stays dry/matte; constructed floors darken slightly less than porous soil
                var wetSurface = snowGrid.GetDepth(map.cellIndices.IndexToCell(i)) > 0.25f
                    ? (byte)0
                    : terrain.natural
                        ? (byte)175
                        : (byte)255;
                _waterPixels[i] = new Color32(0, 0, wetSurface, 255);
            }
        }

        HasWater = hasWater;

        if (hasWater) {
            for (var z = 0; z < height; z++) {
                var row = z * width;
                for (var x = 0; x < width; x++) {
                    var idx = row + x;
                    var depth = _waterDepthRaw[idx];
                    if (depth == 0) {
                        continue;
                    }

                    var sum = 4;
                    var wTotal = 4;
                    for (var dz = -1; dz <= 1; dz++) {
                        var nz = z + dz;
                        if ((uint)nz >= (uint)height) {
                            continue;
                        }

                        var nRow = nz * width;
                        for (var dx = -1; dx <= 1; dx++) {
                            if (dx == 0 && dz == 0) {
                                continue;
                            }

                            var nx = x + dx;
                            if ((uint)nx >= (uint)width) {
                                continue;
                            }

                            var weight = dx == 0 || dz == 0 ? 2 : 1;
                            wTotal += weight;
                            if (_waterDepthRaw[nRow + nx] > 0) {
                                sum += weight;
                            }
                        }
                    }

                    var smoothMask = (byte)Math.Clamp(sum * 255 / wTotal, 0, 255);
                    _waterPixels[idx] = new Color32(depth, smoothMask, 0, 255);
                }
            }
        }

        _waterTexture!.SetPixels32(_waterPixels);
        _waterTexture.Apply(updateMipmaps: false);
    }

    private void OnBuildingChanged(Building building) {
        if (building.def.blockLight || building.def.staticSunShadowHeight > 0f || building is Building_Door) {
            MarkFullGridDirty(building.OccupiedRect());
        }
    }

    private void OnDoorStateChanged(Building_Door door) {
        if (_gridDirtyState != GridDirtyState.Clean || _gridTexture == null) {
            return;
        }

        foreach (var cell in door.OccupiedRect()) {
            _dirtyDoorCells.Add(cell);
        }
    }

    private void OnRoofChanged(IntVec3 cell) => MarkFullGridDirty(CellRect.SingleCell(cell));

    private void MarkFullGridDirty(CellRect rect) {
        if (_gridDirtyState == GridDirtyState.Unbounded) {
            return;
        }

        if (_gridDirtyState == GridDirtyState.Clean) {
            _gridDirtyState = GridDirtyState.Bounded;
            _fullDirtyMinX = rect.minX;
            _fullDirtyMinZ = rect.minZ;
            _fullDirtyMaxX = rect.maxX;
            _fullDirtyMaxZ = rect.maxZ;
            return;
        }

        if (rect.minX < _fullDirtyMinX) {
            _fullDirtyMinX = rect.minX;
        }

        if (rect.minZ < _fullDirtyMinZ) {
            _fullDirtyMinZ = rect.minZ;
        }

        if (rect.maxX > _fullDirtyMaxX) {
            _fullDirtyMaxX = rect.maxX;
        }

        if (rect.maxZ > _fullDirtyMaxZ) {
            _fullDirtyMaxZ = rect.maxZ;
        }
    }

    private bool DoorAffectsPointLights(int x, int z) {
        if (!_emissiveUploaded || DynamicLightCount > 0) {
            return true;
        }

        for (var i = 0; i < _activeLightBounds.Count; i++) {
            var light = _activeLightBounds[i];
            var dx = x - light.X;
            var dz = z - light.Z;
            if (dx * dx + dz * dz <= light.ReachSq) {
                return true;
            }
        }

        return false;
    }

    private bool IntersectsGiWindow(int minX, int minZ, int maxX, int maxZ) =>
        !_giWindowInit
        || (maxX + 1 >= GiOriginX - 1f
            && minX <= GiOriginX + GiSpanX + 1f
            && maxZ + 1 >= GiOriginZ - 1f
            && minZ <= GiOriginZ + GiSpanZ + 1f);

    private void UpdateRadianceWindow() {
        var baseSize = RimLightMod.Settings.GiQuality switch {
            RimLightGiQuality.Performance => 256,
            RimLightGiQuality.Ultra => 1024,
            _ => 512
        };
        var view = Find.CameraDriver.CurrentViewRect;
        var viewW = Math.Max(view.Width, 1);
        var viewH = Math.Max(view.Height, 1);

        // Aspect-matched power-of-2 cascades keep texelWorld isotropic while halving GPU work on widescreen.
        var (nextCascadeW, nextCascadeH) = PickCascadeResolution(viewW, viewH, baseSize);

        var effectiveSpan = MathF.Max(
            viewW * (baseSize / (float)nextCascadeW),
            viewH * (baseSize / (float)nextCascadeH));
        var prevMajorSpan = MathF.Max(GiSpanX, GiSpanZ);

        // 4-tier span (64/96/128/256) with hysteresis to prevent zoom-boundary thrashing.
        float nextMajorSpan;
        if (!_giWindowInit) {
            nextMajorSpan = effectiveSpan <= 50f ? 64f :
                effectiveSpan <= 78f ? 96f :
                effectiveSpan <= 108f ? 128f : 256f;
        } else if (prevMajorSpan <= 64f) {
            nextMajorSpan = effectiveSpan <= 54f ? 64f :
                effectiveSpan <= 78f ? 96f :
                effectiveSpan <= 108f ? 128f : 256f;
        } else if (prevMajorSpan <= 96f) {
            nextMajorSpan = effectiveSpan < 46f ? 64f :
                effectiveSpan <= 82f ? 96f :
                effectiveSpan <= 108f ? 128f : 256f;
        } else if (prevMajorSpan <= 128f) {
            nextMajorSpan = effectiveSpan < 46f ? 64f : effectiveSpan < 74f ? 96f : effectiveSpan <= 112f ? 128f : 256f;
        } else {
            nextMajorSpan = effectiveSpan < 46f ? 64f : effectiveSpan < 74f ? 96f : effectiveSpan < 104f ? 128f : 256f;
        }

        var nextSpanX = nextMajorSpan * (nextCascadeW / (float)baseSize);
        var nextSpanZ = nextMajorSpan * (nextCascadeH / (float)baseSize);

        // Keep probeWorld <= 1.0 tile so 1-tile walls are never skipped (promotes Performance 256 -> 512 at 256-tile span).
        if (baseSize < 512 && nextMajorSpan > 128f) {
            nextCascadeW *= 2;
            nextCascadeH *= 2;
        }

        var shapeChanged = !_giWindowInit
                           || nextCascadeW != GiCascadeW
                           || nextCascadeH != GiCascadeH
                           || MathF.Abs(nextSpanX - GiSpanX) > 0.5f
                           || MathF.Abs(nextSpanZ - GiSpanZ) > 0.5f;

        var slackX = MathF.Max(0f, nextSpanX - viewW);
        var slackZ = MathF.Max(0f, nextSpanZ - viewH);
        var marginX = MathF.Min(nextSpanX * 0.14f, slackX * 0.35f);
        var marginZ = MathF.Min(nextSpanZ * 0.14f, slackZ * 0.35f);
        var needsRecenter = shapeChanged
                            || view.minX < GiOriginX + marginX
                            || view.maxX + 1 > GiOriginX + nextSpanX - marginX
                            || view.minZ < GiOriginZ + marginZ
                            || view.maxZ + 1 > GiOriginZ + nextSpanZ - marginZ;

        if (needsRecenter) {
            var centerX = (view.minX + view.maxX + 1) * 0.5f;
            var centerZ = (view.minZ + view.maxZ + 1) * 0.5f;
            // Top cascade probe spacing is nextMajorSpan / 16 on BOTH axes across all quality tiers (256/4, 512/5, 1024/6).
            var snap = nextMajorSpan / 16f;
            GiOriginX = MathF.Round((centerX - nextSpanX * 0.5f) / snap) * snap;
            GiOriginZ = MathF.Round((centerZ - nextSpanZ * 0.5f) / snap) * snap;
            GiSpanX = nextSpanX;
            GiSpanZ = nextSpanZ;
            GiCascadeW = nextCascadeW;
            GiCascadeH = nextCascadeH;
            _giWindowInit = true;
        }

        GiWindowReady = true;
    }

    private (int Width, int Height) PickCascadeResolution(int viewW, int viewH, int baseSize) {
        var half = baseSize / 2;
        if (!_giWindowInit) {
            return viewW >= viewH * 1.35f ? (baseSize, half)
                : viewH >= viewW * 1.35f ? (half, baseSize)
                : (baseSize, baseSize);
        }

        if (GiCascadeW > GiCascadeH) {
            return viewH >= viewW * 1.35f ? (half, baseSize)
                : viewW < viewH * 1.25f ? (baseSize, baseSize)
                : (baseSize, half);
        }

        if (GiCascadeH > GiCascadeW) {
            return viewW >= viewH * 1.35f ? (baseSize, half)
                : viewH < viewW * 1.25f ? (baseSize, baseSize)
                : (half, baseSize);
        }

        return viewW >= viewH * 1.35f ? (baseSize, half)
            : viewH >= viewW * 1.35f ? (half, baseSize)
            : (baseSize, baseSize);
    }

    private void UpdateEmissiveGrid(float radiusScale, float pointIntensity) {
        var width = map.Size.x;
        var height = map.Size.z;
        var cellCount = width * height;
        if (_emissiveTexture == null || _emissivePixels.Length != cellCount) {
            return;
        }

        var lights = GetGlowLights(map.glowGrid);
        var hasRawLights = lights.IsCreated && lights.Length > 0;
        if (!hasRawLights && _emissiveUploaded && !_hasStaticLights) {
            return;
        }

        if (++_emissiveFrameStamp == 0) {
            Array.Clear(_emissiveStamp);
            _emissiveFrameStamp = 1;
        }

        var stamp = _emissiveFrameStamp;
        _curLitCells.Clear();
        _activeLightBounds.Clear();

        var effectiveScale = MathF.Max(radiusScale, 0.35f);
        var sigmaDecay = 0.065f / effectiveScale;
        var opticalReach = 5.2f / sigmaDecay; // matches MaxOpticalDepth in RimLightRadianceFeature
        var minReach = 20f * effectiveScale;
        var intensityScale = MathF.Max(pointIntensity, 0.5f);

        var cellIndices = map.cellIndices;
        var fogGrid = map.fogGrid;
        if (hasRawLights) {
            for (var i = 0; i < lights.Length; i++) {
                var light = lights[i];
                if (!IsValidLight(in light)) {
                    continue;
                }

                var cellIdx = cellIndices.CellToIndex(light.position);
                if ((uint)cellIdx >= (uint)cellCount || fogGrid.IsFogged(cellIdx)) {
                    continue;
                }

                if (_emissiveStamp[cellIdx] != stamp) {
                    _emissiveStamp[cellIdx] = stamp;
                    _curLitCells.Add(cellIdx);
                }

                var radiusPower = MathF.Pow(MathF.Max(light.glowRadius * radiusScale, 0.5f) / 10f, 1.35f);
                var o = cellIdx * 3;
                _emissiveAccum[o] += light.glowColor.r / 255f * radiusPower;
                _emissiveAccum[o + 1] += light.glowColor.g / 255f * radiusPower;
                _emissiveAccum[o + 2] += light.glowColor.b / 255f * radiusPower;

                // Conservative reach derived from RC's global sigmaDecay (not glowRadius cutoff),
                // scaling with radiusScale and pointIntensity so doors affecting direct or bounce light always wake RC.
                var peakColor = Math.Max(light.glowColor.r, Math.Max(light.glowColor.g, light.glowColor.b)) / 255f;
                var effectivePower = MathF.Min(peakColor * radiusPower, MaxEmissiveHdr) * intensityScale;
                var reach = Math.Clamp(
                    (3.7f + MathF.Log(MathF.Max(effectivePower, 0.05f))) / sigmaDecay,
                    minReach,
                    opticalReach);
                _activeLightBounds.Add(new LightReach(light.position.x, light.position.z, reach * reach));
            }
        }

        var anyChanged = !_emissiveUploaded;
        var changedInGiWindow = !_emissiveUploaded || !_giWindowInit;
        var giMinX = (int)MathF.Floor(GiOriginX - 1f);
        var giMinZ = (int)MathF.Floor(GiOriginZ - 1f);
        var giMaxX = (int)MathF.Ceiling(GiOriginX + GiSpanX + 1f);
        var giMaxZ = (int)MathF.Ceiling(GiOriginZ + GiSpanZ + 1f);

        for (var i = 0; i < _prevLitCells.Count; i++) {
            var idx = _prevLitCells[i];
            if (_emissiveStamp[idx] == stamp) {
                continue;
            }

            if (_emissivePixels[idx].a == 0) {
                continue;
            }

            _emissivePixels[idx] = default;
            anyChanged = true;
            if (!changedInGiWindow) {
                var z = idx / width;
                var x = idx - z * width;
                if (x >= giMinX && x <= giMaxX && z >= giMinZ && z <= giMaxZ) {
                    changedInGiWindow = true;
                }
            }
        }

        const float invMaxHdr = 1f / MaxEmissiveHdr;
        var activeLitCells = 0;
        for (var i = 0; i < _curLitCells.Count; i++) {
            var idx = _curLitCells[i];
            var o = idx * 3;
            var r = _emissiveAccum[o];
            var g = _emissiveAccum[o + 1];
            var b = _emissiveAccum[o + 2];
            _emissiveAccum[o] = 0f;
            _emissiveAccum[o + 1] = 0f;
            _emissiveAccum[o + 2] = 0f;

            Color32 next;
            if (r <= 0.0001f && g <= 0.0001f && b <= 0.0001f) {
                next = default;
            } else {
                activeLitCells++;
                next = new Color32(
                    (byte)Math.Clamp((int)MathF.Round(MathF.Sqrt(MathF.Min(r * invMaxHdr, 1f)) * 255f), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round(MathF.Sqrt(MathF.Min(g * invMaxHdr, 1f)) * 255f), 0, 255),
                    (byte)Math.Clamp((int)MathF.Round(MathF.Sqrt(MathF.Min(b * invMaxHdr, 1f)) * 255f), 0, 255),
                    255);
            }

            var prev = _emissivePixels[idx];
            if (prev.r == next.r && prev.g == next.g && prev.b == next.b && prev.a == next.a) {
                continue;
            }

            _emissivePixels[idx] = next;
            anyChanged = true;
            if (!changedInGiWindow) {
                var z = idx / width;
                var x = idx - z * width;
                if (x >= giMinX && x <= giMaxX && z >= giMinZ && z <= giMaxZ) {
                    changedInGiWindow = true;
                }
            }
        }

        (_prevLitCells, _curLitCells) = (_curLitCells, _prevLitCells);
        _hasStaticLights = activeLitCells > 0;

        if (anyChanged) {
            _emissiveUploaded = true;
            _emissiveTexture.SetPixels32(_emissivePixels);
            _emissiveTexture.Apply(updateMipmaps: false);
            if (changedInGiWindow) {
                EmissiveGridVersion++;
            }
        }
    }

    private void CollectDynamicLights(float radiusScale) {
        var projectiles = map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile);
        if (projectiles.Count == 0 || !_giWindowInit) {
            DynamicLightCount = 0;
            return;
        }

        var winMinX = GiOriginX - 1f;
        var winMinZ = GiOriginZ - 1f;
        var winMaxX = GiOriginX + GiSpanX + 1f;
        var winMaxZ = GiOriginZ + GiSpanZ + 1f;
        var centerX = GiOriginX + GiSpanX * 0.5f;
        var centerZ = GiOriginZ + GiSpanZ * 0.5f;

        var width = map.Size.x;
        var height = map.Size.z;
        var cellCount = width * height;
        var cellIndices = map.cellIndices;
        var fogGrid = map.fogGrid;
        var scalePower = MathF.Pow(MathF.Max(radiusScale, 0.5f), 1.35f);
        var texelWorld = GiSpanX / GiCascadeW;
        // Match static emitter disk radius so dynamic lights satisfy the RC penumbra bound.
        var diskRadius = Math.Clamp(MathF.Max(0.36f, texelWorld * 1.9f), 0.36f, 0.48f);

        var count = 0;
        var farthestIdx = 0;
        var farthestDistSq = -1f;

        for (var i = 0; i < projectiles.Count; i++) {
            if (projectiles[i] is not Projectile projectile) {
                continue;
            }

            var lightExt = projectile.def.GetModExtension<ProjectileLightExtension>();
            if (lightExt == null || lightExt.intensity <= 0.001f) {
                continue;
            }

            var pos = projectile.ExactPosition;
            if (pos.x < winMinX || pos.x > winMaxX || pos.z < winMinZ || pos.z > winMaxZ) {
                continue;
            }

            var cx = (int)MathF.Floor(pos.x);
            var cz = (int)MathF.Floor(pos.z);
            if ((uint)cx >= (uint)width || (uint)cz >= (uint)height) {
                continue;
            }

            var cellIdx = cellIndices.CellToIndex(cx, cz);
            if ((uint)cellIdx >= (uint)cellCount || fogGrid.IsFogged(cellIdx)) {
                continue;
            }

            var dx = pos.x - centerX;
            var dz = pos.z - centerZ;
            var distSq = dx * dx + dz * dz;

            int slot;
            if (count < MaxDynamicLights) {
                slot = count++;
                if (distSq > farthestDistSq) {
                    farthestDistSq = distSq;
                    farthestIdx = slot;
                }
            } else if (distSq < farthestDistSq) {
                slot = farthestIdx;
            } else {
                continue;
            }

            var totalPower = lightExt.intensity * scalePower;
            var col = lightExt.color;
            _dynamicLights[slot] = new ProjectileLightGpu {
                PosX = pos.x,
                PosZ = pos.z,
                Radius = diskRadius,
                R = col.r * totalPower,
                G = col.g * totalPower,
                B = col.b * totalPower
            };
            _dynamicLightDistSq[slot] = distSq;

            if (count == MaxDynamicLights && slot == farthestIdx) {
                farthestDistSq = _dynamicLightDistSq[0];
                farthestIdx = 0;
                for (var j = 1; j < MaxDynamicLights; j++) {
                    if (_dynamicLightDistSq[j] > farthestDistSq) {
                        farthestDistSq = _dynamicLightDistSq[j];
                        farthestIdx = j;
                    }
                }
            }
        }

        DynamicLightCount = count;
    }

    private static bool IsValidLight(in GlowLight light) =>
        light.glowRadius > 0.01f && (light.glowColor.r > 0 || light.glowColor.g > 0 || light.glowColor.b > 0);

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

        _prevGridTexture = new Texture2D(
            width,
            height,
            LoadedTextureFormat.Rgba32,
            mipChain: false,
            linear: true) {
            Name = "RimLightPrevWorldGrid",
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

        _emissiveTexture = new Texture2D(
            width,
            height,
            LoadedTextureFormat.Rgba32,
            mipChain: false,
            linear: true) {
            Name = "RimLightEmissiveGrid",
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Clamp
        };

        _waterTexture = new Texture2D(
            width,
            height,
            LoadedTextureFormat.Rgba32,
            mipChain: false,
            linear: true) {
            Name = "RimLightWaterGrid",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };

        _skyOpen = new bool[cellCount];
        _blockLight = new bool[cellCount];
        _skyLightRaw = new float[cellCount];
        _skyLightScratch = new float[cellCount];
        _casterDist = new float[cellCount];
        _pixels = new Color32[cellCount];
        _distPixels = new Color32[cellCount];
        _emissiveAccum = new float[cellCount * 3];
        _emissivePixels = new Color32[cellCount];
        _emissiveStamp = new int[cellCount];
        _emissiveFrameStamp = 0;
        _prevLitCells.Clear();
        _curLitCells.Clear();
        _activeLightBounds.Clear();
        _waterDepthRaw = new byte[cellCount];
        _waterPixels = new Color32[cellCount];
        _waterGridDirty = true;
        _distGridDirty = true;
        _emissiveUploaded = false;
        _hasStaticLights = false;
    }

    private void DisposeGridTexture() {
        if (_gridTexture != null) {
            if (_boundGridTexture == _gridTexture) {
                GlobalShaderState.SetTexture(WorldGridPropId, Texture2D.whiteTexture);
                _boundGridTexture = null;
            }

            if (_boundPrevGridTexture == _gridTexture) {
                GlobalShaderState.SetTexture(PrevWorldGridPropId, Texture2D.whiteTexture);
                _boundPrevGridTexture = null;
            }

            _gridTexture.Dispose();
            _gridTexture = null;
        }

        if (_prevGridTexture != null) {
            if (_boundGridTexture == _prevGridTexture) {
                GlobalShaderState.SetTexture(WorldGridPropId, Texture2D.whiteTexture);
                _boundGridTexture = null;
            }

            if (_boundPrevGridTexture == _prevGridTexture) {
                GlobalShaderState.SetTexture(PrevWorldGridPropId, Texture2D.whiteTexture);
                _boundPrevGridTexture = null;
            }

            _prevGridTexture.Dispose();
            _prevGridTexture = null;
        }

        _skyFadeProgress = 1f;
        _skyFadeStartedThisFrame = false;

        if (_distTexture != null) {
            if (_boundDistTexture == _distTexture) {
                GlobalShaderState.SetTexture(DistGridPropId, Texture2D.whiteTexture);
                _boundDistTexture = null;
            }

            _distTexture.Dispose();
            _distTexture = null;
        }

        if (_emissiveTexture != null) {
            _emissiveTexture.Dispose();
            _emissiveTexture = null;
        }

        if (_waterTexture != null) {
            _waterTexture.Dispose();
            _waterTexture = null;
        }

        HasWater = false;
        _waterGridDirty = true;
        _distGridDirty = true;
        DynamicLightCount = 0;
        _prevLitCells.Clear();
        _curLitCells.Clear();
        _activeLightBounds.Clear();
        _emissiveUploaded = false;
    }
}