# MetaLoop

A production-shaped Unity 2022+ scaffold for an Android open-world FPS RPG, coupling **procedural
world generation**, **narrative context**, and **mobile thermal and memory governance** through a
single dispatcher.

- **[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)** — dependency analysis, dispatcher design, assembly
  topology, stated assumptions, verification performed
- **[docs/RISKS.md](docs/RISKS.md)** — top 5 technical risks with code-level mitigations

---

## What this is

Four systems, coupled without coupling their code:

1. **Procedural → narrative sync.** Sceelix biome metadata drives NPC dialogue context through
   exactly one path, with no second tuning curve on the narrative side.
2. **AI-driven scene construction.** A `LevelConstructor` places spawners, loot and triggers from
   the world seed, sourced from the ione API where available and from a deterministic offline
   generator always.
3. **Mobile thermal governance.** A `PerformanceDirector` scales LODs, shadows, textures, render
   scale, streaming radius and AI tick rate against real Android thermal state — *predictively*,
   using `PowerManager.getThermalHeadroom`.
4. **Memory governance.** A `MemoryDirector` watches how close the OS is to killing the process
   (`ActivityManager.MemoryInfo`, release-safe) and sheds pools in escalating stages before it does.
   Its pressure feeds the same tier fusion, so a memory-squeezed device shrinks its streaming ring
   through machinery that already exists.

The core package has **zero external package dependencies** and compiles in any Unity 2022+ project.

## Layout

```
Assets/MetaLoop/Runtime/
  Contracts/     interfaces + POD structs only, zero dependencies
  Core/          CentralDispatcher, ServiceRegistry, EventBus, MetaLoopBehaviour
  World/         WorldStreamer, BakedWorldManifest, ChunkIndexMap, ChunkInstancePool
  Performance/   PerformanceDirector, MemoryDirector, thermal + memory probes, AiTickScheduler
  Rendering/     MobileShaderController, GpuTierDetector, ShaderVariantSet
  Gameplay/      LevelConstructor, directive sources, NarrativeContextAssembler, Baseline sink
  Composition/   MetaLoopBootstrap + installers — the only assembly that knows concrete types
Assets/MetaLoop/Integrations/Addressables/   optional; self-enabling when the package is present
Assets/MetaLoop/Samples/Runtime/             demo focus driver, world clock, diagnostics overlay
Assets/MetaLoop/Tests/EditMode/              124 tests
Assets/MetaLoop/Editor/                      one-click sample setup
```

## Setup

Copy `Assets/MetaLoop/` into your project, then:

**MetaLoop → Create Sample Setup**

That builds everything — materials, placeholder prefabs, all nine ScriptableObjects wired to each
other, five installers, and a scene — under `Assets/MetaLoopSample/`. Press Play.

What you should see, and why each thing is worth watching:

| Observation | What it proves |
|---|---|
| Ground colour (red / ochre / green / blue) | Which GPU tier was detected, and that material variants swapped |
| Chunks appearing and retiring as the focus moves | Streaming, budgeted activation, pooling |
| Capsule NPCs orbiting | The AI scheduler is ticking agents, and injection reached spawned objects |
| **F1** overlay | Tier, thermal severity + headroom, memory stage + pressure, resident/pending chunks, AI buckets, live dialogue context |
| Console `Dialogue context ->` lines | The procedural→narrative path, firing on chunk-boundary crossings |

The sample folder is self-contained and safe to delete. Re-running the command recreates it.

### Play on your phone (no Unity required)

A browser demo lives in [`demo/`](demo/). **Phone only?** Open:

**https://raw.githack.com/jimmylovnjames/Broken/cursor/mobile-web-demo-0eca/demo/index.html**

See [`demo/README.md`](demo/README.md) for controls and other options.

### Manual setup

If you'd rather wire it yourself, create the assets via `Assets → Create → MetaLoop → …` (profile
table → right-click → **Reset To Android Defaults**; shader variant set; world manifest; payload
provider; biome archetype table; archetype catalog; then the installers), add a GameObject with
`MetaLoopBootstrap`, and assign the installers plus a streaming focus.

**Chunk prefab authoring rule:** save the root **active** with its top-level children **inactive**.
That is what lets the streamer spread activation across frames instead of paying the whole cost on
the frame a chunk appears.

## Optional backends

| Package | Enable |
|---|---|
| **Addressables** | Install `com.unity.addressables`. `MetaLoop.Integrations.Addressables` self-enables via `versionDefines` + `defineConstraints`; when the package is absent Unity skips the assembly and its reference together. Then assign `AddressableChunkPayloadProvider` to the World installer in place of the prefab provider — an inspector swap, no code change. |
| **UniTask** | Add `UniTask` to each MetaLoop asmdef's references, then define `METALOOP_UNITASK`. Manual because UniTask's types appear in core interface signatures rather than in an isolated adapter — ARCHITECTURE.md §4. |

**Use the Addressables provider before shipping.** The default prefab provider holds hard
references, so every chunk prefab and its whole texture set loads with the scene.

## Integration points

Three seams are declared rather than implemented, because the corresponding SDK/API is not vendored
in this repository. Each is isolated to a single file — see ARCHITECTURE.md §5:

| Seam | File | What to do |
|---|---|---|
| Baseline Engine | `BaselineDialogueContextSink.cs` | Implement `IBaselineContextWriter` over the real SDK |
| ione API | `IoneLevelDirectiveSource.cs` | Align the DTOs with your deployment; configure the endpoint asset |
| Sceelix import | `BakedWorldManifest.cs` | Write an editor importer calling `SetBakedData` |

## Tests

**124 edit-mode tests, all passing.** Window → General → Test Runner → EditMode → Run All.

They cover every subsystem that is pure C# and therefore runnable without a device: the chunk index
map (including a 40 000-op differential test against `Dictionary`), the event bus under reentrant
dispatch, the thermal and memory governors over simulated minutes, the AI tick scheduler's bucket maths and
delta semantics, and the deterministic directive generator's reproducibility and content
allow-listing.

Writing them found two real bugs; building the sample scene found two more. See
ARCHITECTURE.md §7.1.

## Verification

Type-checked with `dotnet build` (C# 9 / netstandard2.1) against a stub of the UnityEngine surface
it uses, across **eight define configurations** — Android, editor, non-Android, Unity 2023+ API paths,
pre-2022.2 fallback, UniTask, and Addressables — all clean with zero warnings.

Together these establish that the code compiles across every `#if` branch, references no
non-existent Unity API, and that the pure-logic core behaves as specified. They do **not** cover
anything needing the Unity runtime — the streamer, shader controller, level constructor and
bootstrap all require real GameObjects and a real render pipeline. RISKS.md ends with what to
measure on device first, in order.
