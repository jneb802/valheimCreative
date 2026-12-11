using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using ValheimCreative.Features.Creative;

namespace ValheimCreative.Client
{
    internal static class CreativeBiomeOverride
    {
        private const int ProtocolVersion = 6;
        private const string ZdoVegetationMarker = "valheimCreative.vegetation";
        private const string ZdoVegetationSlotId = "valheimCreative.vegetationSlot";
        private const float VisualBiomeMargin = 16f;
        private static readonly Dictionary<string, OverrideZone> Zones = new();
        private static readonly FieldInfo HeightmapBuildData = AccessTools.Field(typeof(Heightmap), "m_buildData");
        private static volatile OverrideZone[] _activeZones = Array.Empty<OverrideZone>();
        [ThreadStatic]
        private static bool _samplingSourceTerrain;

        public static void OnOverride(long sender, ZPackage pkg)
        {
            if (ZNet.instance == null ||
                (ZNet.instance.IsServer()
                    ? !ZNet.IsSinglePlayer || sender != ZNet.GetUID()
                    : ZNet.instance.GetServerPeer()?.m_uid != sender))
            {
                return;
            }

            try
            {
                int version = pkg.ReadInt();
                if (version < 1 || version > ProtocolVersion)
                {
                    CreativeTerrainClient.Log.LogWarning($"Ignoring creative biome override version {version}; expected 1-{ProtocolVersion}.");
                    return;
                }

                int count = pkg.ReadInt();
                if (count <= 0)
                {
                    ClearAll();
                    return;
                }

                for (int index = 0; index < count; index++)
                {
                    string zoneId = pkg.ReadString();
                    bool enabled = pkg.ReadBool();
                    Vector3 center = pkg.ReadVector3();
                    float radius = pkg.ReadSingle();
                    Heightmap.Biome biome = (Heightmap.Biome)pkg.ReadInt();
                    bool suppressSpawns = count == 1 && pkg.GetPos() < pkg.Size()
                        ? pkg.ReadBool()
                        : !zoneId.StartsWith("siege_", StringComparison.OrdinalIgnoreCase);
                    bool useTerrainSource = false;
                    Vector3 terrainSourceCenter = Vector3.zero;
                    if (version >= 2 && pkg.GetPos() < pkg.Size())
                    {
                        useTerrainSource = pkg.ReadBool();
                        terrainSourceCenter = pkg.ReadVector3();
                    }

                    float terrainPatchHalfSize = CalculateTerrainPatchHalfSize(radius);
                    if (version >= 3 && pkg.GetPos() < pkg.Size())
                    {
                        float receivedTerrainPatchHalfSize = pkg.ReadSingle();
                        if (receivedTerrainPatchHalfSize > 0f)
                        {
                            terrainPatchHalfSize = receivedTerrainPatchHalfSize;
                        }
                    }

                    float terrainEdgeFalloffWidth = 0f;
                    float terrainEdgeFloorHeight = 0f;
                    if (version >= 4 && pkg.GetPos() < pkg.Size())
                    {
                        terrainEdgeFalloffWidth = Mathf.Max(0f, pkg.ReadSingle());
                    }

                    if (version >= 4 && pkg.GetPos() < pkg.Size())
                    {
                        terrainEdgeFloorHeight = pkg.ReadSingle();
                    }

                    bool suppressVegetationDrops = !zoneId.StartsWith("siege_", StringComparison.OrdinalIgnoreCase);
                    if (version >= 5 && pkg.GetPos() < pkg.Size())
                    {
                        suppressVegetationDrops = pkg.ReadBool();
                    }

                    // Version 6: the terrain source can be another world's seed (an earlier season, valheimCreative#45).
                    int sourceSeed = 0;
                    string sourceSeedName = string.Empty;
                    int sourceWorldGenVersion = 0;
                    if (version >= 6 && pkg.GetPos() < pkg.Size())
                    {
                        sourceSeed = pkg.ReadInt();
                        sourceSeedName = pkg.ReadString();
                        sourceWorldGenVersion = pkg.ReadInt();
                    }

                    if (!enabled || biome == Heightmap.Biome.None || radius <= 0f)
                    {
                        Remove(zoneId);
                        continue;
                    }

                    if (useTerrainSource && CreativeSourceWorlds.IsForeign(sourceSeed))
                    {
                        CreativeSourceWorlds.Ensure(sourceSeed, sourceSeedName, sourceWorldGenVersion);
                    }

                    Set(zoneId, center, radius, biome, suppressSpawns, useTerrainSource, terrainSourceCenter, terrainPatchHalfSize, terrainEdgeFalloffWidth, terrainEdgeFloorHeight, suppressVegetationDrops, sourceSeed, sourceWorldGenVersion);
                }
            }
            catch (Exception ex)
            {
                CreativeTerrainClient.Log.LogWarning($"Failed to apply creative biome override: {ex}");
            }
        }

