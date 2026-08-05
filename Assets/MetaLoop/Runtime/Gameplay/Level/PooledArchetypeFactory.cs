using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.Performance;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MetaLoop.Gameplay.Level
{
    /// <summary>Archetype id → prefab, with per-archetype pool and instance ceilings.</summary>
    [CreateAssetMenu(menuName = "MetaLoop/Level/Archetype Catalog", fileName = "ArchetypeCatalog")]
    public sealed class ArchetypeCatalog : ScriptableObject
    {
        [Serializable]
        public struct Entry
        {
            [Tooltip("Must match an id used by BiomeArchetypeTable.")]
            public string ArchetypeId;

            public GameObject Prefab;

            [Tooltip("Instances retained when despawned. 0 disables pooling for this archetype.")]
            [Range(0, 128)] public int PoolCapacity;

            [Tooltip("Hard ceiling on simultaneously live instances. 0 = unlimited. This is the " +
                     "backstop that keeps a bad directive batch from spawning 500 enemies.")]
            [Range(0, 512)] public int LiveCeiling;
        }

        [SerializeField] private Entry[] _entries = Array.Empty<Entry>();

        public Entry[] Entries => _entries;
    }

    /// <summary>
    /// Pooled <see cref="IArchetypeFactory"/>.
    ///
    /// Every spawn path in the game funnels through here so there is exactly one place that knows
    /// how many of anything is alive. The live ceiling matters more than the pooling: directives can
    /// come from a generative service, and a factory with no ceiling turns a bad response into an
    /// out-of-memory kill.
    /// </summary>
    public sealed class PooledArchetypeFactory : IArchetypeFactory, IMemoryTrimmable, IDisposable
    {
        private sealed class ArchetypePool
        {
            internal GameObject Prefab;
            internal Stack<GameObject> Idle;
            internal int PoolCapacity;
            internal int LiveCeiling;
            internal int LiveCount;
        }

        private readonly Dictionary<int, ArchetypePool> _pools = new Dictionary<int, ArchetypePool>(64);
        private readonly Transform _parkedRoot;
        private bool _disposed;

        public PooledArchetypeFactory(ArchetypeCatalog catalog, Transform parkedRoot)
        {
            if (catalog == null) throw new ArgumentNullException(nameof(catalog));
            _parkedRoot = parkedRoot != null ? parkedRoot : throw new ArgumentNullException(nameof(parkedRoot));

            ArchetypeCatalog.Entry[] entries = catalog.Entries;
            if (entries == null) return;

            for (int i = 0; i < entries.Length; i++)
            {
                ArchetypeCatalog.Entry entry = entries[i];
                if (string.IsNullOrWhiteSpace(entry.ArchetypeId) || entry.Prefab == null) continue;

                int key = StringId.FromString(entry.ArchetypeId).Value;
                if (_pools.ContainsKey(key))
                {
                    Debug.LogError($"[MetaLoop] Duplicate archetype id '{entry.ArchetypeId}' in catalog.", catalog);
                    continue;
                }

                _pools[key] = new ArchetypePool
                {
                    Prefab = entry.Prefab,
                    Idle = new Stack<GameObject>(Mathf.Max(1, entry.PoolCapacity)),
                    PoolCapacity = entry.PoolCapacity,
                    LiveCeiling = entry.LiveCeiling
                };
            }
        }

        public bool CanSpawn(StringId archetypeId) => _pools.ContainsKey(archetypeId.Value);

        public GameObject Spawn(StringId archetypeId, Transform parent, Vector3 localPosition,
            Quaternion localRotation)
        {
            if (_disposed) return null;
            if (!_pools.TryGetValue(archetypeId.Value, out ArchetypePool pool)) return null;

            if (pool.LiveCeiling > 0 && pool.LiveCount >= pool.LiveCeiling) return null;

            GameObject instance = null;

            while (pool.Idle.Count > 0 && instance == null)
            {
                instance = pool.Idle.Pop();   // may be null if destroyed by a scene unload
            }

            if (instance == null)
            {
                instance = Object.Instantiate(pool.Prefab, parent);
            }
            else
            {
                instance.transform.SetParent(parent, false);

                // Only a recycled instance needs resetting; a fresh one is already in its prefab
                // state. Without this a reused NPC keeps the patrol origin it captured in the chunk
                // it was last alive in, and teleports back to it on its first tick.
                ResetHierarchy(instance);
            }

            Transform t = instance.transform;
            t.localPosition = localPosition;
            t.localRotation = localRotation;

            instance.SetActive(true);
            pool.LiveCount++;

            return instance;
        }

        public void Despawn(StringId archetypeId, GameObject instance)
        {
            if (instance == null) return;

            if (!_pools.TryGetValue(archetypeId.Value, out ArchetypePool pool))
            {
                Object.Destroy(instance);
                return;
            }

            pool.LiveCount = Mathf.Max(0, pool.LiveCount - 1);

            if (pool.Idle.Count >= pool.PoolCapacity)
            {
                Object.Destroy(instance);
                return;
            }

            instance.SetActive(false);
            // Reparent off the chunk root before the chunk itself is recycled, or the instance is
            // destroyed along with it and the pool hands out a dead reference next spawn.
            instance.transform.SetParent(_parkedRoot, false);
            pool.Idle.Push(instance);
        }

        public void TrimPools() => TrimPools(0);

        /// <summary>Destroys idle instances beyond <paramref name="keepPerArchetype"/>.</summary>
        public int TrimPools(int keepPerArchetype)
        {
            int destroyed = 0;

            foreach (KeyValuePair<int, ArchetypePool> pair in _pools)
            {
                Stack<GameObject> idle = pair.Value.Idle;
                while (idle.Count > keepPerArchetype)
                {
                    GameObject instance = idle.Pop();
                    if (instance != null)
                    {
                        Object.Destroy(instance);
                        destroyed++;
                    }
                }
            }

            return destroyed;
        }

        // ---- IMemoryTrimmable ---------------------------------------------------------------

        /// <summary>Trimmed between directive buffers and chunk hierarchies.</summary>
        public int TrimPriority => 10;

        public string TrimLabel => "archetype pools";

        public int Trim(MemoryTrimLevel level)
        {
            // Soft halves each pool rather than emptying it: NPCs and loot respawn constantly, so
            // emptying on the first sign of pressure guarantees a burst of Instantiate calls in the
            // next few seconds — which is how a memory fix becomes a frame-time regression.
            if (level == MemoryTrimLevel.Soft)
            {
                int destroyed = 0;
                foreach (KeyValuePair<int, ArchetypePool> pair in _pools)
                {
                    destroyed += TrimSingle(pair.Value, pair.Value.Idle.Count / 2);
                }
                return destroyed;
            }

            return TrimPools(0);
        }

        private static int TrimSingle(ArchetypePool pool, int keep)
        {
            int destroyed = 0;
            while (pool.Idle.Count > keep)
            {
                GameObject instance = pool.Idle.Pop();
                if (instance != null)
                {
                    Object.Destroy(instance);
                    destroyed++;
                }
            }
            return destroyed;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            TrimPools();
            _pools.Clear();
        }

        private static void ResetHierarchy(GameObject instance)
        {
            // Shared buffer: this runs on the streaming path, once per recycled spawn.
            instance.GetComponentsInChildren(true, ResettableBuffer);
            for (int i = 0; i < ResettableBuffer.Count; i++)
            {
                ResettableBuffer[i].ResetForReuse();
            }
            ResettableBuffer.Clear();
        }

        private static readonly List<IPoolResettable> ResettableBuffer = new List<IPoolResettable>(16);
    }
}
