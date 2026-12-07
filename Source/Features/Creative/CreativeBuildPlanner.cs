using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    internal enum BuildStageKind
    {
        Foundation,
        Frame,
        Floor,
        Walls,
        Roof,
        Openings,
        Stations,
        Furniture,
        Decor,
        Outside
    }

    internal sealed class BuildPlanStage
    {
        internal BuildPlanStage(string name, BuildStageKind kind, int storey, int first, int last, int units, Vector3 centre)
        {
            Name = name;
            Kind = kind;
            Storey = storey;
            First = first;
            Last = last;
            Units = units;
            Centre = centre;
        }

        internal string Name { get; }
        internal BuildStageKind Kind { get; }
        internal int Storey { get; }
        internal int First { get; }
        internal int Last { get; }

        /// <summary>How many repeats of one pattern unit the stage has (1 when it has no repeated pattern).</summary>
        internal int Units { get; }

        internal Vector3 Centre { get; }
    }

    internal sealed class BuildPlan
    {
        internal BuildPlan(string path, List<int> order, List<BuildPlanStage> stages, int unsupported, JObject json)
        {
            Path = path;
            Order = order;
            Stages = stages;
            Unsupported = unsupported;
            Json = json;
        }

        /// <summary>The plan file, written next to the blueprint.</summary>
        internal string Path { get; }

        /// <summary>Blueprint piece indices in build order.</summary>
        internal List<int> Order { get; }

        /// <summary>Stages in build order. First and Last are positions in <see cref="Order"/>.</summary>
        internal List<BuildPlanStage> Stages { get; }

        internal int Unsupported { get; }
        internal JObject Json { get; }
    }

    /// <summary>
    /// Orders a blueprint the way a player builds it: foundation, frame, upper floors, walls and roof per storey,
    /// then openings, stations, furniture and decor per storey, then the outside. Pieces are classified from the
    /// game prefabs (Piece.m_category, components, prefab name, collider bounds and snap points).
    /// </summary>
    internal static class CreativeBuildPlanner
    {
        private const float GroundTolerance = 0.3f;
        private const float StoreyGap = 0.6f;
        private const float StoreyBin = 0.2f;
        private const float TouchTolerance = 0.1f;
        private const float SnapTolerance = 0.12f;
        private const float FootprintMargin = 1f;
        private const float UnitWeight = 10000f;
        private const float UnsupportedWeight = 10000000f;
        private const float PatternTolerance = 0.35f;
        private const float PatternMatch = 0.9f;
        private const float BoundaryDegrees = 7f;
        private const float CoreRadius = 0.5f;

        private static readonly Dictionary<string, PrefabShape> Shapes = new(StringComparer.Ordinal);

        /// <summary>The compass bearing (0 north, 90 east) of the side the viewer stands on when no front is given.</summary>
        internal const float DefaultFront = 180f;

        internal static IEnumerable<string> Report(string argument)
        {
            string[] args = argument.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            float front = DefaultFront;
            if (args.Length == 0 || args.Skip(1).Any(arg => !TryParseFront(arg, out front)))
            {
                return new[] { "Usage: !creative plan <blueprintName> [front=<compass degrees>]." };
            }

            if (!TryCreatePlan(args[0], front, out BuildPlan? plan, out string error))
            {
                return new[] { error };
            }

            string stages = string.Join(", ", plan!.Stages.Select(stage => $"{stage.Name} {stage.Last - stage.First + 1}"));
            return new[]
            {
                $"Plan for {Path.GetFileName(plan.Path)}: {plan.Order.Count} piece(s) in {plan.Stages.Count} stage(s), {plan.Unsupported} unsupported. Written to {Path.GetFileName(plan.Path)}.",
                "Stages: " + stages + "."
            };
        }

        /// <summary>Reads <c>front=&lt;compass degrees&gt;</c>: the side of the build the viewer stands on.</summary>
        internal static bool TryParseFront(string arg, out float front)
        {
            front = DefaultFront;
            return arg.StartsWith("front=", StringComparison.OrdinalIgnoreCase) &&
                float.TryParse(arg.Substring(6), NumberStyles.Float, CultureInfo.InvariantCulture, out front);
        }

        /// <summary>
        /// Computes the plan of a blueprint and writes it as <c>name.plan.json</c> next to the blueprint.
        /// <paramref name="front"/> is the compass bearing of the viewer's side: each stage builds from the back to the
        /// front, so pieces already placed do not hide the next ones.
        /// </summary>
        internal static bool TryCreatePlan(string fileName, float front, out BuildPlan? plan, out string error)
        {
            plan = null;
            if (ZNetScene.instance == null)
            {
                error = "Build planning is not ready yet.";
                return false;
            }

            if (!CreativeBlueprintService.TryReadBlueprint(fileName, out string path, out BlueprintFile? blueprint, out error))
            {
                return false;
            }

            Vector3 anchor = CreativeBlueprintService.GetLoadAnchor(blueprint!);
            CreativeBlueprintService.TryGetBlueprintLoadYOffset(Path.GetFileName(path), out float loadOffset, out _, out _);
            List<PlanPiece> pieces = new();
            SortedSet<string> missing = new(StringComparer.Ordinal);
            for (int index = 0; index < blueprint!.Pieces.Count; index++)
            {
                BlueprintPieceEntry entry = blueprint.Pieces[index];
                GameObject? prefab = ZNetScene.instance.GetPrefab(entry.PrefabName);
                if (prefab == null || prefab.GetComponent<ZNetView>() == null)
                {
                    missing.Add(entry.PrefabName);
                    continue;
                }

                pieces.Add(new PlanPiece(index, prefab, GetShape(prefab), entry.LocalPosition - anchor, entry.LocalRotation, entry.Scale));
            }

            float groundY = -loadOffset;
            if (pieces.Count > 0 && pieces.All(piece => piece.Min.y > groundY + GroundTolerance))
            {
                groundY = pieces.Min(piece => piece.Min.y);
            }

            foreach (PlanPiece piece in pieces)
            {
                piece.Kind = Classify(piece.Prefab);
                piece.TouchesGround = piece.Min.y <= groundY + GroundTolerance;
            }

            List<float> storeys = FindStoreys(pieces, groundY);
            AssignStoreys(pieces, storeys);
            MoveOutsidePieces(pieces);
            Connect(pieces);

            List<int> order = new(pieces.Count);
            List<BuildPlanStage> stages = new();
            List<PlanPiece> unsupported = new();
            bool[] ready = new bool[pieces.Count];
            // A piece whose supporter comes in a later stage waits for it: it is placed in the first stage
            // after its supporter (a beam on a gable wall goes up with the walls). Only the last stage
            // places pieces that never get a supporter; those are reported as unsupported.
            List<(BuildStageKind Kind, int Storey)> sequence = StageSequence(storeys.Count)
                .Where(stage => pieces.Any(piece => piece.Kind == stage.Kind && piece.Storey == stage.Storey))
                .ToList();
            List<int> deferred = new();
            Vector2 toFront = Compass(front);
            int[] unit = new int[pieces.Count];
            for (int s = 0; s < sequence.Count; s++)
            {
                (BuildStageKind kind, int storey) = sequence[s];
                List<int> members = Enumerable.Range(0, pieces.Count)
                    .Where(i => pieces[i].Kind == kind && pieces[i].Storey == storey)
                    .Concat(deferred)
                    .ToList();
                int units = AssignUnits(pieces, members, toFront, unit);
                List<int> grown = Grow(pieces, members, kind, ready, s == sequence.Count - 1, unsupported, toFront, unit, out deferred);
                if (grown.Count == 0)
                {
                    continue;
                }

                int first = order.Count;
                order.AddRange(grown);
                stages.Add(new BuildPlanStage(
                    StageName(kind, storey, storeys.Count),
                    kind,
                    storey,
                    first,
                    order.Count - 1,
                    units,
                    grown.Aggregate(Vector3.zero, (sum, i) => sum + pieces[i].Centre) / grown.Count));
            }

            string planPath = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".plan.json");
            JObject json = new()
            {
                ["blueprint"] = Path.GetFileName(path),
                ["name"] = blueprint.Name,
                ["pieces"] = order.Count,
                ["missingPrefabs"] = new JArray(missing),
                ["front"] = Round(front),
                ["groundY"] = Round(groundY),
                ["storeyLevels"] = new JArray(storeys.Select(Round)),
                ["stages"] = new JArray(stages.Select((stage, i) => new JObject
                {
                    ["stage"] = i + 1,
                    ["name"] = stage.Name,
                    ["kind"] = stage.Kind.ToString(),
                    ["storey"] = stage.Storey + 1,
                    ["first"] = stage.First,
                    ["last"] = stage.Last,
                    ["count"] = stage.Last - stage.First + 1,
                    ["units"] = stage.Units,
                    ["centre"] = Vector(stage.Centre)
                })),
                ["unsupported"] = new JObject
                {
                    ["count"] = unsupported.Count,
                    ["pieces"] = new JArray(unsupported.Select(piece => new JObject
                    {
                        ["index"] = piece.Index,
                        ["prefab"] = piece.Prefab.name,
                        ["kind"] = piece.Kind.ToString(),
                        ["centre"] = Vector(piece.Centre)
                    }))
                },
                ["order"] = new JArray(order.Select(i => new JObject
                {
                    ["index"] = pieces[i].Index,
                    ["prefab"] = pieces[i].Prefab.name,
                    ["kind"] = pieces[i].Kind.ToString(),
                    ["storey"] = pieces[i].Storey + 1,
                    ["unit"] = unit[i],
                    ["min"] = Vector(pieces[i].Min),
                    ["max"] = Vector(pieces[i].Max)
                }))
            };
            plan = new BuildPlan(planPath, order.Select(i => pieces[i].Index).ToList(), stages, unsupported.Count, json);
            Write(plan);

            ValheimCreativePlugin.ModLogger.LogInfo(
                $"Build plan for {Path.GetFileName(path)}: {order.Count} piece(s), {storeys.Count} storey(s) at {string.Join(", ", storeys.Select(level => Round(level).ToString(CultureInfo.InvariantCulture)))}, " +
                $"{stages.Count} stage(s), {unsupported.Count} unsupported, {missing.Count} missing prefab(s). Wrote {planPath}.");
            foreach (BuildPlanStage stage in stages)
            {
                ValheimCreativePlugin.ModLogger.LogInfo(
                    $"Build plan stage {stage.Name}: order {stage.First}-{stage.Last} ({stage.Last - stage.First + 1} piece(s)), {stage.Units} unit(s), centre {Format(stage.Centre)}.");
            }

            foreach (PlanPiece piece in unsupported)
            {
                ValheimCreativePlugin.ModLogger.LogInfo(
                    $"Build plan unsupported piece: index {piece.Index} {piece.Prefab.name} ({piece.Kind}) at {Format(piece.Centre)}.");
            }

            return true;
        }

        internal static void Write(BuildPlan plan)
        {
            File.WriteAllText(plan.Path, plan.Json.ToString());
        }

        internal static string Format(Vector3 value)
        {
            return string.Format(CultureInfo.InvariantCulture, "({0:0.##}, {1:0.##}, {2:0.##})", value.x, value.y, value.z);
        }

        internal static JArray Vector(Vector3 value)
        {
            return new JArray(Round(value.x), Round(value.y), Round(value.z));
        }

        private static float Round(float value)
        {
            return (float)Math.Round(value, 2);
        }

        /// <summary>
        /// Storey by storey: the frame and walls, then the inside of that storey (openings, stations, furniture, decor)
        /// while it is still open to view, then the floor of the next storey. The roofs follow, and the outside comes last.
        /// </summary>
        private static IEnumerable<(BuildStageKind Kind, int Storey)> StageSequence(int storeyCount)
        {
            yield return (BuildStageKind.Foundation, 0);
            for (int storey = 0; storey < storeyCount; storey++)
            {
                yield return (BuildStageKind.Frame, storey);
                yield return (BuildStageKind.Walls, storey);
                yield return (BuildStageKind.Openings, storey);
                yield return (BuildStageKind.Stations, storey);
                yield return (BuildStageKind.Furniture, storey);
                yield return (BuildStageKind.Decor, storey);
                yield return (BuildStageKind.Floor, storey);
            }

            for (int storey = 0; storey < storeyCount; storey++)
            {
                yield return (BuildStageKind.Roof, storey);
            }

            yield return (BuildStageKind.Outside, 0);
        }

        private static string StageName(BuildStageKind kind, int storey, int storeyCount)
        {
            string name = kind switch
            {
                BuildStageKind.Stations => "Stations",
                BuildStageKind.Decor => "Decor and lights",
                _ => kind.ToString()
            };
            if (storeyCount < 2 || kind == BuildStageKind.Foundation || kind == BuildStageKind.Outside)
            {
                return name;
            }

            // A Floor stage in storey N lays the floor of storey N + 1.
            int shown = kind == BuildStageKind.Floor ? storey + 2 : storey + 1;
            return $"{name} (storey {shown})";
        }

        private static BuildStageKind Classify(GameObject prefab)
        {
            string name = prefab.name.ToLowerInvariant();
            Piece? piece = prefab.GetComponent<Piece>();
            if (piece == null || piece.m_resources == null || piece.m_resources.Length == 0 ||
                Has(name, "fence", "stake", "sapling", "banner", "flag") ||
                prefab.GetComponent<Plant>() != null || prefab.GetComponent<Pickable>() != null)
            {
                return BuildStageKind.Outside;
            }

            if (prefab.GetComponent<CraftingStation>() != null || prefab.GetComponent<StationExtension>() != null ||
                prefab.GetComponent<Smelter>() != null || prefab.GetComponent<Fermenter>() != null ||
                prefab.GetComponent<CookingStation>() != null || prefab.GetComponent<Beehive>() != null ||
                prefab.GetComponent<TeleportWorld>() != null)
            {
                return BuildStageKind.Stations;
            }

            if (Has(name, "roof_top") || (Has(name, "roof") && !Has(name, "wall_roof")))
            {
                return BuildStageKind.Roof;
            }

            if (Has(name, "door", "gate", "window", "stair", "ladder", "hatch") || prefab.GetComponent<Door>() != null)
            {
                return BuildStageKind.Openings;
            }

            if (Has(name, "wall"))
            {
                return BuildStageKind.Walls;
            }

            if (Has(name, "pole", "beam", "log", "pillar", "column"))
            {
                return BuildStageKind.Frame;
            }

            if (Has(name, "floor", "foundation"))
            {
                return BuildStageKind.Floor;
            }

            if (prefab.GetComponent<Fireplace>() != null || prefab.GetComponentInChildren<Light>(true) != null)
            {
                return BuildStageKind.Decor;
            }

            if (piece.m_category == Piece.PieceCategory.Furniture)
            {
                return prefab.GetComponent<Bed>() != null || prefab.GetComponent<Container>() != null || Has(name, "chair", "table", "bench", "stool", "throne", "bed")
                    ? BuildStageKind.Furniture
                    : BuildStageKind.Decor;
            }

            if (piece.m_category == Piece.PieceCategory.BuildingWorkbench || piece.m_category == Piece.PieceCategory.BuildingStonecutter)
            {
                return ClassifyByShape(prefab);
            }

            return BuildStageKind.Decor;
        }

        /// <summary>Building pieces with an unknown name: a flat plate is a floor, a long thin piece is frame, anything else is wall.</summary>
        private static BuildStageKind ClassifyByShape(GameObject prefab)
        {
            Vector3 size = GetShape(prefab).Size;
            float thin = Mathf.Min(size.x, size.z);
            float wide = Mathf.Max(size.x, size.z);
            if (size.y < 0.4f && thin > 1f)
            {
                return BuildStageKind.Floor;
            }

            if ((size.y > 1.5f && wide < 0.6f) || (size.y < 0.6f && thin < 0.6f && wide > 1.5f))
            {
                return BuildStageKind.Frame;
            }

            return BuildStageKind.Walls;
        }

        private static bool Has(string name, params string[] parts)
        {
            return parts.Any(part => name.Contains(part));
        }

        /// <summary>
        /// Storey levels are floor heights where the floor pieces cover at least a quarter of the area of the
        /// largest floor level. Floors are grouped in height bins, so a staircase of floor tiles does not join
        /// two levels. The lowest level is the ground storey.
        /// </summary>
        private static List<float> FindStoreys(List<PlanPiece> pieces, float groundY)
        {
            List<List<PlanPiece>> bins = pieces
                .Where(piece => piece.Kind == BuildStageKind.Floor)
                .GroupBy(piece => Mathf.RoundToInt(piece.Max.y / StoreyBin))
                .OrderBy(bin => bin.Key)
                .Select(bin => bin.ToList())
                .ToList();
            float largest = bins.Count == 0 ? 0f : bins.Max(Area);
            List<float> levels = new();
            List<float> weights = new();
            foreach (List<PlanPiece> bin in bins.Where(bin => Area(bin) >= largest * 0.25f))
            {
                float level = bin.Average(piece => piece.Max.y);
                float area = Area(bin);
                if (levels.Count > 0 && level - levels[levels.Count - 1] <= StoreyGap)
                {
                    int last = levels.Count - 1;
                    levels[last] = (levels[last] * weights[last] + level * area) / (weights[last] + area);
                    weights[last] += area;
                    continue;
                }

                levels.Add(level);
                weights.Add(area);
            }

            if (levels.Count == 0)
            {
                levels.Add(groundY);
            }

            return levels;
        }

        private static float Area(List<PlanPiece> floors)
        {
            return floors.Sum(piece => (piece.Max.x - piece.Min.x) * (piece.Max.z - piece.Min.z));
        }

        private static void AssignStoreys(List<PlanPiece> pieces, List<float> storeys)
        {
            float groundFloor = storeys[0];
            foreach (PlanPiece piece in pieces)
            {
                bool structure = piece.Kind == BuildStageKind.Floor || piece.Kind == BuildStageKind.Walls || piece.Kind == BuildStageKind.Frame;
                if (structure && piece.Max.y <= groundFloor + GroundTolerance)
                {
                    piece.Kind = BuildStageKind.Foundation;
                    piece.Storey = 0;
                    continue;
                }

                if (piece.Kind == BuildStageKind.Outside)
                {
                    piece.Storey = 0;
                    continue;
                }

                // A floor tile between storey levels is a step or a landing.
                if (piece.Kind == BuildStageKind.Floor && storeys.All(level => Mathf.Abs(piece.Max.y - level) > GroundTolerance))
                {
                    piece.Kind = BuildStageKind.Openings;
                }

                float reference = piece.Kind == BuildStageKind.Floor ? piece.Max.y : piece.Min.y;
                int storey = 0;
                for (int i = 1; i < storeys.Count; i++)
                {
                    if (storeys[i] <= reference + GroundTolerance)
                    {
                        storey = i;
                    }
                }

                piece.Storey = piece.Kind == BuildStageKind.Floor ? Math.Max(0, storey - 1) : storey;
            }
        }

        /// <summary>Decor and furniture outside the footprint of the foundation, floors and walls belong to the outside stage.</summary>
        private static void MoveOutsidePieces(List<PlanPiece> pieces)
        {
            List<PlanPiece> shell = pieces
                .Where(piece => piece.Kind == BuildStageKind.Foundation || piece.Kind == BuildStageKind.Floor || piece.Kind == BuildStageKind.Walls)
                .ToList();
            if (shell.Count == 0)
            {
                return;
            }

            float minX = shell.Min(piece => piece.Min.x) - FootprintMargin;
            float maxX = shell.Max(piece => piece.Max.x) + FootprintMargin;
            float minZ = shell.Min(piece => piece.Min.z) - FootprintMargin;
            float maxZ = shell.Max(piece => piece.Max.z) + FootprintMargin;
            foreach (PlanPiece piece in pieces)
            {
                if ((piece.Kind == BuildStageKind.Decor || piece.Kind == BuildStageKind.Furniture) &&
                    (piece.Centre.x < minX || piece.Centre.x > maxX || piece.Centre.z < minZ || piece.Centre.z > maxZ))
                {
                    piece.Kind = BuildStageKind.Outside;
                    piece.Storey = 0;
                }
            }
        }

        /// <summary>
        /// Two pieces are neighbours when their bounds touch or two of their snap points meet.
        /// A neighbour supports a piece when they share a snap point or the neighbour starts no higher than the piece.
        /// </summary>
        private static void Connect(List<PlanPiece> pieces)
        {
            Dictionary<Vector3Int, List<int>> snapCells = new();
            for (int i = 0; i < pieces.Count; i++)
            {
                foreach (Vector3 point in pieces[i].SnapPoints)
                {
                    Vector3Int cell = SnapCell(point);
                    if (!snapCells.TryGetValue(cell, out List<int> list))
                    {
                        list = new List<int>();
                        snapCells[cell] = list;
                    }

                    list.Add(i);
                }
            }

            for (int i = 0; i < pieces.Count; i++)
            {
                PlanPiece a = pieces[i];
                HashSet<int> snapped = new();
                foreach (Vector3 point in a.SnapPoints)
                {
                    Vector3Int cell = SnapCell(point);
                    for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                    for (int z = -1; z <= 1; z++)
                    {
                        if (!snapCells.TryGetValue(cell + new Vector3Int(x, y, z), out List<int> others))
                        {
                            continue;
                        }

                        foreach (int j in others)
                        {
                            if (j != i && pieces[j].SnapPoints.Any(other => (other - point).sqrMagnitude <= SnapTolerance * SnapTolerance))
                            {
                                snapped.Add(j);
                            }
                        }
                    }
                }

                for (int j = 0; j < pieces.Count; j++)
                {
                    if (j == i)
                    {
                        continue;
                    }

                    PlanPiece b = pieces[j];
                    bool touches = a.Min.x <= b.Max.x + TouchTolerance && b.Min.x <= a.Max.x + TouchTolerance &&
                                   a.Min.y <= b.Max.y + TouchTolerance && b.Min.y <= a.Max.y + TouchTolerance &&
                                   a.Min.z <= b.Max.z + TouchTolerance && b.Min.z <= a.Max.z + TouchTolerance;
                    if (!touches && !snapped.Contains(j))
                    {
                        continue;
                    }

                    // a supports b
                    if (snapped.Contains(j) || a.Min.y <= b.Min.y + TouchTolerance)
                    {
                        a.Supports.Add(j);
                    }
                }
            }
        }

        private static Vector3Int SnapCell(Vector3 point)
        {
            return new Vector3Int(
                Mathf.FloorToInt(point.x / (SnapTolerance * 2f)),
                Mathf.FloorToInt(point.y / (SnapTolerance * 2f)),
                Mathf.FloorToInt(point.z / (SnapTolerance * 2f)));
        }

        /// <summary>
        /// Orders one stage like a person working along it: start at the corner nearest the minimum X and Z,
        /// then always take the supported piece nearest the last placed piece. Height changes cost more than
        /// moving along, so a stage finishes a course before it climbs (roofs go eaves to ridge).
        /// Pieces with no supporter yet are returned in <paramref name="deferred"/>, except in the last stage.
        /// </summary>
        private static List<int> Grow(
            List<PlanPiece> pieces,
            List<int> members,
            BuildStageKind kind,
            bool[] ready,
            bool lastStage,
            List<PlanPiece> unsupported,
            Vector2 toFront,
            int[] unit,
            out List<int> deferred)
        {
            float climbCost = kind == BuildStageKind.Roof ? 4f : 2f;
            HashSet<int> remaining = new(members);
            List<int> grown = new(members.Count);
            Vector3? cursor = null;
            while (remaining.Count > 0)
            {
                int best = -1;
                float bestScore = float.MaxValue;
                bool bestSupported = false;
                foreach (int i in remaining)
                {
                    PlanPiece piece = pieces[i];
                    bool supported = piece.TouchesGround || ready[i];
                    // Start at the back (farthest from the viewer), then grow to the nearest piece. A stage with a
                    // repeated pattern finishes one unit before the next: the unit rank outweighs any distance.
                    float score = cursor.HasValue
                        ? HorizontalDistance(cursor.Value, piece.Centre) + climbCost * Mathf.Abs(piece.Centre.y - cursor.Value.y)
                        : Vector2.Dot(new Vector2(piece.Centre.x, piece.Centre.z), toFront) + climbCost * piece.Min.y;
                    score += UnitWeight * unit[i];
                    if (!supported)
                    {
                        // Only taken in the last stage, when no supported piece is left: lowest first.
                        score = UnsupportedWeight + piece.Min.y * 100f + score * 0.01f;
                    }

                    if (score < bestScore)
                    {
                        best = i;
                        bestScore = score;
                        bestSupported = supported;
                    }
                }

                if (!bestSupported && !lastStage)
                {
                    break;
                }

                PlanPiece chosen = pieces[best];
                if (!bestSupported)
                {
                    unsupported.Add(chosen);
                }

                remaining.Remove(best);
                foreach (int supported in chosen.Supports)
                {
                    ready[supported] = true;
                }

                cursor = chosen.Centre;
                grown.Add(best);
            }

            deferred = remaining.ToList();
            return grown;
        }

        /// <summary>The unit vector (x east, y north) that points to a compass bearing.</summary>
        private static Vector2 Compass(float bearing)
        {
            float radians = bearing * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
        }

        /// <summary>
        /// Finds a repeated pattern in a stage: the largest k (8, 6, 4, 3 or 2) for which turning the stage by 360/k
        /// degrees about its centre puts at least 90% of its pieces on a piece of the same prefab. The stage is then cut
        /// into k equal sectors, with the edges placed where they cut the fewest pieces, and each sector is one unit.
        /// Units are ranked from the back (away from the viewer) to the front; pieces at the centre come first (rank 0).
        /// Writes the rank of each member to <paramref name="unit"/> and returns k, or 1 when there is no pattern.
        /// </summary>
        private static int AssignUnits(List<PlanPiece> pieces, List<int> members, Vector2 toFront, int[] unit)
        {
            foreach (int i in members)
            {
                unit[i] = 0;
            }

            if (members.Count < 4)
            {
                return 1;
            }

            Vector2 centre = members.Aggregate(Vector2.zero, (sum, i) => sum + Flat(pieces[i].Centre)) / members.Count;
            int k = new[] { 8, 6, 4, 3, 2 }.FirstOrDefault(n => members.Count >= 2 * n && Matches(pieces, members, centre, n) >= PatternMatch);
            if (k == 0)
            {
                return 1;
            }

            float width = 360f / k;
            List<(int Index, float Bearing)> around = members
                .Where(i => (Flat(pieces[i].Centre) - centre).magnitude > CoreRadius)
                .Select(i => (i, Bearing(Flat(pieces[i].Centre) - centre)))
                .ToList();
            float offset = 0f;
            int fewest = int.MaxValue;
            for (float candidate = 0f; candidate < width; candidate += 1f)
            {
                int cut = around.Count(piece =>
                {
                    float within = Mathf.Repeat(piece.Bearing - candidate, width);
                    return Mathf.Min(within, width - within) < BoundaryDegrees;
                });
                if (cut < fewest)
                {
                    fewest = cut;
                    offset = candidate;
                }
            }

            float back = Bearing(-toFront);
            List<int> sectorsBackToFront = Enumerable.Range(0, k)
                .OrderBy(sector => Mathf.Abs(Mathf.DeltaAngle(offset + (sector + 0.5f) * width, back)))
                .ThenBy(sector => Mathf.DeltaAngle(back, offset + (sector + 0.5f) * width))
                .ToList();
            foreach ((int index, float bearing) in around)
            {
                int sector = Mathf.FloorToInt(Mathf.Repeat(bearing - offset, 360f) / width) % k;
                unit[index] = sectorsBackToFront.IndexOf(sector) + 1;
            }

            return k;
        }

        private static float Matches(List<PlanPiece> pieces, List<int> members, Vector2 centre, int k)
        {
            float angle = 2f * Mathf.PI / k;
            float cos = Mathf.Cos(angle);
            float sin = Mathf.Sin(angle);
            int matched = members.Count(i =>
            {
                Vector2 offset = Flat(pieces[i].Centre) - centre;
                Vector2 turned = centre + new Vector2(offset.x * cos - offset.y * sin, offset.x * sin + offset.y * cos);
                return members.Any(j => pieces[j].Prefab == pieces[i].Prefab &&
                    (Flat(pieces[j].Centre) - turned).magnitude < PatternTolerance &&
                    Mathf.Abs(pieces[j].Centre.y - pieces[i].Centre.y) < PatternTolerance);
            });
            return matched / (float)members.Count;
        }

        private static Vector2 Flat(Vector3 value)
        {
            return new Vector2(value.x, value.z);
        }

        /// <summary>Compass bearing in degrees (0 north, 90 east) of a flat direction (x east, y north).</summary>
        private static float Bearing(Vector2 direction)
        {
            return Mathf.Repeat(Mathf.Atan2(direction.x, direction.y) * Mathf.Rad2Deg, 360f);
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x;
            float z = a.z - b.z;
            return Mathf.Sqrt(x * x + z * z);
        }

        private static PrefabShape GetShape(GameObject prefab)
        {
            if (Shapes.TryGetValue(prefab.name, out PrefabShape shape))
            {
                return shape;
            }

            Matrix4x4 toRoot = prefab.transform.worldToLocalMatrix;
            Bounds? bounds = null;
            foreach (Collider collider in prefab.GetComponentsInChildren<Collider>())
            {
                if (!collider.isTrigger && TryGetLocalBox(collider, out Bounds box))
                {
                    bounds = Encapsulate(bounds, toRoot * collider.transform.localToWorldMatrix, box);
                }
            }

            if (bounds == null)
            {
                foreach (MeshFilter filter in prefab.GetComponentsInChildren<MeshFilter>())
                {
                    if (filter.sharedMesh != null)
                    {
                        bounds = Encapsulate(bounds, toRoot * filter.transform.localToWorldMatrix, filter.sharedMesh.bounds);
                    }
                }
            }

            List<Vector3> snapPoints = new();
            foreach (Transform child in prefab.transform)
            {
                if (child.CompareTag("snappoint"))
                {
                    snapPoints.Add(toRoot.MultiplyPoint3x4(child.position));
                }
            }

            shape = new PrefabShape(bounds ?? new Bounds(Vector3.up * 0.25f, Vector3.one * 0.5f), snapPoints);
            Shapes[prefab.name] = shape;
            return shape;
        }

        private static bool TryGetLocalBox(Collider collider, out Bounds box)
        {
            switch (collider)
            {
                case BoxCollider boxCollider:
                    box = new Bounds(boxCollider.center, boxCollider.size);
                    return true;
                case SphereCollider sphere:
                    box = new Bounds(sphere.center, Vector3.one * sphere.radius * 2f);
                    return true;
                case CapsuleCollider capsule:
                    Vector3 size = Vector3.one * capsule.radius * 2f;
                    size[capsule.direction] = Mathf.Max(capsule.height, capsule.radius * 2f);
                    box = new Bounds(capsule.center, size);
                    return true;
                case MeshCollider meshCollider when meshCollider.sharedMesh != null:
                    box = meshCollider.sharedMesh.bounds;
                    return true;
                default:
                    box = default;
                    return false;
            }
        }

        private static Bounds Encapsulate(Bounds? bounds, Matrix4x4 matrix, Bounds box)
        {
            Bounds result = bounds ?? new Bounds(matrix.MultiplyPoint3x4(box.center), Vector3.zero);
            foreach (Vector3 corner in Corners(box))
            {
                result.Encapsulate(matrix.MultiplyPoint3x4(corner));
            }

            return result;
        }

        private static IEnumerable<Vector3> Corners(Bounds box)
        {
            Vector3 min = box.min;
            Vector3 max = box.max;
            for (int i = 0; i < 8; i++)
            {
                yield return new Vector3((i & 1) == 0 ? min.x : max.x, (i & 2) == 0 ? min.y : max.y, (i & 4) == 0 ? min.z : max.z);
            }
        }

        private sealed class PrefabShape
        {
            internal PrefabShape(Bounds bounds, List<Vector3> snapPoints)
            {
                Bounds = bounds;
                SnapPoints = snapPoints;
            }

            internal Bounds Bounds { get; }
            internal Vector3 Size => Bounds.size;
            internal List<Vector3> SnapPoints { get; }
        }

        private sealed class PlanPiece
        {
            internal PlanPiece(int index, GameObject prefab, PrefabShape shape, Vector3 position, Quaternion rotation, Vector3 scale)
            {
                Index = index;
                Prefab = prefab;
                Matrix4x4 matrix = Matrix4x4.TRS(position, rotation, scale);
                Bounds bounds = Encapsulate(null, matrix, shape.Bounds);
                Min = bounds.min;
                Max = bounds.max;
                Centre = bounds.center;
                SnapPoints = shape.SnapPoints.Select(point => matrix.MultiplyPoint3x4(point)).ToList();
            }

            internal int Index { get; }
            internal GameObject Prefab { get; }
            internal Vector3 Min { get; }
            internal Vector3 Max { get; }
            internal Vector3 Centre { get; }
            internal List<Vector3> SnapPoints { get; }
            internal List<int> Supports { get; } = new();
            internal BuildStageKind Kind { get; set; }
            internal int Storey { get; set; }
            internal bool TouchesGround { get; set; }
        }
    }
}
