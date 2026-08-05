using MetaLoop.Contracts.World;
using MetaLoop.Core;
using MetaLoop.World;
using UnityEngine;

namespace MetaLoop.Composition.Installers
{
    /// <summary>
    /// Installs the baked world data and the chunk streamer.
    ///
    /// Note what is registered as an interface: <see cref="IWorldManifest"/> and
    /// <see cref="IChunkPayloadProvider"/>. Swapping the prefab payload provider for an Addressables
    /// one is a change to this file and nothing else — the streamer, the level constructor and the
    /// narrative assembler never learn which backend they are running on.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Installers/World", fileName = "WorldInstaller")]
    public sealed class WorldInstaller : ServiceInstaller
    {
        [SerializeField] private BakedWorldManifest _manifest;
        [Tooltip("Any ChunkPayloadProviderAsset. Swap the prefab provider for the Addressables " +
                 "one here — no code change anywhere else.")]
        [SerializeField] private ChunkPayloadProviderAsset _payloadProvider;

        [Header("Pooling")]
        [Tooltip("Chunk hierarchies retained per payload key. Higher trades memory for fewer " +
                 "Instantiate/Destroy hitches when the player backtracks.")]
        [Range(0, 16)] [SerializeField] private int _pooledChunksPerKey = 4;

        public override int InstallOrder => 0;

        public override void Install(CentralDispatcher dispatcher, MetaLoopSceneContext scene)
        {
            if (_manifest == null || _payloadProvider == null)
            {
                Debug.LogError($"[MetaLoop] '{name}' is missing a manifest or payload provider; " +
                               "world streaming will not be installed.", this);
                return;
            }

            dispatcher.Services.Register<IWorldManifest>(_manifest);
            dispatcher.Services.Register<IChunkPayloadProvider>(_payloadProvider);

            Transform chunkRoot = scene.CreateChild("~Chunks");

            // Parked content is held under an INACTIVE root: pooled objects then cost nothing in
            // the transform hierarchy update, and their OnEnable does not fire until they are used.
            Transform pooledRoot = scene.CreateChild("~Pooled.Chunks", active: false);

            var streamer = new WorldStreamer(chunkRoot, pooledRoot, _pooledChunksPerKey);
            dispatcher.AddSystemAs<IWorldStreamer>(streamer);
        }
    }
}
