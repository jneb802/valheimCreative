using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    /// <summary>
    /// Adds up the build cost of a blueprint from each piece's recipe (Piece.m_resources) in the running game,
    /// and writes the totals as JSON next to the blueprint.
    /// </summary>
    internal static class CreativeBlueprintCost
    {
        internal static IEnumerable<string> Report(string fileName)
        {
            if (ZNetScene.instance == null || ObjectDB.instance == null)
            {
                return Lines("Blueprint cost is not ready yet.");
            }

            if (!CreativeBlueprintService.TryReadBlueprint(fileName, out string path, out BlueprintFile? blueprint, out string error))
            {
                return Lines(error);
            }

            Dictionary<string, int> pieceCounts = new(StringComparer.Ordinal);
            foreach (BlueprintPieceEntry piece in blueprint!.Pieces)
            {
                pieceCounts.TryGetValue(piece.PrefabName, out int count);
                pieceCounts[piece.PrefabName] = count + 1;
            }

            Dictionary<string, int> totals = new(StringComparer.Ordinal);
            Dictionary<string, string> itemNames = new(StringComparer.Ordinal);
            JArray pieces = new();
            List<string> missing = new();
            int counted = 0;
            int noRecipe = 0;
            foreach (KeyValuePair<string, int> entry in pieceCounts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                GameObject? prefab = ZNetScene.instance.GetPrefab(entry.Key);
                Piece? piece = prefab != null ? prefab.GetComponent<Piece>() : null;
                if (prefab == null)
                {
                    missing.Add(entry.Key);
                    continue;
                }

                JArray recipe = new();
                if (piece == null || piece.m_resources == null || piece.m_resources.Length == 0)
                {
                    noRecipe += entry.Value;
                }
                else
                {
                    foreach (Piece.Requirement requirement in piece.m_resources)
                    {
                        if (requirement?.m_resItem == null || requirement.m_amount <= 0)
                        {
                            continue;
                        }

                        string item = requirement.m_resItem.gameObject.name;
                        totals.TryGetValue(item, out int total);
                        totals[item] = total + requirement.m_amount * entry.Value;
                        itemNames[item] = Localize(requirement.m_resItem.m_itemData.m_shared.m_name);
                        recipe.Add(new JObject { ["item"] = item, ["amount"] = requirement.m_amount });
                    }
                }

                counted += entry.Value;
                pieces.Add(new JObject
                {
                    ["prefab"] = entry.Key,
                    ["name"] = piece != null ? Localize(piece.m_name) : "",
                    ["count"] = entry.Value,
                    ["recipe"] = recipe
                });
            }

            List<KeyValuePair<string, int>> ordered = totals
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToList();
            JObject report = new()
            {
                ["blueprint"] = Path.GetFileName(path),
                ["name"] = blueprint.Name,
                ["creator"] = blueprint.Creator,
                ["placements"] = blueprint.Pieces.Count,
                ["counted"] = counted,
                ["withoutRecipe"] = noRecipe,
                ["missingPrefabs"] = new JArray(missing.OrderBy(name => name, StringComparer.Ordinal)),
                ["totals"] = new JArray(ordered.Select(pair => new JObject
                {
                    ["item"] = pair.Key,
                    ["name"] = itemNames[pair.Key],
                    ["amount"] = pair.Value
                })),
                ["pieces"] = pieces
            };

            string outPath = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".cost.json");
            File.WriteAllText(outPath, report.ToString());
            ValheimCreativePlugin.ModLogger.LogInfo(
                $"Blueprint cost for {Path.GetFileName(path)}: {ordered.Count} item(s), {counted} piece(s) counted, {missing.Count} missing prefab(s). Wrote {outPath}.");

            string top = string.Join(", ", ordered.Take(6).Select(pair => $"{pair.Value} {itemNames[pair.Key]}"));
            List<string> lines = new() { $"Cost of {Path.GetFileName(path)}: {top}{(ordered.Count > 6 ? ", ..." : "")}. Written to {Path.GetFileName(outPath)}." };
            if (missing.Count > 0)
            {
                lines.Add($"Not counted (missing prefabs): {string.Join(", ", missing.Take(8))}{(missing.Count > 8 ? "..." : "")}.");
            }

            return lines;
        }

        private static string Localize(string token)
        {
            return Localization.instance != null ? Localization.instance.Localize(token) : token;
        }

        private static IEnumerable<string> Lines(string line)
        {
            return new[] { line };
        }
    }
}
