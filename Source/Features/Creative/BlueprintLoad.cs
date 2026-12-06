using System.Collections.Generic;
using UnityEngine;

namespace ValheimCreative.Features.Creative
{
    internal sealed class BlueprintPlacement
    {
        internal BlueprintPlacement(GameObject prefab, Vector3 position, Quaternion rotation, Vector3 scale, string data)
        {
            Prefab = prefab;
            Position = position;
            Rotation = rotation;
            Scale = scale;
            Data = data;
        }

        internal GameObject Prefab { get; }
        internal Vector3 Position { get; }
        internal Quaternion Rotation { get; }
        internal Vector3 Scale { get; }
        internal string Data { get; }
    }

    internal sealed class BlueprintLoad
    {
        internal BlueprintLoad(
            string blueprintName,
            string slotId,
            Vector3 origin,
            long creatorId,
            Splatform.PlatformUserID platformId,
            List<BlueprintPlacement> placements,
            List<string> missingPrefabs,
            Heightmap.Biome? metadataBiome)
        {
            BlueprintName = blueprintName;
            SlotId = slotId;
            Origin = origin;
            CreatorId = creatorId;
            PlatformId = platformId;
            Placements = placements;
            MissingPrefabs = missingPrefabs;
            MetadataBiome = metadataBiome;
        }

        internal string BlueprintName { get; }
        internal string SlotId { get; }
        internal Vector3 Origin { get; }
        internal long CreatorId { get; }
        internal Splatform.PlatformUserID PlatformId { get; }
        internal List<BlueprintPlacement> Placements { get; }
        internal List<string> MissingPrefabs { get; }
        internal Heightmap.Biome? MetadataBiome { get; }
    }
}
