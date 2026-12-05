using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;

namespace Contour4Valuables;

internal sealed class StockLoot
{
    private const string StockPlacementTag = "spacejourney.contour4.valuables.stock-v1";
    private static readonly object[] StockPlacementData = { StockPlacementTag };
    private static readonly AccessTools.FieldRef<RunManager, Dictionary<string, UnityEngine.Object>> SingleplayerPool =
        AccessTools.FieldRefAccess<RunManager, Dictionary<string, UnityEngine.Object>>("singleplayerPool");
    private static readonly AccessTools.FieldRef<ValuableDirector, List<PrefabRef>> WideValuables =
        AccessTools.FieldRefAccess<ValuableDirector, List<PrefabRef>>("wideValuables");

    // DebugValuableMeshes sizes, in the stock ValuableVolume.Type order (width, height, depth).
    private static readonly Vector3[] Envelopes =
    {
        new(.25f, .25f, .25f), new(.5f, .5f, .5f), new(.825f, 1f, .825f),
        new(1.25f, 1.5f, 1.25f), new(3f, 2.4f, 1.2f), new(2.4f, 3f, 1.2f), new(1.25f, 3.5f, 1.25f)
    };

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry> byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<Value, Entry> byPricePreset = new();
    private readonly LevelValuables preset = ScriptableObject.CreateInstance<LevelValuables>();
    private readonly List<PrefabRef>[] pools;
    private static StockLoot? installed;
    private static Entry? spawning;

    internal StockLoot()
    {
        preset.name = "Valuables - Contour4";
        preset.tiny = new();
        preset.small = new();
        preset.medium = new();
        preset.big = new();
        preset.wide = new();
        preset.tall = new();
        preset.veryTall = new();
        pools = new[] { preset.tiny, preset.small, preset.medium, preset.big, preset.wide, preset.tall, preset.veryTall };
    }

    internal void Stage(string key, ValuableObject prefab, Bounds bounds, Collider[] hitboxes)
    {
        foreach (Collider collider in hitboxes)
        {
            if (!collider.enabled || collider.isTrigger)
                continue;
            Bounds shape = collider switch
            {
                BoxCollider box => new Bounds(box.center, box.size),
                MeshCollider mesh => mesh.sharedMesh.bounds,
                _ => throw new InvalidDataException($"Unsupported Contour4 collider for stock loot: {key}")
            };
            Bounds contact = Contour4ValuablesPlugin.BoundsInRoot(shape, collider.transform, prefab.transform);
            contact.Expand(2f * collider.contactOffset);
            bounds.Encapsulate(contact);
        }

        int volume = (int)prefab.volumeType;
        if (!Fits(bounds.size, Envelopes[volume]))
            volume = Array.FindIndex(Envelopes, envelope => Fits(bounds.size, envelope));
        bool needsClearance = volume < 0;
        if (needsClearance)
        {
            if (key != "field-core")
                throw new InvalidDataException($"No stock loot volume fits {key}.");
            volume = (int)ValuableVolume.Type.Wide;
        }

        // A native marker is at the bottom edge of the volume. Explicit sites continue
        // to use the authored bottom-center pivot on the same registered network prefab.
        Vector3 offset = new(-bounds.center.x, .01f - bounds.min.y, Envelopes[volume].z * .5f - bounds.center.z);
        var placement = new Bounds(bounds.center + offset, bounds.size);
        var entry = new Entry(prefab.gameObject, prefab.valuePreset, (ValuableVolume.Type)volume, offset, placement, needsClearance);
        entries.Add(key, entry);
        byPricePreset.Add(entry.Price, entry);
    }

    private static bool Fits(Vector3 size, Vector3 envelope) =>
        size.x <= envelope.x && size.y <= envelope.y && size.z <= envelope.z;

    internal void RegisterReference(string key, PrefabRef reference)
    {
        Entry entry = entries[key];
        pools[(int)entry.Type].Add(reference);
        entry.ResourcePath = reference.ResourcePath;
        byPath.Add(reference.ResourcePath, entry);
    }

    internal void Install()
    {
        var harmony = new Harmony(Contour4ValuablesPlugin.Id + ".stock-loot");
        harmony.CreateClassProcessor(typeof(SetupPatch)).Patch();
        harmony.CreateClassProcessor(typeof(PrefabLoadPatch)).Patch();
        harmony.CreateClassProcessor(typeof(SelectionPatch)).Patch();
        harmony.CreateClassProcessor(typeof(PhotonSpawnPatch)).Patch();
        harmony.CreateClassProcessor(typeof(PlacementPatch)).Patch();
        installed = this;
    }

    [HarmonyPatch(typeof(ValuableDirector), nameof(ValuableDirector.SetupHost))]
    private static class SetupPatch
    {
        private static void Postfix(ref IEnumerator __result)
        {
            if (installed == null || !ValuableApi.IsReady || !LevelGenerator.Instance || !RunManager.instance)
                return;
            Level level = LevelGenerator.Instance.Level;
            if (!level || !SemiFunc.RunIsLevel(level) || level.name is
                "Level - SpaceJourneyContour4" or "Level - SpaceJourneyContour4Procedural")
                return;
            __result = WithPreset(level, installed.preset, __result);
        }

        private static IEnumerator WithPreset(Level level, LevelValuables preset, IEnumerator routine)
        {
            try
            {
                // SetupHost reads all preset lists before its first yield. Restore the
                // level's references immediately so derived maps cannot inherit this preset.
                List<LevelValuables> original = level.ValuablePresets;
                var current = original == null ? new List<LevelValuables>() : new List<LevelValuables>(original);
                if (!current.Contains(preset))
                    current.Add(preset);
                bool hasNext;
                try
                {
                    level.ValuablePresets = current;
                    hasNext = routine.MoveNext();
                }
                finally
                {
                    if (ReferenceEquals(level.ValuablePresets, current))
                        level.ValuablePresets = original!;
                }
                while (hasNext)
                {
                    yield return routine.Current;
                    hasNext = routine.MoveNext();
                }
            }
            finally
            {
                (routine as IDisposable)?.Dispose();
            }
        }
    }