        public static bool TryGetBiome(float x, float z, out Heightmap.Biome biome)
        {
            if (_samplingSourceTerrain)
            {
                biome = Heightmap.Biome.None;
                return false;
            }

            foreach (OverrideZone zone in _activeZones)
            {
                if (!zone.ContainsTerrain(x, z))
                {
                    continue;
                }

                WorldGenerator? generator = zone.Generator;
                if (zone.UseTerrainSource && generator != null)
                {
                    Vector2 source = zone.MapToSource(x, z);
                    _samplingSourceTerrain = true;
                    try
                    {
                        biome = generator.GetBiome(source.x, source.y);
                    }
                    finally
                    {
                        _samplingSourceTerrain = false;
                    }

                    return true;
                }

                if (!zone.UseTerrainSource)
                {
                    biome = zone.Biome;
                    return true;
                }
            }

            biome = Heightmap.Biome.None;
            return false;
        }

        private static bool TryGetVisualBiome(float x, float z, out Heightmap.Biome biome)
        {
            foreach (OverrideZone zone in _activeZones)
            {
                if (zone.ContainsVisual(x, z))
                {
                    if (zone.HasForeignSource)
                    {
                        // An earlier season's terrain keeps its own biome colours (shore, ocean floor).
                        break;
                    }

                    biome = zone.Biome;
                    return true;
                }
            }

            biome = Heightmap.Biome.None;
            return false;
        }

        private static bool TryGetTerrainSample(float x, float z, out TerrainSample sample)
        {
            sample = default;
            if (_samplingSourceTerrain)
            {
                return false;
            }

            foreach (OverrideZone zone in _activeZones)
            {
                if (zone.UseTerrainSource && zone.ContainsTerrain(x, z))
                {
                    sample = zone.CreateTerrainSample(x, z);
                    return sample.Generator != null;
                }
            }

            return false;
        }

