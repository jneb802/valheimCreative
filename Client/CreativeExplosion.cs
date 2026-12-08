using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace ValheimCreative.Client
{
    /// <summary>
    /// Experiment (odin#428): the console command creative_explode breaks every build piece inside a radius and throws
    /// a visual copy of each piece outward from a centre point.
    ///
    /// The real pieces are removed from the world at once. Each copy is a plain object with only the piece's meshes, so it
    /// has no network data and no colliders. A small simulation moves it (gravity, one ground ray per frame, bounce,
    /// then it topples flat and stops), so overlapping copies never push each other apart. Each copy is reported to
    /// cameraTools as a replay visual, and a builder rebuilds the same copy from the prefab in a replay.
    /// </summary>
    internal sealed class CreativeExplosion : MonoBehaviour
    {
        internal const string DebrisPrefix = "creative_debris:";
        private const string DefaultFx = "fx_unstablelavarock_explosion";
        private static readonly int SurfaceMask = LayerMask.GetMask("terrain", "piece", "static_solid");

        private static CreativeExplosion? _instance;
        private static MethodInfo? _replayVisual;
        private static bool _hooksBound;
        private readonly List<Debris> _debris = new();
        private float _gravity = 9.81f;

        private sealed class Settings
        {
            public float Radius = 20f;
            public float Force = 14f;
            public Vector3? Center;
            public float Up = 0.6f;
            public float Wave = 35f;
            public float Spin = 360f;
            public float Gravity = 9.81f;
            public string Fx = DefaultFx;
            public float FxScale = 3f;
            public int FxCount = 5;
            public int Dust = 30;
            public int Seed = 428;
        }

        private sealed class Debris
        {
            public GameObject Root = null!;
            public Vector3 Velocity;
            public Vector3 Spin;
            public Vector3 Size;
            public float Delay;
            public bool Resting;
            public float RestTime;
        }

        internal static void Register()
        {
            new Terminal.ConsoleCommand("creative_explode",
                "Experiment: creative_explode [radius] [force] [x y z] [up=0.6] [wave=35] [spin=360] [gravity=9.81] [fx=name|none] " +
                "[fxscale=3] [fxcount=5] [dust=30] [seed=428]. Breaks every piece within radius of the point and throws it outward. " +
                "Without x y z the centre is the middle of the pieces within radius of the player. creative_explode clear removes the debris.",
                new Terminal.ConsoleEvent(Run));
        }

        private static void Run(Terminal.ConsoleEventArgs args)
        {
            try
            {
                if (args.Length > 1 && args[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
                {
                    int cleared = _instance != null ? _instance.Clear() : 0;
                    Reply(args, $"Removed {cleared} debris object(s).");
                    return;
                }

                if (Player.m_localPlayer == null || ZNetScene.instance == null)
                {
                    Reply(args, "Enter a world first.");
                    return;
                }

                Settings settings = Parse(args);
                if (_instance == null)
                {
                    _instance = new GameObject("CreativeExplosion").AddComponent<CreativeExplosion>();
                    DontDestroyOnLoad(_instance.gameObject);
                }

                Reply(args, _instance.Explode(settings));
            }
            catch (Exception error)
            {
                Reply(args, "creative_explode failed: " + error.Message);
                CreativeTerrainClient.Log.LogWarning("creative_explode failed: " + error);
            }
        }

        private static Settings Parse(Terminal.ConsoleEventArgs args)
        {
            Settings settings = new();
            List<float> numbers = new();
            for (int index = 1; index < args.Length; index++)
            {
                string word = args[index];
                int equals = word.IndexOf('=');
                if (equals < 0)
                {
                    numbers.Add(Number(word, word));
                    continue;
                }

                string key = word.Substring(0, equals).ToLowerInvariant();
                string value = word.Substring(equals + 1);
                switch (key)
                {
                    case "up": settings.Up = Number(value, word); break;
                    case "wave": settings.Wave = Number(value, word); break;
                    case "spin": settings.Spin = Number(value, word); break;
                    case "gravity": settings.Gravity = Number(value, word); break;
                    case "fx": settings.Fx = value; break;
                    case "fxscale": settings.FxScale = Number(value, word); break;
                    case "fxcount": settings.FxCount = (int)Number(value, word); break;
                    case "dust": settings.Dust = (int)Number(value, word); break;
                    case "seed": settings.Seed = (int)Number(value, word); break;
                    default: throw new ArgumentException($"unknown option '{word}'");
                }
            }

            if (numbers.Count > 0) settings.Radius = numbers[0];
            if (numbers.Count > 1) settings.Force = numbers[1];
            if (numbers.Count == 5) settings.Center = new Vector3(numbers[2], numbers[3], numbers[4]);
            else if (numbers.Count != 0 && numbers.Count != 1 && numbers.Count != 2)
                throw new ArgumentException("give radius, force and then all three of x y z");
            return settings;
        }

        private static float Number(string text, string word)
        {
            if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                throw new ArgumentException($"'{word}' is not a number");
            return value;
        }

        private static void Reply(Terminal.ConsoleEventArgs args, string line)
        {
            args.Context?.AddString(line);
            CreativeTerrainClient.Log.LogInfo("[creative_explode] " + line);
        }

        private string Explode(Settings settings)
        {
            BindReplayHooks();
            _gravity = settings.Gravity;
            Vector3 center = settings.Center ?? FindCenter(Player.m_localPlayer.transform.position, settings.Radius);
            List<Piece> pieces = new();
            Piece.GetAllPiecesInRadius(center, settings.Radius, pieces);
            pieces = pieces.Where(piece => piece != null && piece.GetComponent<ZNetView>() is ZNetView view && view.IsValid() &&
                piece.GetComponent<Character>() == null).ToList();
            if (pieces.Count == 0) return $"No pieces within {settings.Radius:0.#} m of {Format(center)}.";

            System.Random random = new(settings.Seed);
            int dustEvery = settings.Dust > 0 ? Mathf.Max(1, pieces.Count / settings.Dust) : int.MaxValue;
            int created = 0;
            for (int index = 0; index < pieces.Count; index++)
            {
                Piece piece = pieces[index];
                string prefabName = Utils.GetPrefabName(piece.gameObject);
                GameObject? prefab = ZNetScene.instance.GetPrefab(prefabName);
                Transform source = piece.transform;
                Vector3 localCenter = Vector3.zero;
                Vector3 size = Vector3.zero;
                GameObject? root = prefab != null ? BuildCopy(prefab, DebrisPrefix + prefabName, out localCenter, out size) : null;
                if (root != null)
                {
                    root.transform.position = source.TransformPoint(localCenter);
                    root.transform.rotation = source.rotation;
                    root.transform.localScale = source.lossyScale;
                    size = Vector3.Scale(size, source.lossyScale);
                    _debris.Add(Launch(root, size, center, settings, random));
                    ReportVisual(root, root.name);
                    created++;
                }

                if (index % dustEvery == 0)
                    piece.GetComponent<WearNTear>()?.m_destroyedEffect.Create(source.position, source.rotation);

                ZNetView view = piece.GetComponent<ZNetView>();
                if (!view.IsOwner()) view.ClaimOwnership();
                ZNetScene.instance.Destroy(piece.gameObject);
            }

            int fx = PlayFx(center, settings, random);
            return $"Exploded {pieces.Count} piece(s) at {Format(center)} radius {settings.Radius:0.#} force {settings.Force:0.#}: " +
                $"{created} debris, {fx} blast effect(s), replay hooks {(_replayVisual != null ? "on" : "off")}.";
        }

        // The middle of the pieces near the player, at the height of the lowest piece plus 1.5 m.
        private static Vector3 FindCenter(Vector3 around, float radius)
        {
            List<Piece> pieces = new();
            Piece.GetAllPiecesInRadius(around, radius, pieces);
            if (pieces.Count == 0) return around;
            Bounds bounds = new(pieces[0].transform.position, Vector3.zero);
            foreach (Piece piece in pieces) bounds.Encapsulate(piece.transform.position);
            return new Vector3(bounds.center.x, bounds.min.y + 1.5f, bounds.center.z);
        }

        private static Debris Launch(GameObject root, Vector3 size, Vector3 center, Settings settings, System.Random random)
        {
            Vector3 offset = root.transform.position - center;
            float distance = offset.magnitude;
            Vector3 direction = distance > 0.01f ? offset / distance : RandomUnit(random);
            direction = (direction + Vector3.up * settings.Up + RandomUnit(random) * 0.25f).normalized;
            float falloff = Mathf.Lerp(1f, 0.5f, Mathf.Clamp01(distance / Mathf.Max(settings.Radius, 0.1f)));
            float speed = settings.Force * falloff * Range(random, 0.75f, 1.25f);
            // Heavy pieces fly a little less far than light ones.
            float volume = Mathf.Max(size.x * size.y * size.z, 0.05f);
            speed *= Mathf.Clamp(1.2f - 0.08f * Mathf.Log(volume + 1f, 2f), 0.6f, 1.2f);
            return new Debris
            {
                Root = root,
                Size = size,
                Velocity = direction * speed,
                Spin = RandomUnit(random) * settings.Spin * Range(random, 0.4f, 1.2f) * falloff,
                Delay = settings.Wave > 0f ? distance / settings.Wave : 0f
            };
        }

        private int PlayFx(Vector3 center, Settings settings, System.Random random)
        {
            if (settings.Fx.Equals("none", StringComparison.OrdinalIgnoreCase) || settings.FxCount <= 0) return 0;
            GameObject? prefab = ZNetScene.instance.GetPrefab(settings.Fx);
            if (prefab == null)
            {
                CreativeTerrainClient.Log.LogWarning($"[creative_explode] Effect prefab {settings.Fx} was not found.");
                return 0;
            }

            EffectList effects = new()
            {
                m_effectPrefabs = new[] { new EffectList.EffectData { m_prefab = prefab, m_enabled = true, m_scale = true } }
            };
            for (int index = 0; index < settings.FxCount; index++)
            {
                Vector3 point = index == 0 ? center : center + Vector3.Scale(RandomUnit(random), new Vector3(1f, 0.5f, 1f)) * settings.Radius * 0.35f;
                effects.Create(point, Quaternion.identity, null, settings.FxScale);
            }
            return settings.FxCount;
        }

        private void Update()
        {
            float deltaTime = Time.deltaTime;
            if (deltaTime <= 0f) return;
            for (int index = _debris.Count - 1; index >= 0; index--)
            {
                Debris debris = _debris[index];
                if (debris.Root == null) { _debris.RemoveAt(index); continue; }
                if (debris.Delay > 0f) { debris.Delay -= deltaTime; continue; }
                Step(debris, deltaTime);
            }
        }

        private void Step(Debris debris, float deltaTime)
        {
            Transform transform = debris.Root.transform;
            if (debris.Resting)
            {
                // Topple flat onto the widest face, then stop.
                if (debris.RestTime > 1.5f) return;
                debris.RestTime += deltaTime;
                transform.rotation = Quaternion.Slerp(transform.rotation, FlatRotation(transform.rotation, debris.Size), deltaTime * 4f);
                if (TryGround(transform.position, 4f, out float restGround))
                    transform.position = new Vector3(transform.position.x, restGround + HalfHeight(transform.rotation, debris.Size), transform.position.z);
                return;
            }

            debris.Velocity += Vector3.down * _gravity * deltaTime;
            Vector3 next = transform.position + debris.Velocity * deltaTime;
            transform.rotation = Quaternion.AngleAxis(debris.Spin.magnitude * deltaTime, debris.Spin.normalized) * transform.rotation;
            float half = HalfHeight(transform.rotation, debris.Size);
            if (debris.Velocity.y < 0f && TryGround(next, half + 2f + -debris.Velocity.y * deltaTime, out float ground) && next.y - half <= ground)
            {
                next.y = ground + half;
                Vector3 horizontal = new(debris.Velocity.x, 0f, debris.Velocity.z);
                float bounce = -debris.Velocity.y * 0.3f;
                horizontal *= 0.55f;
                debris.Spin *= 0.55f;
                transform.rotation = Quaternion.Slerp(transform.rotation, FlatRotation(transform.rotation, debris.Size), 0.35f);
                if (bounce < 1.2f)
                {
                    bounce = 0f;
                    horizontal *= Mathf.Exp(-8f * deltaTime);
                }

                debris.Velocity = horizontal + Vector3.up * bounce;
                if (bounce == 0f && horizontal.magnitude < 0.4f)
                {
                    debris.Resting = true;
                    debris.Velocity = Vector3.zero;
                    debris.Spin = Vector3.zero;
                }
            }

            transform.position = next;
        }

        // The highest surface under the point within the given distance: a piece or rock under it, or the terrain
        // (also found when the point is already below the terrain).
        private static bool TryGround(Vector3 point, float below, out float height)
        {
            height = float.NegativeInfinity;
            if (Physics.Raycast(point + Vector3.up, Vector3.down, out RaycastHit hit, below + 1f, SurfaceMask, QueryTriggerInteraction.Ignore))
                height = hit.point.y;
            if (ZoneSystem.instance != null && ZoneSystem.instance.GetGroundHeight(point, out float terrain) &&
                terrain >= point.y - below && terrain > height)
                height = terrain;
            return !float.IsNegativeInfinity(height);
        }

        // Half the height of a box of this size and rotation.
        private static float HalfHeight(Quaternion rotation, Vector3 size) =>
            0.5f * (Mathf.Abs((rotation * Vector3.right).y) * size.x +
                    Mathf.Abs((rotation * Vector3.up).y) * size.y +
                    Mathf.Abs((rotation * Vector3.forward).y) * size.z);

        // The nearest rotation with the box's thinnest axis pointing straight up or down.
        private static Quaternion FlatRotation(Quaternion rotation, Vector3 size)
        {
            Vector3 axis = size.x <= size.y && size.x <= size.z ? Vector3.right : size.y <= size.z ? Vector3.up : Vector3.forward;
            Vector3 world = rotation * axis;
            Vector3 target = world.y >= 0f ? Vector3.up : Vector3.down;
            return Quaternion.FromToRotation(world, target) * rotation;
        }

        private int Clear()
        {
            int count = 0;
            foreach (Debris debris in _debris)
            {
                if (debris.Root == null) continue;
                Destroy(debris.Root);
                count++;
            }

            _debris.Clear();
            return count;
        }

        /// <summary>
        /// A copy of the prefab's visible meshes, one child per mesh under a root at the centre of their bounds.
        /// The live explosion and the replay builder both call this, so the child order and poses match.
        /// </summary>
        private static GameObject? BuildCopy(GameObject prefab, string name, out Vector3 localCenter, out Vector3 size)
        {
            localCenter = Vector3.zero;
            size = Vector3.zero;
            HashSet<Renderer> lowDetail = new();
            foreach (LODGroup group in prefab.GetComponentsInChildren<LODGroup>(true))
            {
                LOD[] lods = group.GetLODs();
                for (int level = 1; level < lods.Length; level++)
                    foreach (Renderer renderer in lods[level].renderers)
                        if (renderer != null) lowDetail.Add(renderer);
            }

            Matrix4x4 toRoot = prefab.transform.worldToLocalMatrix;
            List<(Mesh Mesh, Material[] Materials, Matrix4x4 Pose)> parts = new();
            Bounds bounds = default;
            foreach (MeshRenderer renderer in prefab.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (lowDetail.Contains(renderer) || !renderer.enabled || !ActiveUnder(renderer.transform, prefab.transform)) continue;
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                Matrix4x4 pose = toRoot * renderer.transform.localToWorldMatrix;
                Bounds meshBounds = filter.sharedMesh.bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = pose.MultiplyPoint3x4(meshBounds.center + Vector3.Scale(meshBounds.extents,
                        new Vector3((corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1)));
                    if (parts.Count == 0 && corner == 0) bounds = new Bounds(point, Vector3.zero);
                    else bounds.Encapsulate(point);
                }

                parts.Add((filter.sharedMesh, renderer.sharedMaterials, pose));
            }

            if (parts.Count == 0) return null;
            localCenter = bounds.center;
            size = Vector3.Max(bounds.size, Vector3.one * 0.05f);
            GameObject root = new(name);
            Matrix4x4 shift = Matrix4x4.Translate(-localCenter);
            foreach ((Mesh mesh, Material[] materials, Matrix4x4 pose) in parts)
            {
                Matrix4x4 local = shift * pose;
                GameObject part = new(mesh.name);
                part.transform.SetParent(root.transform, false);
                part.transform.localPosition = local.GetColumn(3);
                part.transform.localRotation = local.rotation;
                part.transform.localScale = local.lossyScale;
                part.AddComponent<MeshFilter>().sharedMesh = mesh;
                part.AddComponent<MeshRenderer>().sharedMaterials = materials;
            }

            return root;
        }

        private static bool ActiveUnder(Transform node, Transform root)
        {
            for (Transform current = node; current != null; current = current.parent)
            {
                if (!current.gameObject.activeSelf) return false;
                if (current == root) return true;
            }

            return true;
        }

        // cameraTools is optional. Its ReplayHooks contract uses only Unity and system types, so bind by reflection.
        private static void BindReplayHooks()
        {
            if (_hooksBound) return;
            _hooksBound = true;
            Type? hooks = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("cameraTools.Replay.ReplayHooks", false))
                .FirstOrDefault(type => type != null);
            if (hooks == null)
            {
                CreativeTerrainClient.Log.LogInfo("[creative_explode] cameraTools is not loaded; debris will not be in replays.");
                return;
            }

            _replayVisual = hooks.GetMethod("Visual", BindingFlags.Public | BindingFlags.Static);
            MethodInfo? builder = hooks.GetMethod("Builder", BindingFlags.Public | BindingFlags.Static);
            Func<string, Vector3, Quaternion, GameObject?> build = BuildForReplay;
            builder?.Invoke(null, new object[] { DebrisPrefix, build });
        }

        internal static void RegisterReplayBuilder() => BindReplayHooks();

        private static GameObject? BuildForReplay(string name, Vector3 position, Quaternion rotation)
        {
            GameObject? prefab = ZNetScene.instance?.GetPrefab(name.Substring(DebrisPrefix.Length));
            if (prefab == null) return null;
            GameObject? root = BuildCopy(prefab, name, out _, out _);
            if (root == null) return null;
            root.transform.SetPositionAndRotation(position, rotation);
            return root;
        }

        private static void ReportVisual(GameObject root, string name)
        {
            try { _replayVisual?.Invoke(null, new object[] { root, name }); }
            catch (Exception error) { CreativeTerrainClient.Log.LogWarning("[creative_explode] Replay visual failed: " + error.Message); }
        }

        private static Vector3 RandomUnit(System.Random random)
        {
            Vector3 value;
            do value = new Vector3(Range(random, -1f, 1f), Range(random, -1f, 1f), Range(random, -1f, 1f));
            while (value.sqrMagnitude > 1f || value.sqrMagnitude < 0.0001f);
            return value.normalized;
        }

        private static float Range(System.Random random, float min, float max) => min + (float)random.NextDouble() * (max - min);

        private static string Format(Vector3 point) =>
            string.Format(CultureInfo.InvariantCulture, "({0:0.#}, {1:0.#}, {2:0.#})", point.x, point.y, point.z);
    }
}
