using System;
using MetaLoop.Composition;
using MetaLoop.Composition.Installers;
using MetaLoop.Contracts.Performance;
using MetaLoop.Contracts.Rendering;
using MetaLoop.Core;
using MetaLoop.Gameplay.Level;
using MetaLoop.Performance;
using MetaLoop.Rendering;
using MetaLoop.Samples;
using MetaLoop.World;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MetaLoop.EditorTools
{
    /// <summary>
    /// Builds a complete, running MetaLoop sample in one menu click: every asset, wired; placeholder
    /// prefabs; and a scene you can press Play on.
    ///
    /// This exists because the alternative — eight manual asset-creation steps in a README — is a
    /// setup nobody completes correctly the first time, and a scaffold nobody can run is a scaffold
    /// nobody can profile. Getting to "press Play and watch the tier change" is the whole point.
    ///
    /// Everything it writes lives under <see cref="RootFolder"/> and is safe to delete.
    /// </summary>
    public static class MetaLoopSampleSetup
    {
        private const string RootFolder = "Assets/MetaLoopSample";
        private const string AssetsFolder = RootFolder + "/Assets";
        private const string PrefabsFolder = RootFolder + "/Prefabs";
        private const string MaterialsFolder = RootFolder + "/Materials";
        private const string ScenesFolder = RootFolder + "/Scenes";
        private const string ScenePath = ScenesFolder + "/MetaLoopSample.unity";

        private const float ChunkSize = 128f;
        private const int WorldSeed = 20260805;

        private const string GroundMaterialKey = "mat.ground";
        private const string PropMaterialKey = "mat.prop";
        private const string ChunkPayloadKey = "chunk.default";

        // ---- Menu -------------------------------------------------------------------------

        [MenuItem("MetaLoop/Create Sample Setup", false, 10)]
        public static void CreateSampleSetup()
        {
            bool proceed = EditorUtility.DisplayDialog(
                "MetaLoop — Create Sample Setup",
                $"This will (re)create all sample assets under {RootFolder} and open a new scene.\n\n" +
                "Any existing MetaLoopSample folder will be replaced. Your other assets are untouched.",
                "Create", "Cancel");

            if (!proceed) return;
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;

            try
            {
                EditorUtility.DisplayProgressBar("MetaLoop", "Creating folders…", 0.05f);
                RecreateFolders();

                EditorUtility.DisplayProgressBar("MetaLoop", "Creating materials…", 0.15f);
                TierMaterials ground = CreateTierMaterials("Ground", new[]
                {
                    new Color(0.60f, 0.25f, 0.22f),   // Low       — red-brown
                    new Color(0.62f, 0.45f, 0.20f),   // Medium    — ochre
                    new Color(0.30f, 0.50f, 0.28f),   // High      — green
                    new Color(0.24f, 0.42f, 0.62f)    // Flagship  — blue
                });

                TierMaterials prop = CreateTierMaterials("Prop", new[]
                {
                    new Color(0.35f, 0.35f, 0.35f),
                    new Color(0.50f, 0.50f, 0.50f),
                    new Color(0.70f, 0.70f, 0.70f),
                    new Color(0.88f, 0.88f, 0.88f)
                });

                EditorUtility.DisplayProgressBar("MetaLoop", "Creating prefabs…", 0.35f);
                GameObject chunkPrefab = CreateChunkPrefab(ground.Materials[2]);
                GameObject npcPrefab = CreateNpcPrefab(prop.Materials[2]);
                GameObject lootPrefab = CreateSimplePropPrefab("Loot_Crate", PrimitiveType.Cube,
                    new Vector3(0.8f, 0.8f, 0.8f), prop.Materials[2]);
                GameObject rockPrefab = CreateSimplePropPrefab("Prop_Rock", PrimitiveType.Sphere,
                    new Vector3(1.4f, 1.0f, 1.4f), prop.Materials[2]);
                GameObject triggerPrefab = CreateSimplePropPrefab("Trigger_Ambush", PrimitiveType.Cylinder,
                    new Vector3(1.0f, 0.1f, 1.0f), prop.Materials[1]);
                GameObject landmarkPrefab = CreateSimplePropPrefab("Landmark_Tower", PrimitiveType.Cube,
                    new Vector3(4f, 22f, 4f), prop.Materials[3]);

                EditorUtility.DisplayProgressBar("MetaLoop", "Creating assets…", 0.6f);

                var profileTable = CreateAsset<PerformanceProfileTable>("PerformanceProfileTable");
                profileTable.ResetToAndroidDefaults();
                EditorUtility.SetDirty(profileTable);

                ShaderVariantSet variantSet = CreateVariantSet(ground, prop);
                BakedWorldManifest manifest = CreateManifest();
                PrefabChunkPayloadProvider payloads = CreatePayloadProvider(chunkPrefab);
                BiomeArchetypeTable archetypeTable = CreateArchetypeTable();
                ArchetypeCatalog catalog = CreateCatalog(npcPrefab, lootPrefab, rockPrefab,
                    triggerPrefab, landmarkPrefab);
                IoneEndpointConfig ioneConfig = CreateAsset<IoneEndpointConfig>("IoneEndpointConfig");

                EditorUtility.DisplayProgressBar("MetaLoop", "Creating installers…", 0.8f);
                ServiceInstaller[] installers = CreateInstallers(
                    profileTable, variantSet, manifest, payloads, archetypeTable, catalog, ioneConfig);

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();

                EditorUtility.DisplayProgressBar("MetaLoop", "Building scene…", 0.92f);
                CreateScene(installers);
            }
            catch (Exception ex)
            {
                Debug.LogError("[MetaLoop] Sample setup failed. See the exception below.");
                Debug.LogException(ex);
                EditorUtility.ClearProgressBar();
                throw;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            Debug.Log($"[MetaLoop] Sample setup complete. Scene: {ScenePath}\n" +
                      "Press Play. F1 toggles the diagnostics overlay. Ground colour indicates the " +
                      "detected GPU tier (red=Low, ochre=Medium, green=High, blue=Flagship).");

            EditorUtility.DisplayDialog("MetaLoop",
                "Sample created.\n\nPress Play to watch chunks stream, NPCs tick, and the " +
                "performance tier respond.\n\nF1 toggles the diagnostics overlay.", "OK");
        }

        [MenuItem("MetaLoop/Open Sample Scene", false, 11)]
        public static void OpenSampleScene()
        {
            if (!System.IO.File.Exists(ScenePath))
            {
                EditorUtility.DisplayDialog("MetaLoop",
                    "No sample scene found. Run MetaLoop → Create Sample Setup first.", "OK");
                return;
            }

            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        }

        [MenuItem("MetaLoop/Open Sample Scene", true)]
        private static bool OpenSampleSceneValidate() => System.IO.File.Exists(ScenePath);

        // ---- Folders ----------------------------------------------------------------------

        private static void RecreateFolders()
        {
            if (AssetDatabase.IsValidFolder(RootFolder))
            {
                AssetDatabase.DeleteAsset(RootFolder);
            }

            AssetDatabase.CreateFolder("Assets", "MetaLoopSample");
            AssetDatabase.CreateFolder(RootFolder, "Assets");
            AssetDatabase.CreateFolder(RootFolder, "Prefabs");
            AssetDatabase.CreateFolder(RootFolder, "Materials");
            AssetDatabase.CreateFolder(RootFolder, "Scenes");
        }

        // ---- Materials --------------------------------------------------------------------

        private sealed class TierMaterials
        {
            public Material[] Materials;   // index == GpuTier
        }

        /// <summary>
        /// One material per GPU tier, visibly different on purpose: in the sample, the colour of
        /// the ground tells you which tier was detected without opening a profiler.
        ///
        /// In a real project the four variants must be visually INTERCHANGEABLE and differ only in
        /// shader cost — see ShaderVariantSet's authoring note.
        /// </summary>
        private static TierMaterials CreateTierMaterials(string label, Color[] colours)
        {
            Shader shader = FindUsableShader();
            var materials = new Material[4];

            for (int tier = 0; tier < 4; tier++)
            {
                var material = new Material(shader) { color = colours[tier] };
                string path = $"{MaterialsFolder}/{label}_{(GpuTier)tier}.mat";
                AssetDatabase.CreateAsset(material, path);
                materials[tier] = material;
            }

            return new TierMaterials { Materials = materials };
        }

        /// <summary>
        /// Picks a shader that actually renders in this project. URP first: in a URP project the
        /// built-in "Standard" shader still resolves but renders magenta, so probing in this order
        /// matters.
        /// </summary>
        private static Shader FindUsableShader()
        {
            string[] candidates =
            {
                "Universal Render Pipeline/Lit",
                "HDRP/Lit",
                "Standard",
                "Mobile/Diffuse",
                "Legacy Shaders/Diffuse"
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                Shader shader = Shader.Find(candidates[i]);
                if (shader != null) return shader;
            }

            throw new InvalidOperationException(
                "[MetaLoop] No usable shader found. Assign materials manually in the sample assets.");
        }

        // ---- Prefabs ----------------------------------------------------------------------

        /// <summary>
        /// Chunk prefab in the shape the streamer expects: root ACTIVE, top-level children INACTIVE.
        /// That is what lets WorldStreamer spread activation across frames instead of paying the
        /// whole cost on the frame the chunk appears.
        /// </summary>
        private static GameObject CreateChunkPrefab(Material groundMaterial)
        {
            var root = new GameObject("Chunk_Default");

            const int tilesPerAxis = 2;
            float tileSize = ChunkSize / tilesPerAxis;

            for (int x = 0; x < tilesPerAxis; x++)
            {
                for (int z = 0; z < tilesPerAxis; z++)
                {
                    GameObject tile = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    tile.name = $"Tile_{x}_{z}";
                    tile.transform.SetParent(root.transform, false);
                    tile.transform.localScale = new Vector3(tileSize, 1f, tileSize);
                    tile.transform.localPosition = new Vector3(
                        (x * tileSize) + (tileSize * 0.5f), -0.5f, (z * tileSize) + (tileSize * 0.5f));

                    tile.GetComponent<Renderer>().sharedMaterial = groundMaterial;
                    AddMaterialKey(tile, GroundMaterialKey);

                    // The authoring rule the streamer documents.
                    tile.SetActive(false);
                }
            }

            return SavePrefab(root, "Chunk_Default");
        }

        private static GameObject CreateNpcPrefab(Material material)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "Npc_Raider";
            go.transform.localScale = new Vector3(0.8f, 0.9f, 0.8f);
            go.GetComponent<Renderer>().sharedMaterial = material;

            AddMaterialKey(go, PropMaterialKey);
            go.AddComponent<WanderingAiAgent>();

            return SavePrefab(go, "Npc_Raider");
        }

        private static GameObject CreateSimplePropPrefab(string name, PrimitiveType primitive,
            Vector3 scale, Material material)
        {
            GameObject go = GameObject.CreatePrimitive(primitive);
            go.name = name;
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = material;
            AddMaterialKey(go, PropMaterialKey);

            return SavePrefab(go, name);
        }

        private static void AddMaterialKey(GameObject target, string key)
        {
            MaterialKeyTag tag = target.AddComponent<MaterialKeyTag>();
            using (var writer = new Writer(tag))
            {
                writer.Set("_materialKey", key);
                writer.Set("_materialSlot", -1);
            }
        }

        private static GameObject SavePrefab(GameObject instance, string name)
        {
            string path = $"{PrefabsFolder}/{name}.prefab";
            GameObject prefab = PrefabUtility.SaveAsPrefabAsset(instance, path);
            Object.DestroyImmediate(instance);

            if (prefab == null) throw new InvalidOperationException($"[MetaLoop] Failed to save prefab '{path}'.");
            return prefab;
        }

        // ---- Assets -----------------------------------------------------------------------

        private static T CreateAsset<T>(string name) where T : ScriptableObject
        {
            var asset = ScriptableObject.CreateInstance<T>();
            AssetDatabase.CreateAsset(asset, $"{AssetsFolder}/{name}.asset");
            return asset;
        }

        private static ShaderVariantSet CreateVariantSet(TierMaterials ground, TierMaterials prop)
        {
            var set = CreateAsset<ShaderVariantSet>("ShaderVariantSet");

            using (var writer = new Writer(set))
            {
                SerializedProperty groups = writer.Find("_groups");
                groups.arraySize = 2;

                WriteVariantGroup(groups.GetArrayElementAtIndex(0), GroundMaterialKey, ground.Materials);
                WriteVariantGroup(groups.GetArrayElementAtIndex(1), PropMaterialKey, prop.Materials);
            }

            set.Build();
            EditorUtility.SetDirty(set);
            return set;
        }

        private static void WriteVariantGroup(SerializedProperty group, string key, Material[] perTier)
        {
            group.FindPropertyRelative("MaterialKey").stringValue = key;

            SerializedProperty tiers = group.FindPropertyRelative("PerTier");
            tiers.arraySize = 4;
            for (int i = 0; i < 4; i++)
            {
                tiers.GetArrayElementAtIndex(i).objectReferenceValue = perTier[i];
            }
        }

        /// <summary>
        /// Four biomes spanning the axes the narrative layer reads, so walking around the sample
        /// visibly changes the dialogue context in the overlay. Only a handful of chunks are
        /// authored; the rest are synthesized deterministically from the world seed.
        /// </summary>
        private static BakedWorldManifest CreateManifest()
        {
            var manifest = CreateAsset<BakedWorldManifest>("BakedWorldManifest");

            var biomes = new[]
            {
                new BakedWorldManifest.BiomeDefinition
                {
                    Id = "biome.dustflats", ClimateId = "climate.arid",
                    DominantFactionId = "faction.scavengers", NarrativeToneId = "tone.desolate",
                    AmbienceProfileId = "ambience.wind", PayloadKey = ChunkPayloadKey,
                    Aridity = 0.9f, Elevation = 0.2f, Hostility = 0.35f,
                    Civilization = 0.15f, Corruption = 0.1f, SelectionWeight = 3f
                },
                new BakedWorldManifest.BiomeDefinition
                {
                    Id = "biome.rustbelt", ClimateId = "climate.temperate",
                    DominantFactionId = "faction.syndicate", NarrativeToneId = "tone.industrial",
                    AmbienceProfileId = "ambience.machinery", PayloadKey = ChunkPayloadKey,
                    Aridity = 0.4f, Elevation = 0.3f, Hostility = 0.55f,
                    Civilization = 0.75f, Corruption = 0.45f, SelectionWeight = 2f
                },
                new BakedWorldManifest.BiomeDefinition
                {
                    Id = "biome.ashwood", ClimateId = "climate.boreal",
                    DominantFactionId = "faction.wardens", NarrativeToneId = "tone.watchful",
                    AmbienceProfileId = "ambience.forest", PayloadKey = ChunkPayloadKey,
                    Aridity = 0.2f, Elevation = 0.6f, Hostility = 0.4f,
                    Civilization = 0.4f, Corruption = 0.2f, SelectionWeight = 2f
                },
                new BakedWorldManifest.BiomeDefinition
                {
                    Id = "biome.blightcore", ClimateId = "climate.irradiated",
                    DominantFactionId = "faction.none", NarrativeToneId = "tone.hostile",
                    AmbienceProfileId = "ambience.geiger", PayloadKey = ChunkPayloadKey,
                    Aridity = 0.6f, Elevation = 0.5f, Hostility = 0.95f,
                    Civilization = 0.05f, Corruption = 0.9f, SelectionWeight = 1f
                }
            };

            // A single authored landmark chunk at the origin, so the landmark path is exercised.
            var authored = new[]
            {
                new BakedWorldManifest.AuthoredChunk
                {
                    X = 0, Z = 0, BiomeIndex = 1, PayloadKeyOverride = string.Empty,
                    DangerRating = 0.5f, PoiCount = 3, LandmarkTier = 2
                }
            };

            manifest.SetBakedData(WorldSeed, ChunkSize, 1, biomes, authored);
            EditorUtility.SetDirty(manifest);
            return manifest;
        }

        private static PrefabChunkPayloadProvider CreatePayloadProvider(GameObject chunkPrefab)
        {
            var provider = CreateAsset<PrefabChunkPayloadProvider>("ChunkPayloadProvider");

            using (var writer = new Writer(provider))
            {
                SerializedProperty entries = writer.Find("_entries");
                entries.arraySize = 1;

                SerializedProperty entry = entries.GetArrayElementAtIndex(0);
                entry.FindPropertyRelative("PayloadKey").stringValue = ChunkPayloadKey;
                entry.FindPropertyRelative("Prefab").objectReferenceValue = chunkPrefab;

                writer.Set("_fallbackPrefab", chunkPrefab);
                writer.Set("_simulateAsyncLoad", true);
            }

            provider.Build();
            EditorUtility.SetDirty(provider);
            return provider;
        }

        private static BiomeArchetypeTable CreateArchetypeTable()
        {
            var table = CreateAsset<BiomeArchetypeTable>("BiomeArchetypeTable");

            var shared = new Func<string, int, int, BiomeArchetypeTable.BiomeEntry>((biomeId, spawners, loot) =>
                new BiomeArchetypeTable.BiomeEntry
                {
                    BiomeId = biomeId,
                    Spawners = new[] { "npc.raider" },
                    Loot = new[] { "loot.crate" },
                    Triggers = new[] { "trigger.ambush" },
                    Ambient = new[] { "prop.rock" },
                    Landmarks = new[] { "landmark.tower" },
                    BaseSpawnerCount = spawners,
                    BaseLootCount = loot,
                    BaseAmbientCount = 10,
                    HostilitySpawnerBonus = 8,
                    CivilizationLootBonus = 6
                });

            var entries = new[]
            {
                shared("biome.dustflats", 2, 2),
                shared("biome.rustbelt", 3, 4),
                shared("biome.ashwood", 3, 2),
                shared("biome.blightcore", 5, 1)
            };

            table.SetEntries(entries, shared("biome.fallback", 2, 2));
            EditorUtility.SetDirty(table);
            return table;
        }

        private static ArchetypeCatalog CreateCatalog(GameObject npc, GameObject loot, GameObject rock,
            GameObject trigger, GameObject landmark)
        {
            var catalog = CreateAsset<ArchetypeCatalog>("ArchetypeCatalog");

            // Live ceilings are the backstop that keeps a bad directive batch from spawning
            // hundreds of NPCs and pushing the process into an OOM kill.
            (string id, GameObject prefab, int pool, int ceiling)[] rows =
            {
                ("npc.raider", npc, 32, 120),
                ("loot.crate", loot, 32, 200),
                ("prop.rock", rock, 64, 400),
                ("trigger.ambush", trigger, 16, 80),
                ("landmark.tower", landmark, 4, 12)
            };

            using (var writer = new Writer(catalog))
            {
                SerializedProperty entries = writer.Find("_entries");
                entries.arraySize = rows.Length;

                for (int i = 0; i < rows.Length; i++)
                {
                    SerializedProperty entry = entries.GetArrayElementAtIndex(i);
                    entry.FindPropertyRelative("ArchetypeId").stringValue = rows[i].id;
                    entry.FindPropertyRelative("Prefab").objectReferenceValue = rows[i].prefab;
                    entry.FindPropertyRelative("PoolCapacity").intValue = rows[i].pool;
                    entry.FindPropertyRelative("LiveCeiling").intValue = rows[i].ceiling;
                }
            }

            EditorUtility.SetDirty(catalog);
            return catalog;
        }

        private static ServiceInstaller[] CreateInstallers(PerformanceProfileTable profileTable,
            ShaderVariantSet variantSet, BakedWorldManifest manifest,
            PrefabChunkPayloadProvider payloads, BiomeArchetypeTable archetypeTable,
            ArchetypeCatalog catalog, IoneEndpointConfig ioneConfig)
        {
            var performance = CreateAsset<PerformanceInstaller>("PerformanceInstaller");
            using (var writer = new Writer(performance))
            {
                writer.Set("_profileTable", profileTable);
                writer.SetEnum("_startingTier", (int)PerformanceTier.Balanced);
                writer.Set("_useAndroidThermalApi", true);
                writer.Set("_useFrameTimeHeuristic", true);
                writer.Set("_applyQualitySettings", true);

                // Off by default: Screen.SetResolution resizes the backbuffer and scales UI with it.
                // A URP project should register a renderScale sink instead.
                writer.Set("_useScreenResolutionScaling", false);
                writer.Set("_installAiTickScheduler", true);
            }

            var rendering = CreateAsset<RenderingInstaller>("RenderingInstaller");
            using (var writer = new Writer(rendering))
            {
                writer.Set("_variantSet", variantSet);

                // No ShaderVariantCollection is recorded yet, so warm-up is off to avoid a
                // misleading warning on every run. Record one from a full playthrough, assign it to
                // the ShaderVariantSet, then turn this back on before shipping.
                writer.Set("_warmUpShadersAtBoot", false);
            }

            var world = CreateAsset<WorldInstaller>("WorldInstaller");
            using (var writer = new Writer(world))
            {
                writer.Set("_manifest", manifest);
                writer.Set("_payloadProvider", payloads);
                writer.Set("_pooledChunksPerKey", 6);
            }

            var gameplay = CreateAsset<GameplayInstaller>("GameplayInstaller");
            using (var writer = new Writer(gameplay))
            {
                writer.Set("_manifest", manifest);
                writer.Set("_archetypeTable", archetypeTable);
                writer.Set("_archetypeCatalog", catalog);
                writer.Set("_ioneConfig", ioneConfig);
                writer.Set("_installBaselineSink", true);

                // On, so the procedural -> narrative coupling is visible in the console.
                writer.Set("_logDialogueContext", true);
            }

            var sample = CreateAsset<SampleInstaller>("SampleInstaller");
            using (var writer = new Writer(sample))
            {
                writer.Set("_dayLengthSeconds", 180f);
                writer.Set("_startTimeOfDay", 0.3f);
            }

            return new ServiceInstaller[] { performance, rendering, world, gameplay, sample };
        }

        // ---- Scene ------------------------------------------------------------------------

        private static void CreateScene(ServiceInstaller[] installers)
        {
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var focus = new GameObject("StreamingFocus");
            focus.transform.position = new Vector3(0f, 2f, 0f);
            focus.AddComponent<OrbitingFocusDriver>();

            Camera camera = Camera.main;
            if (camera != null)
            {
                camera.transform.SetParent(focus.transform, false);
                camera.transform.localPosition = new Vector3(0f, 16f, -26f);
                camera.transform.localRotation = Quaternion.Euler(24f, 0f, 0f);
                camera.farClipPlane = 1500f;
            }

            var bootstrapGo = new GameObject("MetaLoop");
            MetaLoopBootstrap bootstrap = bootstrapGo.AddComponent<MetaLoopBootstrap>();

            using (var writer = new Writer(bootstrap))
            {
                SerializedProperty array = writer.Find("_installers");
                array.arraySize = installers.Length;
                for (int i = 0; i < installers.Length; i++)
                {
                    array.GetArrayElementAtIndex(i).objectReferenceValue = installers[i];
                }

                writer.Set("_streamingFocus", focus.transform);
                writer.Set("_injectSceneConsumersOnAwake", true);
            }

            var overlay = new GameObject("Diagnostics");
            overlay.AddComponent<MetaLoopDiagnosticsOverlay>();

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene, ScenePath);
        }

        // ---- SerializedObject helper --------------------------------------------------------

        /// <summary>
        /// Wires private [SerializeField] fields without forcing public setters onto runtime types.
        ///
        /// It fails loudly on an unknown field name, which is the one real weakness of
        /// SerializedObject wiring: rename a runtime field and this script would otherwise wire
        /// nothing and report success, producing a sample that silently does not work.
        /// </summary>
        private sealed class Writer : IDisposable
        {
            private readonly SerializedObject _serialized;

            public Writer(Object target)
            {
                if (target == null) throw new ArgumentNullException(nameof(target));
                _serialized = new SerializedObject(target);
            }

            public SerializedProperty Find(string path)
            {
                SerializedProperty property = _serialized.FindProperty(path);
                if (property == null)
                {
                    throw new InvalidOperationException(
                        $"[MetaLoop] Field '{path}' not found on " +
                        $"'{_serialized.targetObject.GetType().Name}'. The sample setup script and " +
                        "the runtime field names have diverged — update MetaLoopSampleSetup.");
                }

                return property;
            }

            public Writer Set(string path, Object value)
            {
                Find(path).objectReferenceValue = value;
                return this;
            }

            public Writer Set(string path, string value)
            {
                Find(path).stringValue = value;
                return this;
            }

            public Writer Set(string path, bool value)
            {
                Find(path).boolValue = value;
                return this;
            }

            public Writer Set(string path, int value)
            {
                Find(path).intValue = value;
                return this;
            }

            public Writer Set(string path, float value)
            {
                Find(path).floatValue = value;
                return this;
            }

            public Writer SetEnum(string path, int enumIndex)
            {
                Find(path).enumValueIndex = enumIndex;
                return this;
            }

            public void Dispose() => _serialized.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
