#if METALOOP_ADDRESSABLES
using System;
using System.Collections.Generic;
using System.Threading;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.World;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

#if METALOOP_UNITASK
using GameTaskPayload = Cysharp.Threading.Tasks.UniTask<MetaLoop.Contracts.World.ChunkPayload>;
#else
using GameTaskPayload = System.Threading.Tasks.ValueTask<MetaLoop.Contracts.World.ChunkPayload>;
#endif

namespace MetaLoop.Integrations.Addressables
{
    /// <summary>
    /// The shipping chunk asset backend.
    ///
    /// Why this and not <c>PrefabChunkPayloadProvider</c>: direct prefab references mean every chunk
    /// prefab, every mesh and every texture in the world loads with the scene that references them.
    /// On a 4 GB Android device that is the difference between a game that starts and a game the OS
    /// kills during the loading screen. Addressables loads on demand and reference-counts.
    ///
    /// Assembly wiring worth understanding: this assembly declares
    /// <c>versionDefines: com.unity.addressables -&gt; METALOOP_ADDRESSABLES</c> AND
    /// <c>defineConstraints: [METALOOP_ADDRESSABLES]</c>. When the package is absent the constraint
    /// fails and Unity skips the whole assembly — including its reference to Unity.Addressables —
    /// so the core package still compiles with zero optional dependencies. That is the mechanism
    /// that solves the problem noted in docs/ARCHITECTURE.md §4: a versionDefine alone would flip
    /// the #if before the assembly reference existed.
    ///
    /// Cancellation: Addressables cannot cancel an in-flight load. A chunk abandoned mid-load
    /// therefore still completes, and this provider releases the handle immediately rather than
    /// leaking it. That is the correct behaviour, not a workaround — the alternative is a reference
    /// that is never returned, and on fast traversal that is a steady leak.
    /// </summary>
    [CreateAssetMenu(
        menuName = "MetaLoop/World/Addressable Chunk Payload Provider",
        fileName = "AddressableChunkPayloadProvider")]
    public sealed class AddressableChunkPayloadProvider : ChunkPayloadProviderAsset
    {
        [Serializable]
        public struct Entry
        {
            [Tooltip("Must match a BakedWorldManifest payload key.")]
            public string PayloadKey;

            [Tooltip("Addressables address or label of the chunk prefab.")]
            public string Address;
        }

        [SerializeField] private Entry[] _entries = Array.Empty<Entry>();

        [Tooltip("Used when a descriptor's payload key is unmapped. Leave empty to fail loudly.")]
        [SerializeField] private string _fallbackAddress = string.Empty;

        [Header("Diagnostics")]
        [Tooltip("Warn once when outstanding handles exceed this. A resident chunk count that keeps " +
                 "climbing past the streaming ring means Release is not balancing Load somewhere.")]
        [Min(0)] [SerializeField] private int _liveHandleWarningThreshold = 128;

        private readonly Dictionary<int, string> _byKey = new Dictionary<int, string>(64);
        private bool _built;
        private int _liveHandles;
        private bool _warnedAboutHandles;

        /// <summary>Outstanding Addressables handles. Should track the resident chunk count.</summary>
        public int LiveHandleCount => _liveHandles;

        private void OnEnable() => Build();

        public void Build()
        {
            _byKey.Clear();
            if (_entries == null) return;

            for (int i = 0; i < _entries.Length; i++)
            {
                Entry entry = _entries[i];
                if (string.IsNullOrWhiteSpace(entry.PayloadKey) || string.IsNullOrWhiteSpace(entry.Address))
                {
                    continue;
                }

                int key = StringId.FromString(entry.PayloadKey).Value;
                if (_byKey.ContainsKey(key))
                {
                    Debug.LogError($"[MetaLoop] Duplicate payload key '{entry.PayloadKey}' in '{name}'.", this);
                    continue;
                }

                _byKey[key] = entry.Address;
            }

            _built = true;
        }

        public override async GameTaskPayload LoadAsync(ChunkDescriptor descriptor, CancellationToken ct)
        {
            if (!_built) Build();

            ct.ThrowIfCancellationRequested();

            string address = ResolveAddress(descriptor.PayloadKey);
            if (string.IsNullOrEmpty(address))
            {
                Debug.LogError(
                    $"[MetaLoop] No Addressables address mapped for payload key " +
                    $"'{descriptor.PayloadKey}' (chunk {descriptor.Coord}) and no fallback is set.", this);
                return default;
            }

            AsyncOperationHandle<GameObject> handle =
                UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<GameObject>(address);

            _liveHandles++;
            WarnIfHandlesLookUnbalanced();

            bool keepHandle = false;
            try
            {
                // Addressables offers no cancellation, so the load is always awaited to completion.
                // The finally block below is what guarantees the handle is released if nobody wants
                // the result any more.
                await handle.Task;

                if (ct.IsCancellationRequested) return default;

                if (handle.Status != AsyncOperationStatus.Succeeded || handle.Result == null)
                {
                    Debug.LogError(
                        $"[MetaLoop] Addressables failed to load '{address}' for chunk " +
                        $"{descriptor.Coord}: {handle.OperationException?.Message ?? "unknown error"}", this);
                    return default;
                }

                keepHandle = true;

                // The handle is boxed into ChunkPayload.Token — one small allocation per chunk load,
                // which is the price of keeping the streamer free of any Addressables type.
                return new ChunkPayload(handle.Result, handle);
            }
            finally
            {
                if (!keepHandle) ReleaseHandle(handle);
            }
        }

        public override void Release(in ChunkPayload payload)
        {
            if (payload.Token is AsyncOperationHandle<GameObject> handle)
            {
                ReleaseHandle(handle);
                return;
            }

            if (payload.Token != null)
            {
                Debug.LogError(
                    $"[MetaLoop] ChunkPayload released through '{name}' carried a token of type " +
                    $"'{payload.Token.GetType().Name}'. Payloads must be released by the provider " +
                    "that produced them.", this);
            }
        }

        private void ReleaseHandle(AsyncOperationHandle<GameObject> handle)
        {
            if (!handle.IsValid()) return;

            UnityEngine.AddressableAssets.Addressables.Release(handle);
            if (_liveHandles > 0) _liveHandles--;
        }

        private string ResolveAddress(StringId payloadKey)
        {
            if (_byKey.TryGetValue(payloadKey.Value, out string address)) return address;
            return string.IsNullOrWhiteSpace(_fallbackAddress) ? null : _fallbackAddress;
        }

        private void WarnIfHandlesLookUnbalanced()
        {
            if (_warnedAboutHandles) return;
            if (_liveHandleWarningThreshold <= 0 || _liveHandles <= _liveHandleWarningThreshold) return;

            _warnedAboutHandles = true;
            Debug.LogWarning(
                $"[MetaLoop] {_liveHandles} outstanding Addressables handles in '{name}', past the " +
                $"{_liveHandleWarningThreshold} threshold. This should track the resident chunk " +
                "count; a number that keeps climbing means a Load is not being balanced by a " +
                "Release. Warning issued once per session.", this);
        }
    }
}
#endif
