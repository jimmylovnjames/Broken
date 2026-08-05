using System;
using System.Collections.Generic;
using System.Threading;
using MetaLoop.Contracts.Async;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.World;
using UnityEngine;

#if METALOOP_UNITASK
using GameTaskPayload = Cysharp.Threading.Tasks.UniTask<MetaLoop.Contracts.World.ChunkPayload>;
#else
using GameTaskPayload = System.Threading.Tasks.ValueTask<MetaLoop.Contracts.World.ChunkPayload>;
#endif

namespace MetaLoop.World
{
    /// <summary>
    /// Baseline <see cref="IChunkPayloadProvider"/>: direct prefab references held by the asset.
    ///
    /// This is the zero-dependency backend so the package compiles and runs in any project. It is
    /// appropriate for a vertical slice; it is NOT what ships, because direct references mean every
    /// chunk prefab and its whole texture set load with the scene.
    ///
    /// The production backend is an Addressables provider implementing this same interface —
    /// swapping it is one line in the world installer, and no other file changes. Addressables is
    /// intentionally not referenced here so the core package carries no optional-package coupling.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/World/Prefab Chunk Payload Provider", fileName = "ChunkPayloadProvider")]
    public sealed class PrefabChunkPayloadProvider : ChunkPayloadProviderAsset
    {
        [Serializable]
        public struct Entry
        {
            [Tooltip("Must match a BakedWorldManifest payload key.")]
            public string PayloadKey;
            public GameObject Prefab;
        }

        [SerializeField] private Entry[] _entries = Array.Empty<Entry>();

        [Tooltip("Used when a descriptor's payload key is unmapped. Leave empty to fail the load loudly.")]
        [SerializeField] private GameObject _fallbackPrefab;

        [Tooltip("Yield a frame before returning, so callers cannot accidentally depend on a " +
                 "synchronous completion that the real (Addressables) backend will never give them.")]
        [SerializeField] private bool _simulateAsyncLoad = true;

        private readonly Dictionary<int, GameObject> _byKey = new Dictionary<int, GameObject>(64);
        private bool _built;

        private void OnEnable() => Build();

        public void Build()
        {
            _byKey.Clear();
            if (_entries == null) return;

            for (int i = 0; i < _entries.Length; i++)
            {
                Entry entry = _entries[i];
                if (string.IsNullOrWhiteSpace(entry.PayloadKey) || entry.Prefab == null) continue;

                int key = StringId.FromString(entry.PayloadKey).Value;
                if (_byKey.ContainsKey(key))
                {
                    Debug.LogError($"[MetaLoop] Duplicate payload key '{entry.PayloadKey}' in '{name}'.", this);
                    continue;
                }

                _byKey[key] = entry.Prefab;
            }

            _built = true;
        }

        public override async GameTaskPayload LoadAsync(ChunkDescriptor descriptor, CancellationToken ct)
        {
            if (!_built) Build();

            ct.ThrowIfCancellationRequested();

            if (_simulateAsyncLoad)
            {
                await Yielder.NextFrame(ct);
            }

            ct.ThrowIfCancellationRequested();

            if (_byKey.TryGetValue(descriptor.PayloadKey.Value, out GameObject prefab) && prefab != null)
            {
                return new ChunkPayload(prefab, null);
            }

            if (_fallbackPrefab != null)
            {
                return new ChunkPayload(_fallbackPrefab, null);
            }

            Debug.LogError(
                $"[MetaLoop] No chunk prefab mapped for payload key '{descriptor.PayloadKey}' " +
                $"(chunk {descriptor.Coord}) and no fallback is configured.", this);

            return default;
        }

        /// <summary>Nothing to release: this backend holds hard references for the asset's lifetime.</summary>
        public override void Release(in ChunkPayload payload) { }
    }
}
