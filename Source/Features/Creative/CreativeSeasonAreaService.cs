using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    // An earlier season's base with its terrain (valheimCreative#45). The file comes from odin's
    // skills/video/scripts/worlds/season_area.py: the source world's seed, the base, and every ZDO around it
    // (pieces, trees, rocks, terrain compilers) in source world coordinates.
    internal sealed class CreativeSeasonArea
    {
        internal string Id { get; private set; } = string.Empty;
        internal int Season { get; private set; }
        internal string Builders { get; private set; } = string.Empty;
        internal string SeedName { get; private set; } = string.Empty;
        internal int Seed { get; private set; }
        internal int WorldGenVersion { get; private set; }
        internal Vector3 BaseCentre { get; private set; }
        internal float Radius { get; private set; }
        internal JArray Objects { get; private set; } = new();

        internal static CreativeSeasonArea Parse(JObject root)
        {
            JObject world = (JObject)root["world"]!;
            JObject baseInfo = (JObject)root["base"]!;
            JArray centre = (JArray)baseInfo["centre"]!;
            return new CreativeSeasonArea
            {
                Id = (string?)baseInfo["id"] ?? string.Empty,
                Season = (int?)baseInfo["season"] ?? 0,
                Builders = string.Join(", ", ((JArray?)baseInfo["builders"] ?? new JArray()).Select(token => (string?)token).Take(4)),
                SeedName = (string?)world["seed_name"] ?? string.Empty,
                Seed = (int?)world["seed"] ?? 0,
                WorldGenVersion = (int?)world["world_gen_version"] ?? 0,
                BaseCentre = new Vector3((float)centre[0], (float)centre[1], (float)centre[2]),
                Radius = (float?)baseInfo["radius"] ?? 0f,
                Objects = (JArray?)root["objects"] ?? new JArray()
            };
        }
    }

    internal readonly struct CreativeSeasonSpawnResult
    {
        internal CreativeSeasonSpawnResult(int spawned, int terrainCompilers, int missingPrefabs, int skippedKinds)
        {
            Spawned = spawned;
            TerrainCompilers = terrainCompilers;
            MissingPrefabs = missingPrefabs;
            SkippedKinds = skippedKinds;
        }

        internal int Spawned { get; }
        internal int TerrainCompilers { get; }
        internal int MissingPrefabs { get; }
        internal int SkippedKinds { get; }
    }

    internal static class CreativeSeasonAreaService
    {
        private const string FileSuffix = ".season.json";
        private static readonly int TerrainCompilerHash = "_TerrainCompiler".GetStableHashCode();

        internal static bool TryRead(string rawName, out CreativeSeasonArea? area, out string error)
        {
            area = null;
            error = string.Empty;
            string name = Path.GetFileName(rawName.Trim());
            if (name.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - FileSuffix.Length);
            }

            if (name.Length == 0)
            {
                error = "Name an area: !creative season <base-id>.";
                return false;
            }

            string path = Path.Combine(CreativeBlueprintService.GetBlueprintDirectory(), "seasons", name + FileSuffix);
            if (!File.Exists(path))
            {
                error = $"Season area file not found: seasons/{name}{FileSuffix}.";
                return false;
            }

            try
            {
                area = CreativeSeasonArea.Parse(JObject.Parse(File.ReadAllText(path)));
            }
            catch (Exception ex)
            {
                error = $"Season area {name} could not be read: {ex.Message}";
                return false;
            }

            if (area.Seed == 0 || area.Objects.Count == 0)
            {
                error = $"Season area {name} has no world seed or no objects.";
                return false;
            }

            return true;
        }

        // Source centre for a destination centre: the point nearest to the base centre whose offset to the
        // destination is a whole number of 64 m zones, so each copied terrain compiler lands on a zone centre.
        internal static Vector3 GetAlignedSourceCentre(Vector3 destination, Vector3 baseCentre)
        {
            float zone = ZoneSystem.c_ZoneSize;
            return new Vector3(
                destination.x - zone * Mathf.Round((destination.x - baseCentre.x) / zone),
                baseCentre.y,
                destination.z - zone * Mathf.Round((destination.z - baseCentre.z) / zone));
        }

        // Spawns the area's objects as ZDOs at source position + offset. Terrain compilers are kept for every zone
        // in the terrain patch; other objects only inside the zone radius. Creatures, players, dropped items and
        // tombstones are left out, and prefabs that this game does not have are counted as missing.
        internal static CreativeSeasonSpawnResult Spawn(CreativeSeasonArea area, Vector3 offset, Vector3 destination, float radius, float patchHalfSize)
        {
            int spawned = 0;
            int terrain = 0;
            int missing = 0;
            int skipped = 0;
            foreach (JToken token in area.Objects)
            {
                if (token is not JObject entry)
                {
                    continue;
                }

                int prefabHash = (int)entry["prefab"]!;
                JArray rawPosition = (JArray)entry["pos"]!;
                Vector3 position = new Vector3((float)rawPosition[0], (float)rawPosition[1], (float)rawPosition[2]) + offset;
                bool isTerrain = prefabHash == TerrainCompilerHash;
                if (isTerrain)
                {
                    if (Mathf.Abs(position.x - destination.x) > patchHalfSize || Mathf.Abs(position.z - destination.z) > patchHalfSize)
                    {
                        continue;
                    }
                }
                else if (Utils.DistanceXZ(position, destination) > radius)
                {
                    continue;
                }

                GameObject? prefab = ZNetScene.instance.GetPrefab(prefabHash);
                ZNetView? view = prefab != null ? prefab.GetComponent<ZNetView>() : null;
                if (prefab == null || view == null)
                {
                    missing++;
                    continue;
                }

                if (prefab.GetComponent<Character>() != null ||
                    prefab.GetComponent<ItemDrop>() != null ||
                    prefab.GetComponent<TombStone>() != null)
                {
                    skipped++;
                    continue;
                }

                ZDO zdo = ZDOMan.instance.CreateNewZDO(position, prefabHash);
                zdo.SetPrefab(prefabHash);
                zdo.Persistent = view.m_persistent;
                zdo.Type = view.m_type;
                zdo.Distant = view.m_distant;
                JArray rawRotation = (JArray)entry["rot"]!;
                zdo.SetRotation(Quaternion.Euler((float)rawRotation[0], (float)rawRotation[1], (float)rawRotation[2]));
                if (entry["data"] is JObject data)
                {
                    ApplyData(zdo, data);
                }

                spawned++;
                if (isTerrain)
                {
                    terrain++;
                }
            }

            return new CreativeSeasonSpawnResult(spawned, terrain, missing, skipped);
        }

        private static void ApplyData(ZDO zdo, JObject data)
        {
            foreach (KeyValuePair<string, JToken?> pair in Values(data, "floats"))
            {
                zdo.Set(int.Parse(pair.Key), (float)pair.Value!);
            }

            foreach (KeyValuePair<string, JToken?> pair in Values(data, "vecs"))
            {
                JArray v = (JArray)pair.Value!;
                zdo.Set(int.Parse(pair.Key), new Vector3((float)v[0], (float)v[1], (float)v[2]));
            }

            foreach (KeyValuePair<string, JToken?> pair in Values(data, "quats"))
            {
                JArray q = (JArray)pair.Value!;
                zdo.Set(int.Parse(pair.Key), new Quaternion((float)q[0], (float)q[1], (float)q[2], (float)q[3]));
            }

            foreach (KeyValuePair<string, JToken?> pair in Values(data, "ints"))
            {
                zdo.Set(int.Parse(pair.Key), (int)pair.Value!);
            }

            foreach (KeyValuePair<string, JToken?> pair in Values(data, "longs"))
            {
                zdo.Set(int.Parse(pair.Key), (long)pair.Value!);
            }

            foreach (KeyValuePair<string, JToken?> pair in Values(data, "strings"))
            {
                zdo.Set(int.Parse(pair.Key), (string?)pair.Value ?? string.Empty);
            }

            foreach (KeyValuePair<string, JToken?> pair in Values(data, "bytes"))
            {
                zdo.Set(int.Parse(pair.Key), Convert.FromBase64String((string)pair.Value!));
            }
        }

        private static IEnumerable<KeyValuePair<string, JToken?>> Values(JObject data, string kind)
        {
            return data[kind] is JObject values ? values : Enumerable.Empty<KeyValuePair<string, JToken?>>();
        }
    }
}
