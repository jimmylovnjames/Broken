using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MetaLoop.Contracts.Async;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.World;
using UnityEngine;
using UnityEngine.Networking;

#if METALOOP_UNITASK
using GameTaskBatch = Cysharp.Threading.Tasks.UniTask<MetaLoop.Contracts.Level.LevelDirectiveBatch>;
#else
using GameTaskBatch = System.Threading.Tasks.ValueTask<MetaLoop.Contracts.Level.LevelDirectiveBatch>;
#endif

namespace MetaLoop.Gameplay.Level
{
    /// <summary>
    /// AI-driven scene construction backed by the ione API.
    ///
    /// ASSUMPTIONS, STATED UP FRONT — ione's wire format is not documented in this repository, so the
    /// request/response DTOs below are a *declared* schema, not a reproduction of a real one. Point
    /// <see cref="IoneEndpointConfig"/> at your service and adjust <see cref="RequestDto"/> /
    /// <see cref="ResponseDto"/> to match. Nothing else in the codebase changes: everything above
    /// this class talks to <see cref="ILevelDirectiveSource"/>.
    ///
    /// The architecture around it is the part that is not negotiable:
    ///
    ///   * NEVER on the critical path. The level constructor asks the cache first, then the baked
    ///     data, and only then this source — and it moves on the moment the timeout expires. A
    ///     chunk always populates, network or no network.
    ///   * Results are cached to disk keyed by (world seed, chunk, ruleset, bake version). A given
    ///     player sees a given chunk built the same way every time; a returning player pays no
    ///     network cost at all. Without this, an AI-driven world is non-reproducible, which makes
    ///     bug reports useless.
    ///   * Output is VALIDATED against the authored archetype table before anything is placed. A
    ///     generative service must not be able to name an archetype that designers never approved,
    ///     or place geometry outside the chunk it was asked about. Treat the response as untrusted
    ///     input, because that is exactly what it is.
    ///   * No credentials are stored in the asset. Supply a short-lived token via
    ///     <see cref="SetAuthorizationToken"/> from your own backend — a provider key shipped inside
    ///     an APK is a key you have published.
    ///
    /// Intended production use is bake-time, with this runtime path as enrichment for chunks the
    /// bake did not cover.
    /// </summary>
    public sealed class IoneLevelDirectiveSource : ILevelDirectiveSource, IDisposable
    {
        public const int Ruleset = 1;

        private const int MaxDirectivesPerResponse = 256;

        private readonly IoneEndpointConfig _config;
        private readonly IWorldManifest _manifest;
        private readonly BiomeArchetypeTable _archetypes;
        private readonly DirectiveBufferPool _buffers;
        private readonly HashSet<int> _archetypeAllowList = new HashSet<int>();
        private readonly StringBuilder _urlBuilder = new StringBuilder(256);

        private string _authorizationToken;
        private int _inFlight;
        private bool _disposed;

        public IoneLevelDirectiveSource(IoneEndpointConfig config, IWorldManifest manifest,
            BiomeArchetypeTable archetypes, DirectiveBufferPool buffers = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            _archetypes = archetypes ?? throw new ArgumentNullException(nameof(archetypes));
            _buffers = buffers ?? new DirectiveBufferPool();
        }

        public string Name => "ione";
        public DirectiveOrigin Origin => DirectiveOrigin.Remote;
        public int RulesetVersion => Ruleset;

        /// <summary>
        /// Sets the bearer token for subsequent requests. Call it with a short-lived token minted by
        /// your own backend; pass null to disable remote requests entirely.
        /// </summary>
        public void SetAuthorizationToken(string token) => _authorizationToken = token;

