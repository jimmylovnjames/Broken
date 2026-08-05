using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MetaLoop.World
{
    /// <summary>
    /// Reuses instantiated chunk hierarchies keyed by payload.
    ///
    /// Why pool at chunk granularity: <c>Destroy</c> on a deep hierarchy is not free — it walks
    /// every component, unregisters every renderer from the culling groups, and hands a large
    /// generation of objects to the GC. On a device that budget lands squarely inside the frame the
    /// player is turning around in. Deactivating and reparenting is a fraction of the cost.
    ///
    /// Instances are reset by the caller before reuse (see <see cref="IPoolResettable"/>).
    /// </summary>
    internal sealed class ChunkInstancePool
    {
        private readonly Dictionary<int, Stack<GameObject>> _pools = new Dictionary<int, Stack<GameObject>>(16);
        private readonly Transform _parkedRoot;
        private readonly int _maxPerKey;

        private int _pooledCount;

        internal ChunkInstancePool(Transform parkedRoot, int maxPerKey)
        {
            _parkedRoot = parkedRoot;
            _maxPerKey = Mathf.Max(0, maxPerKey);
        }

        internal int PooledCount => _pooledCount;

        internal GameObject Rent(int payloadKey, GameObject prefab, Vector3 position, Transform parent)
        {
            if (prefab == null) return null;

            if (_pools.TryGetValue(payloadKey, out Stack<GameObject> stack))
            {
                while (stack.Count > 0)
                {
                    GameObject pooled = stack.Pop();
                    _pooledCount--;

                    // A pooled instance can still have been destroyed by a scene unload.
                    if (pooled == null) continue;

                    Transform t = pooled.transform;
                    t.SetParent(parent, false);
                    t.localPosition = position;
                    t.localRotation = Quaternion.identity;

                    ResetHierarchy(pooled);
                    return pooled;
                }
            }

            GameObject created = Object.Instantiate(prefab, parent);
            created.transform.localPosition = position;
            created.transform.localRotation = Quaternion.identity;
            return created;
        }

        internal void Return(int payloadKey, GameObject instance)
        {
            if (instance == null) return;

            if (!_pools.TryGetValue(payloadKey, out Stack<GameObject> stack))
            {
                stack = new Stack<GameObject>(4);
                _pools[payloadKey] = stack;
            }

            if (stack.Count >= _maxPerKey)
            {
                Object.Destroy(instance);
                return;
            }

            instance.SetActive(false);
            // Reparent under the parked root so the instance does not inherit transforms from a
            // chunk root that is about to be recycled for a different coordinate.
            instance.transform.SetParent(_parkedRoot, false);
            stack.Push(instance);
            _pooledCount++;
        }

        /// <summary>Destroys every parked instance.</summary>
        internal int Trim() => Trim(0);

        /// <summary>
        /// Destroys parked instances beyond <paramref name="keepPerKey"/>. Returns the count
        /// destroyed. Chunk hierarchies are the most expensive thing here to rebuild, which is why
        /// the memory director trims them after the cheaper caches.
        /// </summary>
        internal int Trim(int keepPerKey)
        {
            int destroyed = 0;

            foreach (KeyValuePair<int, Stack<GameObject>> pair in _pools)
            {
                Stack<GameObject> stack = pair.Value;
                while (stack.Count > keepPerKey)
                {
                    GameObject instance = stack.Pop();
                    _pooledCount--;
                    if (instance != null)
                    {
                        Object.Destroy(instance);
                        destroyed++;
                    }
                }
            }

            if (_pooledCount < 0) _pooledCount = 0;
            return destroyed;
        }

        internal void Dispose()
        {
            Trim();
            _pools.Clear();
        }

        private static void ResetHierarchy(GameObject instance)
        {
            // GetComponents<T> allocates; GetComponentsInChildren into a shared list does not, and
            // the reset path is off the per-frame budget anyway (once per chunk reuse).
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