        public static bool ContainsSpawnBlockedZone(Vector3 point)
        {
            foreach (OverrideZone zone in _activeZones)
            {
                if (zone.SuppressSpawns && zone.Contains(point.x, point.z))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool ShouldSuppressDrops(Component component)
        {
            if (component == null)
            {
                return false;
            }

            return ShouldSuppressDrops(component, component.transform.position);
        }

        public static bool ShouldSuppressDrops(Component component, Vector3 point)
        {
            if (component == null)
            {
                return false;
            }

            foreach (OverrideZone zone in _activeZones)
            {
                if (!zone.SuppressVegetationDrops || !zone.Contains(point.x, point.z))
                {
                    continue;
                }

                ZNetView netView = component.GetComponent<ZNetView>() ?? component.GetComponentInParent<ZNetView>();
                ZDO? zdo = netView != null ? netView.GetZDO() : null;
                if (zdo != null && IsMarkedCreativeVegetation(zdo))
                {
                    return true;
                }

                return component.GetComponent<TreeBase>() != null ||
                       component.GetComponent<TreeLog>() != null ||
                       component.GetComponent<Pickable>() != null ||
                       component.GetComponent<MineRock>() != null ||
                       component.GetComponent<MineRock5>() != null ||
                       component.GetComponent<DropOnDestroyed>() != null;
            }

            return false;
        }

        public static bool ContainsZone(Vector3 point)
        {
            foreach (OverrideZone zone in _activeZones)
            {
                float dx = point.x - zone.Center.x;
                float dz = point.z - zone.Center.z;
                if (dx * dx + dz * dz <= zone.RadiusSquared)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool ContainsTerrainOverride(Vector3 point)
        {
            foreach (OverrideZone zone in _activeZones)
            {
                if (zone.UseTerrainSource && zone.ContainsTerrain(point.x, point.z))
                {
                    return true;
                }
            }

            return false;
        }

        // The terrain patch of an area with another world's terrain (an earlier season, valheimCreative#45):
        // whole zones, so the sea of each zone is either all there or all lowered by the world edge.
        public static bool ContainsSeasonWater(Vector3 point) => TryMapSeasonWater(point.x, point.z, out _);

        // The source world position of a point in a season area's terrain patch.
        public static bool TryMapSeasonWater(float x, float z, out Vector2 source)
        {
            foreach (OverrideZone zone in _activeZones)
            {
                if (zone.HasForeignSource && zone.ContainsTerrainPatch(x, z))
                {
                    source = zone.MapToSource(x, z);
                    return true;
                }
            }

            source = default;
            return false;
        }

        private static bool IsMarkedCreativeVegetation(ZDO zdo)
        {
            return zdo.GetBool(ZdoVegetationMarker) ||
                   !string.IsNullOrWhiteSpace(zdo.GetString(ZdoVegetationSlotId));
        }

        private static void Set(
            string zoneId,
            Vector3 center,
            float radius,
            Heightmap.Biome biome,
            bool suppressSpawns,
            bool useTerrainSource,
            Vector3 terrainSourceCenter,
            float terrainPatchHalfSize,
            float terrainEdgeFalloffWidth,
            float terrainEdgeFloorHeight,
            bool suppressVegetationDrops,
            int sourceSeed,
            int sourceWorldGenVersion)
        {
            zoneId = NormalizeZoneId(zoneId);
            bool hadExistingZone = Zones.TryGetValue(zoneId, out OverrideZone existingZone);
            OverrideZone zone = new(center, radius, biome, suppressSpawns, useTerrainSource, terrainSourceCenter, terrainPatchHalfSize, terrainEdgeFalloffWidth, terrainEdgeFloorHeight, suppressVegetationDrops, sourceSeed, sourceWorldGenVersion);
            if (hadExistingZone && existingZone.HasSameState(zone))
            {
                return;
            }

            Zones[zoneId] = zone;
            _activeZones = Zones.Values.ToArray();
            if (hadExistingZone)
            {
                RefreshTerrain(existingZone);
            }

            RefreshTerrain(zone);
            string terrain = useTerrainSource
                ? $", terrainSource={terrainSourceCenter.x:0.##},{terrainSourceCenter.z:0.##}" +
                  (zone.HasForeignSource ? $" in world seed {sourceSeed} v{sourceWorldGenVersion}" : string.Empty)
                : string.Empty;
            CreativeTerrainClient.Log.LogInfo($"Creative biome override {zoneId}: {biome} at {center.x:0.##},{center.z:0.##} radius {radius:0.##}, suppressSpawns={suppressSpawns}, suppressVegetationDrops={suppressVegetationDrops}{terrain}.");
        }

        private static void Remove(string zoneId)
        {
            zoneId = NormalizeZoneId(zoneId);
            if (!Zones.TryGetValue(zoneId, out OverrideZone zone))
            {
                return;
            }

            Zones.Remove(zoneId);
            _activeZones = Zones.Values.ToArray();
            RefreshTerrain(zone);
            CreativeTerrainClient.Log.LogInfo($"Removed creative biome override {zoneId}.");
        }

        internal static void ClearAll()
        {
            if (Zones.Count == 0)
            {
                return;
            }

            List<OverrideZone> zones = new(Zones.Values);
            Zones.Clear();
            _activeZones = Array.Empty<OverrideZone>();
            foreach (OverrideZone zone in zones)
            {
                RefreshTerrain(zone);
            }

            CreativeTerrainClient.Log.LogInfo("Cleared creative biome overrides.");
        }

        private static void RefreshTerrain(OverrideZone zone)
        {
            foreach (Heightmap heightmap in UnityEngine.Object.FindObjectsByType<Heightmap>(FindObjectsSortMode.None))
            {
                if (heightmap == null || !Intersects(heightmap, zone))
                {
                    continue;
                }

                HeightmapBuildData.SetValue(heightmap, null);
                heightmap.Poke();
            }

            if (ClutterSystem.instance != null)
            {
                ClutterSystem.instance.ResetGrass(zone.Center, zone.GrassResetRadius);
            }

            CreativeSeasonWater.RefreshAll();
        }

        private static bool Intersects(Heightmap heightmap, OverrideZone zone)
        {
            Vector3 center = heightmap.transform.position;
            if (zone.UseTerrainSource)
            {
                return zone.IntersectsTerrain(heightmap);
            }

            float halfSize = heightmap.m_width * heightmap.m_scale * 0.5f;
            float dx = Math.Max(Math.Abs(center.x - zone.Center.x) - halfSize, 0f);
            float dz = Math.Max(Math.Abs(center.z - zone.Center.z) - halfSize, 0f);
            return dx * dx + dz * dz <= zone.RadiusSquared;
        }

        private static float CalculateTerrainPatchHalfSize(float radius)
        {
            float normalizedRadius = Mathf.Max(1f, radius);
            float extraBeyondCenterSector = Mathf.Max(0f, normalizedRadius - (float)ZoneSystem.c_ZoneHalfSizeDouble);
            float sectorRings = Mathf.Ceil(extraBeyondCenterSector / ZoneSystem.c_ZoneSize);
            return (float)ZoneSystem.c_ZoneHalfSizeDouble + sectorRings * ZoneSystem.c_ZoneSize;
        }

        private static string NormalizeZoneId(string zoneId)
        {
            return string.IsNullOrWhiteSpace(zoneId) ? "creative" : zoneId.Trim();
        }

        private sealed class OverrideZone
        {
            public OverrideZone(
                Vector3 center,
                float radius,
                Heightmap.Biome biome,
                bool suppressSpawns,
                bool useTerrainSource,
                Vector3 terrainSourceCenter,
                float terrainPatchHalfSize,
                float terrainEdgeFalloffWidth,
                float terrainEdgeFloorHeight,
                bool suppressVegetationDrops,
                int sourceSeed,
                int sourceWorldGenVersion)
            {
                Center = center;
                Radius = radius;
                RadiusSquared = radius * radius;
                TerrainOuterRadius = radius + Mathf.Max(0f, terrainEdgeFalloffWidth);
                TerrainOuterRadiusSquared = TerrainOuterRadius * TerrainOuterRadius;
                TerrainEdgeFalloffWidth = Mathf.Max(0f, terrainEdgeFalloffWidth);
                TerrainEdgeFloorHeight = terrainEdgeFloorHeight;
                VisualRadius = radius + VisualBiomeMargin;
                VisualRadiusSquared = VisualRadius * VisualRadius;
                TerrainPatchHalfSize = useTerrainSource
                    ? Mathf.Max((float)ZoneSystem.c_ZoneHalfSizeDouble, terrainPatchHalfSize)
                    : radius;
                GrassResetRadius = useTerrainSource
                    ? Mathf.Sqrt(2f) * (TerrainPatchHalfSize + (float)ZoneSystem.c_ZoneHalfSizeDouble)
                    : radius;
                Biome = biome;
                SuppressSpawns = suppressSpawns;
                UseTerrainSource = useTerrainSource;
                TerrainSourceCenter = terrainSourceCenter;
                SuppressVegetationDrops = suppressVegetationDrops;
                SourceSeed = sourceSeed;
                SourceWorldGenVersion = sourceWorldGenVersion;
                HasForeignSource = useTerrainSource && CreativeSourceWorlds.IsForeign(sourceSeed);
            }

            public Vector3 Center { get; }
            public int SourceSeed { get; }
            public int SourceWorldGenVersion { get; }
            public bool HasForeignSource { get; }
            public WorldGenerator? Generator => CreativeSourceWorlds.TryGet(SourceSeed, SourceWorldGenVersion);
            public float Radius { get; }
            public float RadiusSquared { get; }
            public float TerrainOuterRadius { get; }
            public float TerrainOuterRadiusSquared { get; }
            public float TerrainEdgeFalloffWidth { get; }
            public float TerrainEdgeFloorHeight { get; }
            public float VisualRadius { get; }
            public float VisualRadiusSquared { get; }
            public float TerrainPatchHalfSize { get; }
            public float GrassResetRadius { get; }
            public Heightmap.Biome Biome { get; }
            public bool SuppressSpawns { get; }
            public bool UseTerrainSource { get; }
            public Vector3 TerrainSourceCenter { get; }
            public bool SuppressVegetationDrops { get; }

            public bool Contains(float x, float z)
            {
                return ContainsRadius(x, z, RadiusSquared);
            }

            public bool ContainsTerrain(float x, float z)
            {
                if (!UseTerrainSource)
                {
                    return ContainsRadius(x, z, RadiusSquared);
                }

                return ContainsTerrainPatch(x, z) && ContainsRadius(x, z, TerrainOuterRadiusSquared);
            }

            public bool ContainsTerrainPatch(float x, float z)
            {
                Vector3 sectorCenter = ZoneSystem.GetZonePos(ZoneSystem.GetZone(new Vector3(x, 0f, z)));
                return Mathf.Abs(sectorCenter.x - Center.x) <= TerrainPatchHalfSize &&
                       Mathf.Abs(sectorCenter.z - Center.z) <= TerrainPatchHalfSize;
            }

            public bool IntersectsTerrain(Heightmap heightmap)
            {
                Vector3 center = heightmap.transform.position;
                Vector3 sectorCenter = ZoneSystem.GetZonePos(ZoneSystem.GetZone(center));
                if (Mathf.Abs(sectorCenter.x - Center.x) > TerrainPatchHalfSize ||
                    Mathf.Abs(sectorCenter.z - Center.z) > TerrainPatchHalfSize)
                {
                    return false;
                }

                float halfSize = heightmap.m_width * heightmap.m_scale * 0.5f;
                float dx = Math.Max(Math.Abs(center.x - Center.x) - halfSize, 0f);
                float dz = Math.Max(Math.Abs(center.z - Center.z) - halfSize, 0f);
                return dx * dx + dz * dz <= TerrainOuterRadiusSquared;
            }

            private bool ContainsRadius(float x, float z, float radiusSquared)
            {
                float dx = x - Center.x;
                float dz = z - Center.z;
                return dx * dx + dz * dz <= radiusSquared;
            }

            public Vector2 MapToSource(float x, float z)
            {
                return new Vector2(
                    TerrainSourceCenter.x + (x - Center.x),
                    TerrainSourceCenter.z + (z - Center.z));
            }

            public TerrainSample CreateTerrainSample(float x, float z)
            {
                float distance = DistanceFromCenter(x, z);
                float sourceWeight = 1f;
                if (TerrainEdgeFalloffWidth > 0f && distance > Radius)
                {
                    float t = Mathf.Clamp01((distance - Radius) / TerrainEdgeFalloffWidth);
                    sourceWeight = 1f - Mathf.SmoothStep(0f, 1f, t);
                }

                return new TerrainSample(MapToSource(x, z), sourceWeight, TerrainEdgeFloorHeight, Generator);
            }

            public bool ContainsVisual(float x, float z)
            {
                if (UseTerrainSource)
                {
                    return ContainsTerrain(x, z);
                }

                float dx = x - Center.x;
                float dz = z - Center.z;
                return dx * dx + dz * dz <= VisualRadiusSquared;
            }

            public bool HasSameState(OverrideZone other)
            {
                return Approximately(Center, other.Center)
                    && Mathf.Approximately(Radius, other.Radius)
                    && Biome == other.Biome
                    && SuppressSpawns == other.SuppressSpawns
                    && UseTerrainSource == other.UseTerrainSource
                    && Approximately(TerrainSourceCenter, other.TerrainSourceCenter)
                    && Mathf.Approximately(TerrainPatchHalfSize, other.TerrainPatchHalfSize)
                    && Mathf.Approximately(TerrainEdgeFalloffWidth, other.TerrainEdgeFalloffWidth)
                    && Mathf.Approximately(TerrainEdgeFloorHeight, other.TerrainEdgeFloorHeight)
                    && SuppressVegetationDrops == other.SuppressVegetationDrops
                    && SourceSeed == other.SourceSeed
                    && SourceWorldGenVersion == other.SourceWorldGenVersion;
            }

            private float DistanceFromCenter(float x, float z)
            {
                float dx = x - Center.x;
                float dz = z - Center.z;
                return Mathf.Sqrt(dx * dx + dz * dz);
            }

            private static bool Approximately(Vector3 left, Vector3 right)
            {
                return Mathf.Approximately(left.x, right.x)
                    && Mathf.Approximately(left.y, right.y)
                    && Mathf.Approximately(left.z, right.z);
            }
        }

        private readonly struct TerrainSample
        {
            public TerrainSample(Vector2 source, float sourceWeight, float floorHeight, WorldGenerator? generator)
            {
                Source = source;
                SourceWeight = sourceWeight;
                FloorHeight = floorHeight;
                Generator = generator;
            }

            public WorldGenerator? Generator { get; }

            public Vector2 Source { get; }
            public float SourceWeight { get; }
            public float FloorHeight { get; }

            public float ApplyHeight(float sourceHeight)
            {
                return Mathf.Lerp(FloorHeight, sourceHeight, SourceWeight);
            }
        }

        internal static bool TryMapSector(float x, float z, out Vector2 source)
        {
            bool mapped = TryGetTerrainSample(x, z, out TerrainSample sample);
            source = sample.Source;
            return mapped;
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiome), typeof(float), typeof(float), typeof(float), typeof(bool))]
        private static class WorldGeneratorGetBiomePatch
        {
            private static bool Prefix(float wx, float wy, ref Heightmap.Biome __result)
            {
                if (!TryGetBiome(wx, wy, out Heightmap.Biome biome))
                {
                    return true;
                }

                __result = biome;
                return false;
            }
        }

        [HarmonyPatch(typeof(Heightmap), nameof(Heightmap.GetBiome), typeof(Vector3), typeof(float), typeof(bool))]
        private static class HeightmapGetBiomePatch
        {
            private static bool Prefix(Vector3 point, ref Heightmap.Biome __result)
            {
                if (!TryGetBiome(point.x, point.z, out Heightmap.Biome biome))
                {
                    return true;
                }

                __result = biome;
                return false;
            }
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetBiomeHeight))]
        private static class WorldGeneratorGetBiomeHeightPatch
        {
            private static bool Prefix(ref Heightmap.Biome biome, float wx, float wy, ref Color mask, bool preGeneration, bool riverPreDN, ref float __result)
            {
                if (!TryGetTerrainSample(wx, wy, out TerrainSample sample) || sample.Generator == null)
                {
                    return true;
                }

                _samplingSourceTerrain = true;
                try
                {
                    biome = sample.Generator.GetBiome(sample.Source.x, sample.Source.y);
                    __result = sample.ApplyHeight(sample.Generator.GetBiomeHeight(biome, sample.Source.x, sample.Source.y, out mask, preGeneration, riverPreDN));
                }
                finally
                {
                    _samplingSourceTerrain = false;
                }

                return false;
            }
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.GetHeight), typeof(float), typeof(float))]
        private static class WorldGeneratorGetHeightPatch
        {
            private static bool Prefix(float wx, float wy, ref float __result)
            {
                if (!TryGetTerrainSample(wx, wy, out TerrainSample sample) || sample.Generator == null)
                {
                    return true;
                }

                _samplingSourceTerrain = true;
                try
                {
                    __result = sample.ApplyHeight(sample.Generator.GetHeight(sample.Source.x, sample.Source.y));
                }
                finally
                {
                    _samplingSourceTerrain = false;
                }

                return false;
            }
        }

        [HarmonyPatch]
        private static class WorldGeneratorGetHeightWithMaskPatch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(WorldGenerator),
                    nameof(WorldGenerator.GetHeight),
                    new[] { typeof(float), typeof(float), typeof(Color).MakeByRefType() });
            }

            private static bool Prefix(float wx, float wy, ref Color mask, ref float __result)
            {
                if (!TryGetTerrainSample(wx, wy, out TerrainSample sample) || sample.Generator == null)
                {
                    return true;
                }

                _samplingSourceTerrain = true;
                try
                {
                    __result = sample.ApplyHeight(sample.Generator.GetHeight(sample.Source.x, sample.Source.y, out mask));
                }
                finally
                {
                    _samplingSourceTerrain = false;
                }

                return false;
            }
        }

        [HarmonyPatch(typeof(Heightmap), "GetBiomeColor", typeof(float), typeof(float))]
        private static class HeightmapGetBiomeColorPatch
        {
            private static bool Prefix(Heightmap __instance, float ix, float iy, ref Color __result)
            {
                if (__instance == null)
                {
                    return true;
                }

                float halfSize = __instance.m_width * __instance.m_scale * 0.5f;
                Vector3 center = __instance.transform.position;
                float wx = center.x + (ix - 0.5f) * halfSize * 2f;
                float wz = center.z + (iy - 0.5f) * halfSize * 2f;
                if (!TryGetVisualBiome(wx, wz, out Heightmap.Biome biome))
                {
                    return true;
                }

                __result = Heightmap.GetBiomeColor(biome);
                return false;
            }
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.IsAshlands))]
        private static class WorldGeneratorIsAshlandsPatch
        {
            private static bool Prefix(float x, float y, ref bool __result)
            {
                if (!TryGetBiome(x, y, out Heightmap.Biome biome))
                {
                    return true;
                }

                __result = biome == Heightmap.Biome.AshLands;
                return false;
            }
        }

        [HarmonyPatch(typeof(WorldGenerator), nameof(WorldGenerator.IsDeepnorth))]
        private static class WorldGeneratorIsDeepnorthPatch
        {
            private static bool Prefix(float x, float y, ref bool __result)
            {
                if (!TryGetBiome(x, y, out Heightmap.Biome biome))
                {
                    return true;
                }

                __result = biome == Heightmap.Biome.DeepNorth;
                return false;
            }
        }

        [HarmonyPatch(typeof(SpawnSystem), "IsSpawnPointGood")]
        private static class SpawnSystemIsSpawnPointGoodPatch
        {
            private static bool Prefix(ref Vector3 spawnPoint, ref bool __result)
            {
                if (!ContainsSpawnBlockedZone(spawnPoint))
                {
                    return true;
                }

                __result = false;
                return false;
            }
        }

    }
}