    [HarmonyPatch(typeof(LevelGenerator), "PrefabsLoad")]
    private static class PrefabLoadPatch
    {
        private static void Prefix(string[] __0)
        {
            if (installed == null || !RunManager.instance || __0 == null)
                return;
            // The native 0.5.4 loader checks its caches before Resources.LoadAsync,
            // which does not pass through REPOLib's synchronous Resources.Load patch.
            // This method is called on the host and for the clients' preload RPC.
            var cache = SingleplayerPool(RunManager.instance);
            foreach (string path in __0)
                if (installed.byPath.TryGetValue(path, out var entry))
                    cache[path] = entry.Prefab;
        }
    }

    [HarmonyPatch(typeof(ValuableDirector), "SpawnValuable")]
    private static class SelectionPatch
    {
        private static bool Prefix(ValuableDirector __instance, ref PrefabRef __0, ValuableVolume __1, out Entry? __state)
        {
            __state = spawning;
            spawning = null;
            if (installed == null || __0 == null || !installed.byPath.TryGetValue(__0.ResourcePath, out var entry))
                return true;

            if (entry.NeedsClearance && !HasClearance(__1.transform, entry.Placement))
            {
                // Keep the game's selected Wide slot. Re-roll only the prefab if
                // the live slot cannot accommodate the oversized field core.
                List<PrefabRef> alternatives = WideValuables(__instance).FindAll(reference =>
                    reference != null && reference.IsValid() && reference.ResourcePath != entry.ResourcePath);
                if (alternatives.Count == 0)
                    return false;
                __0 = alternatives[UnityEngine.Random.Range(0, alternatives.Count)];
                installed.byPath.TryGetValue(__0.ResourcePath, out entry);
            }
            spawning = entry;
            return true;
        }

        private static Exception? Finalizer(Exception? __exception, Entry? __state)
        {
            spawning = __state;
            return __exception;
        }

        private static bool HasClearance(Transform marker, Bounds placement)
        {
            // The stock Instantiate call uses only the marker's world pose. Parent
            // scale can distort TransformPoint even though the loot keeps its own scale.
            Vector3 origin = marker.position;
            Quaternion rotation = marker.rotation;
            Vector3 down = rotation * Vector3.down;
            Physics.SyncTransforms();
            if (Physics.CheckBox(origin + rotation * placement.center, placement.extents, rotation,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return false;

            int ground = LayerMask.GetMask("Default");
            Vector3 bottom = placement.center;
            bottom.y = placement.min.y + .02f;
            if (!Physics.Raycast(origin + rotation * bottom, down, .1f, ground, QueryTriggerInteraction.Ignore))
                return false;
            for (int x = -1; x <= 1; x += 2)
            for (int z = -1; z <= 1; z += 2)
            {
                Vector3 corner = bottom + new Vector3(x * placement.extents.x, 0f, z * placement.extents.z);
                if (!Physics.Raycast(origin + rotation * corner, down, .1f, ground, QueryTriggerInteraction.Ignore))
                    return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(PhotonNetwork), nameof(PhotonNetwork.InstantiateRoomObject))]
    private static class PhotonSpawnPatch
    {
        private static void Prefix(string __0, ref object[]? __4)
        {
            if (spawning?.ResourcePath == __0 && __4 == null)
                __4 = StockPlacementData;
        }
    }

    [HarmonyPatch(typeof(ValuableObject), "Awake")]
    private static class PlacementPatch
    {
        private static void Prefix(ValuableObject __instance)
        {
            if (installed == null || !__instance.valuePreset ||
                !installed.byPricePreset.TryGetValue(__instance.valuePreset, out var entry))
                return;
            if (!ReferenceEquals(spawning, entry))
            {
                object[]? data = __instance.GetComponent<PhotonView>()?.InstantiationData;
                if (data == null || data.Length != 1 || data[0] is not StockPlacementTag)
                    return;
            }

            // Keep the spawned root on the marker so native ValuableVolume.Setup
            // can find and parent it. Only the content and its physical anchors move.
            Transform root = __instance.transform;
            root.Find("Contour4 Content").localPosition += entry.Offset;
            root.Find("Center of Mass").localPosition += entry.Offset;
            root.Find("ForceCenterPoint").localPosition += entry.Offset;
            __instance.GetComponent<Rigidbody>().centerOfMass = root.Find("Center of Mass").localPosition;
            __instance.GetComponent<RoomVolumeCheck>().CheckPosition += entry.Offset;
            __instance.volumeType = entry.Type;
            if (SemiFunc.IsMasterClientOrSingleplayer())
                Contour4ValuablesPlugin.SetSpawnPrice(__instance);
        }
    }

    private sealed class Entry
    {
        internal readonly GameObject Prefab;
        internal readonly Value Price;
        internal readonly ValuableVolume.Type Type;
        internal readonly Vector3 Offset;
        internal readonly Bounds Placement;
        internal readonly bool NeedsClearance;
        internal string ResourcePath = "";

        internal Entry(GameObject prefab, Value price, ValuableVolume.Type type, Vector3 offset,
            Bounds placement, bool needsClearance)
        {
            Prefab = prefab;
            Price = price;
            Type = type;
            Offset = offset;
            Placement = placement;
            NeedsClearance = needsClearance;
        }
    }
}