        public async GameTaskBatch RequestAsync(ChunkDescriptor descriptor, CancellationToken ct)
        {
            if (_disposed || !_config.Enabled) return LevelDirectiveBatch.Empty(descriptor.Coord);

            string cachePath = BuildCachePath(descriptor.Coord);

            // 1. Disk cache. Cheap, offline, and the common case after first visit.
            LevelDirectiveBatch cached = TryReadCache(cachePath, descriptor);
            if (!cached.IsEmpty) return cached;

            // 2. Concurrency gate. An open world crossing a biome border can request a dozen chunks
            //    in one frame; letting all of them hit the network is how you get a 30-second stall
            //    on a congested connection.
            if (_inFlight >= _config.MaxConcurrentRequests)
            {
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }

            if (string.IsNullOrEmpty(_authorizationToken) && _config.RequireAuthorization)
            {
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }

            _inFlight++;
            try
            {
                string json = await RequestJsonAsync(descriptor, ct);
                if (string.IsNullOrEmpty(json)) return LevelDirectiveBatch.Empty(descriptor.Coord);

                LevelDirectiveBatch batch = Parse(json, descriptor, out int rejected);

                if (rejected > 0)
                {
                    Debug.LogWarning($"[MetaLoop] ione response for chunk {descriptor.Coord}: " +
                                     $"{rejected} directive(s) rejected by validation.");
                }

                if (!batch.IsEmpty) TryWriteCache(cachePath, json);
                return batch;
            }
            catch (OperationCanceledException)
            {
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }
            catch (Exception ex)
            {
                // Any remote failure is a non-event: the constructor falls through to the
                // deterministic source and the player sees a fully populated chunk regardless.
                Debug.LogWarning($"[MetaLoop] ione request for chunk {descriptor.Coord} failed; " +
                                 "falling back to deterministic generation.");
                Debug.LogException(ex);
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }
            finally
            {
                _inFlight--;
            }
        }

        public void ReleaseBatch(in LevelDirectiveBatch batch)
        {
            if (batch.Origin == Origin) _buffers.Return(batch.Directives);
        }

        // ---- Network ----------------------------------------------------------------------

        private async
#if METALOOP_UNITASK
            Cysharp.Threading.Tasks.UniTask<string>
#else
            System.Threading.Tasks.ValueTask<string>
#endif
            RequestJsonAsync(ChunkDescriptor descriptor, CancellationToken ct)
        {
            var payload = new RequestDto
            {
                worldSeed = _manifest.WorldSeed,
                bakeVersion = _manifest.BakeVersion,
                rulesetVersion = Ruleset,
                chunkX = descriptor.Coord.X,
                chunkZ = descriptor.Coord.Z,
                chunkSize = _manifest.ChunkSize,
                chunkSeed = descriptor.Seed,
                biome = descriptor.BiomeId.ToString(),
                dangerRating = descriptor.DangerRating,
                landmarkTier = descriptor.LandmarkTier,
                maxDirectives = Mathf.Min(MaxDirectivesPerResponse, _config.MaxDirectivesPerChunk)
            };

            byte[] body = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload));

            using (var request = new UnityWebRequest(BuildUrl(), UnityWebRequest.kHttpVerbPOST))
            {
                request.uploadHandler = new UploadHandlerRaw(body);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Accept", "application/json");

                if (!string.IsNullOrEmpty(_authorizationToken))
                {
                    request.SetRequestHeader("Authorization", "Bearer " + _authorizationToken);
                }

                request.timeout = Mathf.Max(1, _config.TimeoutSeconds);

                UnityWebRequestAsyncOperation operation = request.SendWebRequest();

                try
                {
                    await Yielder.WaitForAsyncOperation(operation, ct);
                }
                catch (OperationCanceledException)
                {
                    // Abort explicitly: an unaborted in-flight UnityWebRequest keeps its download
                    // handler (and its buffer) alive until the request completes on its own.
                    request.Abort();
                    throw;
                }

                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogWarning($"[MetaLoop] ione HTTP {(int)request.responseCode}: {request.error}");
                    return null;
                }

                return request.downloadHandler.text;
            }
        }

        private string BuildUrl()
        {
            _urlBuilder.Clear();
            _urlBuilder.Append(_config.BaseUrl.TrimEnd('/'));

            string path = _config.ConstructPath;
            if (!string.IsNullOrEmpty(path))
            {
                if (path[0] != '/') _urlBuilder.Append('/');
                _urlBuilder.Append(path);
            }

            return _urlBuilder.ToString();
        }

        // ---- Parsing + validation ---------------------------------------------------------

        private LevelDirectiveBatch Parse(string json, ChunkDescriptor descriptor, out int rejected)
        {
            rejected = 0;

            ResponseDto response;
            try
            {
                response = JsonUtility.FromJson<ResponseDto>(json);
            }
            catch (Exception)
            {
                Debug.LogWarning($"[MetaLoop] ione returned unparseable JSON for chunk {descriptor.Coord}.");
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }

            if (response?.directives == null || response.directives.Length == 0)
            {
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }

            RefreshAllowList(descriptor.BiomeId);

            int candidateCount = Mathf.Min(response.directives.Length, MaxDirectivesPerResponse);
            LevelDirective[] buffer = _buffers.Rent(candidateCount);

            float chunkSize = _manifest.ChunkSize;
            int written = 0;

            for (int i = 0; i < candidateCount; i++)
            {
                DirectiveDto dto = response.directives[i];
                if (dto == null || string.IsNullOrWhiteSpace(dto.archetype))
                {
                    rejected++;
                    continue;
                }

                StringId archetype = StringId.FromString(dto.archetype);

                // The allow-list check. A generative service proposing content is fine; a
                // generative service naming arbitrary archetype ids is a content-integrity hole.
                if (!_archetypeAllowList.Contains(archetype.Value))
                {
                    rejected++;
                    continue;
                }

                if (!TryParseKind(dto.kind, out DirectiveKind kind))
                {
                    rejected++;
                    continue;
                }

                // Positions are clamped, not rejected: an off-by-a-metre placement near a chunk
                // seam is a useful directive, and a directive outside the chunk would be parented
                // to the wrong root and stream out at the wrong time.
                if (float.IsNaN(dto.x) || float.IsNaN(dto.z) || float.IsNaN(dto.y))
                {
                    rejected++;
                    continue;
                }

                buffer[written] = new LevelDirective
                {
                    LocalPosition = new Vector3(
                        Mathf.Clamp(dto.x, 0f, chunkSize),
                        Mathf.Clamp(dto.y, -500f, 500f),
                        Mathf.Clamp(dto.z, 0f, chunkSize)),
                    YawDegrees = Mathf.Repeat(dto.yaw, 360f),
                    ArchetypeId = archetype,
                    Kind = kind,
                    Weight = (byte)Mathf.Clamp(Mathf.RoundToInt(dto.weight * 255f), 0, 255),
                    MaxTierIndex = (byte)Mathf.Clamp(dto.maxTier, 0, 4),
                    Flags = 0,
                    Parameter = float.IsNaN(dto.parameter) ? 0f : dto.parameter
                };

                written++;
            }

            if (written == 0)
            {
                _buffers.Return(buffer);
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }

            return new LevelDirectiveBatch(descriptor.Coord, buffer, written, Origin, Ruleset);
        }

        private void RefreshAllowList(StringId biomeId)
        {
            _archetypeAllowList.Clear();

            BiomeArchetypeTable.ResolvedEntry entry = _archetypes.Get(biomeId);
            if (entry == null) return;

            AddAll(entry.Spawners);
            AddAll(entry.Loot);
            AddAll(entry.Triggers);
            AddAll(entry.Ambient);
            AddAll(entry.Landmarks);
        }

        private void AddAll(StringId[] ids)
        {
            if (ids == null) return;
            for (int i = 0; i < ids.Length; i++) _archetypeAllowList.Add(ids[i].Value);
        }

        private static bool TryParseKind(string raw, out DirectiveKind kind)
        {
            switch (raw)
            {
                case "spawner": kind = DirectiveKind.Spawner; return true;
                case "loot": kind = DirectiveKind.Loot; return true;
                case "trigger": kind = DirectiveKind.Trigger; return true;
                case "ambient": kind = DirectiveKind.Ambient; return true;
                case "landmark": kind = DirectiveKind.Landmark; return true;
                default: kind = DirectiveKind.Ambient; return false;
            }
        }

        // ---- Disk cache -------------------------------------------------------------------

        private string BuildCachePath(ChunkCoord coord)
        {
            string directory = Path.Combine(
                Application.persistentDataPath,
                "metaloop", "ione",
                $"{_manifest.WorldSeed}_{_manifest.BakeVersion}_{Ruleset}");

            return Path.Combine(directory, $"{coord.X}_{coord.Z}.json");
        }

        private LevelDirectiveBatch TryReadCache(string path, ChunkDescriptor descriptor)
        {
            try
            {
                if (!File.Exists(path)) return LevelDirectiveBatch.Empty(descriptor.Coord);
                string json = File.ReadAllText(path);
                return Parse(json, descriptor, out _);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MetaLoop] ione cache read failed for {descriptor.Coord}: {ex.Message}");
                return LevelDirectiveBatch.Empty(descriptor.Coord);
            }
        }

        private void TryWriteCache(string path, string json)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                // A full or read-only filesystem must degrade to "no cache", never to a crash.
                Debug.LogWarning($"[MetaLoop] ione cache write failed: {ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _authorizationToken = null;
            _archetypeAllowList.Clear();
            _buffers.Clear();
        }

        // ---- Wire DTOs (declared schema — align with your ione deployment) ------------------

        [Serializable]
        private sealed class RequestDto
        {
            public int worldSeed;
            public int bakeVersion;
            public int rulesetVersion;
            public int chunkX;
            public int chunkZ;
            public float chunkSize;
            public int chunkSeed;
            public string biome;
            public float dangerRating;
            public int landmarkTier;
            public int maxDirectives;
        }

        [Serializable]
        private sealed class DirectiveDto
        {
            public float x;
            public float y;
            public float z;
            public float yaw;
            public string archetype;
            public string kind;
            public float weight;
            public int maxTier;
            public float parameter;
        }

        [Serializable]
        private sealed class ResponseDto
        {
            public string status;
            public int rulesetVersion;
            public DirectiveDto[] directives;
        }
    }

    /// <summary>
    /// Endpoint + budget configuration for <see cref="IoneLevelDirectiveSource"/>.
    /// Contains no credentials by design.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Level/ione Endpoint Config", fileName = "IoneEndpointConfig")]
    public sealed class IoneEndpointConfig : ScriptableObject
    {
        [Tooltip("Turn off to run the game entirely on baked + deterministic content.")]
        [SerializeField] private bool _enabled;

        [SerializeField] private string _baseUrl = "https://api.example-ione-host";
        [SerializeField] private string _constructPath = "/v1/level/construct";

        [Tooltip("Refuse to send a request without a bearer token. Leave on outside local testing.")]
        [SerializeField] private bool _requireAuthorization = true;

        [Tooltip("Hard ceiling. A chunk that takes longer than this to generate is a chunk the " +
                 "player has already walked into.")]
        [Range(1, 15)] [SerializeField] private int _timeoutSeconds = 4;

        [Range(1, 8)] [SerializeField] private int _maxConcurrentRequests = 2;
        [Range(1, 256)] [SerializeField] private int _maxDirectivesPerChunk = 96;

        public bool Enabled => _enabled;
        public string BaseUrl => _baseUrl;
        public string ConstructPath => _constructPath;
        public bool RequireAuthorization => _requireAuthorization;
        public int TimeoutSeconds => _timeoutSeconds;
        public int MaxConcurrentRequests => _maxConcurrentRequests;
        public int MaxDirectivesPerChunk => _maxDirectivesPerChunk;
    }
}
