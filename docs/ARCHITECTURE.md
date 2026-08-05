# MetaLoop — Architecture

Android open-world FPS RPG meta-loop: procedural world generation, narrative context, and mobile
thermal governance, coupled through one dispatcher.

---

## 1. Dependency analysis

### 1.1 The three external systems are not peers

The single most consequential decision in this design is refusing to treat Sceelix, ione and
Baseline as three runtime dependencies of equal standing. They are not:

| System | What it actually is | Correct tier | Runtime cost on device |
|---|---|---|---|
| **Sceelix** | Node-graph procedural generation. Desktop authoring tool, .NET, not a mobile runtime. | Bake-time producer | **Zero.** No Sceelix code ships. |
| **ione API** | Network service. Latency-variable, failable, non-deterministic, rate-limited. | Bake-time producer + optional runtime enrichment | Bounded, cancellable, never blocking |
| **Baseline** | NPC dialogue/narrative runtime. Consumes world semantics. | Runtime consumer | Per-context-change push, ~4 Hz max |

Putting a graph evaluator or an HTTP round-trip on the critical path of a chunk streamer is the
failure mode that kills these projects. Both producers are therefore *upstream of a frozen data
contract*, and the runtime only ever reads baked, immutable data.

### 1.2 Flow

```
AUTHORING / BAKE  (desktop, offline, no frame budget)
  ┌────────────────┐
  │ Sceelix graphs │──┐
  └────────────────┘  │   ┌──────────────┐   ┌──────────────────────┐
                      ├──►│ Bake pipeline│──►│ BakedWorldManifest   │  (immutable asset)
  ┌────────────────┐  │   └──────────────┘   │ + ione directive cache│
  │   ione API     │──┘                      └──────────────────────┘
  └────────────────┘

RUNTIME  (Android, 16.6 ms)
  BakedWorldManifest ──► WorldStreamer ─────┐
  PowerManager (JNI) ──► PerformanceDirector┤
  SystemInfo         ──► MobileShaderCtrl ──┤
                                            ▼
                                    CentralDispatcher
                              (ServiceRegistry + EventBus + tick order)
                                            │
        ┌───────────────────┬───────────────┼──────────────────┬─────────────────┐
        ▼                   ▼               ▼                  ▼                 ▼
  LevelConstructor   NarrativeAssembler  AiTickScheduler  QualitySettings   (your systems)
        │                   │
        ▼                   ▼
  IArchetypeFactory   IDialogueContextSink ──► Baseline
```

Every arrow crossing a subsystem boundary is either a **contract resolved from the registry** or an
**event published on the bus**. There are no direct subsystem-to-subsystem references anywhere.

### 1.3 Assembly topology — the coupling rule, enforced by the compiler

```
MetaLoop.Contracts     ← interfaces + POD structs only. Zero dependencies.
      ▲
MetaLoop.Core          ← CentralDispatcher, ServiceRegistry, EventBus, MetaLoopBehaviour
      ▲
  ┌───┴─────┬─────────────┬──────────────┬────────────┐
World   Performance   Rendering      Gameplay     (future subsystems)
  └───┬─────┴─────────────┴──────────────┴────────────┘
      ▲
MetaLoop.Composition   ← the ONLY assembly that knows any concrete type. Installers + bootstrap.
```

Six runtime assemblies. `World` cannot reference `Gameplay`; `Gameplay` cannot reference `World`.
Both reference `Contracts`. If someone tries to shortcut, it does not compile — which is the point:
the architecture is not a convention anyone has to remember.

### 1.4 The procedural → narrative path

There is exactly one, and it has no branches:

```
Sceelix biome graph
  └─► BiomeMetadata (baked)                     ← hostility, civilization, corruption, tone, faction
        └─► BakedWorldManifest.TryGetBiome()
              └─► NarrativeContextAssembler      ← triggered by FocusChunkChangedEvent
                    └─► NarrativeContext         ← flat, blittable, diffed, version-stamped
                          └─► IDialogueContextSink
                                └─► BaselineDialogueContextSink → world.hostility, world.faction, …
```

The assembler performs a **straight copy** of the biome axes — no second tuning curve, no narrative
side reinterpretation. A second curve is precisely how procedural and narrative drift apart over a
production cycle. Retune a biome in Sceelix, rebake, and NPC dialogue shifts with no narrative-side
edit.

---

## 2. CentralDispatcher

`CentralDispatcher` owns three things and nothing else:

1. **`ServiceRegistry`** — who exists
2. **`EventBus`** — how they talk
3. **an ordered system list** — when they run

### 2.1 Singleton-free service location

No static instance. No `Current`. No `Instance`. A registry is constructed by the composition root,
handed to systems during `Initialize`, and pushed into scene components through `IServiceConsumer`.
Consequences that were the actual goal:

- Two dispatchers can coexist — play mode plus a test fixture, or a split-screen harness.
- Nothing survives a scene unload by accident.
- Every dependency of every system is visible at the one call site that builds it.

Resolution is `TypeIndex<T>.Value` → array index. No `Dictionary<Type, object>`, no `typeof()` on
the hot path, no allocation. IL2CPP gives each closed generic its own static storage, so this
compiles down to a static field load.

Runtime-spawned objects are injected by whoever spawned them (`MetaLoopBootstrap.Inject`). There is
deliberately no global for a new object to reach into.

### 2.2 Zero-allocation event bus

```csharp
public delegate void MetaEventHandler<T>(in T evt) where T : struct;
```

- `where T : struct` makes boxing impossible on publish.
- `in T` avoids copying large payload structs.
- One `Channel<T>` per event type, reached by dense integer index.
- Publish iterates a flat array — no enumerator, no LINQ, no closure.

### 2.3 Zero memory leaks — structural, not procedural

The classic leak is an event bus holding a strong delegate reference to a destroyed
MonoBehaviour, pinning its GameObject, meshes and textures for the session. Five mechanisms
close it:

| Mechanism | Where | What it prevents |
|---|---|---|
| `Subscribe` returns `IDisposable` — the only way to unsubscribe | `EventBus` | Ambiguous ownership of a subscription |
| `MetaLoopBehaviour.Subscribe` auto-disposes in `OnDestroy` | `MetaLoopBehaviour` | Component leaks — the common case |
| Deferred mutation during dispatch | `EventBus.Channel<T>` | Corrupted iteration and skipped handlers on reentrant unsubscribe |
| Live-subscriber count reported on dispose (dev builds) | `EventBus.Dispose` | Silent leaks — the report names the offending contract |
| Registry disposes `IDisposable` services in reverse registration order | `ServiceRegistry.Dispose` | Services outliving the registry that made them |

Plus, in the streaming layer: every in-flight load owns a `CancellationTokenSource` that is
cancelled **and disposed** when its chunk leaves the ring. An undisposed CTS with a registered
callback is a genuine managed leak, and at streaming rates it is thousands per session.

Re-registering an occupied contract **throws**. Silent replacement is how you end up with two live
copies of a system, one of which nobody ticks.

### 2.4 Fault isolation

- A handler that throws is logged; remaining handlers still run.
- A system that throws during `Tick` is logged; after 3 consecutive throws it is **quarantined**
  for the session. Log spam from a system throwing every frame costs more frame time than the
  system did.
- A system that throws during `Initialize` **aborts startup**. A half-built world is worse than a
  clean failure.

---

## 3. Extension model

Adding a subsystem requires editing **zero existing files**:

1. Define its contract in `MetaLoop.Contracts`.
2. Implement `IMetaLoopSystem` (+ `ITickable` and/or `IPerformanceScalable`).
3. Write a `ServiceInstaller` asset.
4. Drop the installer into `MetaLoopBootstrap.Installers`.

Every seam is an explicit interface with a documented contract, and hidden state is confined to
each system's own fields. Swapping the asset backend from prefabs to Addressables is one line in
`WorldInstaller` — the streamer, level constructor and narrative assembler never learn which
backend they run on.

---

## 4. Async backend

Default: `System.Threading.Tasks.ValueTask`, driven by Unity's `SynchronizationContext`
(continuations resume on the main thread during the player loop). Zero external packages, compiles
in any Unity 2022+ project.

Preferred: **UniTask**, enabled by a deliberate two-step:

1. Add `UniTask` to the `references` array of each MetaLoop `.asmdef`.
2. Add `METALOOP_UNITASK` to Scripting Define Symbols.

This is *not* wired through asmdef `versionDefines` on purpose: a versionDefine flips the `#if`
based on package presence, but the assembly reference still has to be added by hand — leaving a
window where the code compiles against a type the assembly cannot see. An explicit two-step never
half-configures.

For optional packages that can live in their *own* assembly there is a better answer, used by
`MetaLoop.Integrations.Addressables`: pair `versionDefines` with `defineConstraints` on the same
asmdef. Unity resolves the version define first, the constraint then fails when the package is
absent, and the whole assembly — reference included — is skipped rather than failing to compile.
UniTask cannot use that trick because its types appear in core interface signatures, not in an
isolated adapter.

Call sites alias the task type per file, so the backend swap is a compile-time no-op:

```csharp
#if METALOOP_UNITASK
using GameTask = Cysharp.Threading.Tasks.UniTask;
#else
using GameTask = System.Threading.Tasks.ValueTask;
#endif
```

Both paths are verified to compile (see §7).

---

## 5. Stated assumptions

Nothing below was invented; where an external API is not available in this repository, a seam is
declared instead of a fabricated method name.

| # | Assumption | Where it is isolated |
|---|---|---|
| 1 | **Baseline Engine's SDK is not vendored here.** Its API surface is not reproduced. `IBaselineContextWriter` is the contract MetaLoop guarantees; binding it to the real SDK is one class. | `BaselineDialogueContextSink.cs` |
| 2 | **ione's wire format is not documented here.** The request/response DTOs are a *declared* schema, not a reproduction. Point `IoneEndpointConfig` at your service and align the DTOs. | `IoneLevelDirectiveSource.cs` |
| 3 | **Sceelix export format is project-specific.** The runtime consumes `BakedWorldManifest`; the editor-side importer that writes it from a Sceelix export is intentionally left to your pipeline. `SetBakedData` is its entry point. | `BakedWorldManifest.cs` |
| 4 | Chunk prefab roots are saved **active** with top-level children saved **inactive**, enabling budgeted activation. Prefabs that ignore this still work — they just cost their whole activation on one frame. | `WorldStreamer.cs` |
| 5 | Render scale is exposed through `IRenderScaleSink` rather than referencing URP. A URP project implements it over `UniversalRenderPipelineAsset.renderScale` in ~5 lines. A no-package `Screen.SetResolution` sink ships as the default. | `QualitySettingsScalable.cs` |

Every Android and Unity API used is real and documented: `PowerManager.getCurrentThermalStatus`
(API 29), `PowerManager.getThermalHeadroom` (API 30), `Shader.globalMaximumLOD`,
`ShaderVariantCollection.WarmUp`, `QualitySettings.asyncUploadTimeSlice`, `Application.lowMemory`.

---

## 6. Frame-cost model

| Path | Per-frame synchronous cost | Allocation |
|---|---|---|
| Focus tracking | 1 floor-divide + 1 compare | none |
| Ring evaluation | only on chunk-boundary crossing; `(2r+1)²` integer probes | none |
| Load pump | bounded by `MaxConcurrentChunkLoads` and the ms budget | none |
| Chunk activation | time-sliced against `StreamingBudgetMs`, spills to next frame | none |
| Directive spawning | time-sliced against 50% of `StreamingBudgetMs` | pooled buffers |
| AI | one bucket of agents, `⌈population / MaxAgentsPerFrame⌉` buckets minimum | none |
| Event publish | flat array iteration | none |
| Service resolve | one array index | none |

---

## 7. Verification performed

The package was type-checked with `dotnet build` (C# 9, netstandard2.1) against a stub of the
UnityEngine API surface it uses. **Eight configurations, all clean with zero warnings:**

| Configuration | Exercises |
|---|---|
| `UNITY_ANDROID; UNITY_2022_2_OR_NEWER; DEVELOPMENT_BUILD` | JNI thermal path, dev-only diagnostics |
| `UNITY_EDITOR; UNITY_2022_2_OR_NEWER` | Editor bake entry points, the setup script, non-JNI fallback |
| `UNITY_2022_2_OR_NEWER; UNITY_IOS` | Non-Android platform path |
| `UNITY_ANDROID; UNITY_2022_2_OR_NEWER; UNITY_2023_1_OR_NEWER` | `globalTextureMipmapLimit` vs `masterTextureLimit` |
| `UNITY_ANDROID` (no 2022_2) | `FindObjectsOfType` fallback |
| `METALOOP_UNITASK; UNITY_ANDROID; UNITY_2022_2_OR_NEWER` | UniTask aliases and custom-task async methods |
| `METALOOP_ADDRESSABLES; UNITY_EDITOR; …` | Addressables integration assembly |
| `METALOOP_ADDRESSABLES; METALOOP_UNITASK; …` | Both optional backends together |

The governors are the reason the suite is worth having: between them, thermal and memory account for 42 of the 124 tests, and both are pure logic behind an injected clock and an injected probe.

### 7.1 Edit-mode test suite — 124 tests, all passing

`Assets/MetaLoop/Tests/EditMode/` covers every subsystem that is pure C# and therefore executable
without a device:

| Fixture | Tests | What it pins down |
|---|---|---|
| `ChunkIndexMapTests` | 10 | Probe/rehash/tombstone correctness, including a 40 000-operation differential test against `Dictionary`. A bug here loses chunks silently. |
| `EventBusTests` + `DisposableBagTests` | 16 | Reentrant subscribe/unsubscribe during dispatch, handler ordering, fault isolation, teardown severing. |
| `PerformanceDirectorTests` | 23 | Dwell timing, hysteresis dead zone, predictive-headroom downgrade, emergency bypass, heuristic discounting, regret backoff, per-tier strike lockout, and a 30-minute sawtooth simulation. |
| `AiTickSchedulerTests` | 11 | Bucket maths, per-frame cap without starvation, per-agent delta semantics, generation-checked handles. |
| `DeterministicLevelDirectiveSourceTests` | 14 | Determinism across instances, chunk-bound containment, archetype allow-listing, biome→density coupling, tier gating. |
| `MemoryDirectorTests` | 19 | Pressure ramp, staged escalation, priority ordering, trim pacing, recovery hysteresis, and non-authoritative discounting. |
| `StringId` / `ChunkCoord` / `DirectiveBufferPool` / `XorShiftRandom` / `ServiceRegistry` | 31 | Hash stability (pinned literal), signed-coordinate packing, floor-vs-truncate, pool bucketing and caps, registry duplicate rejection and reverse-order disposal. |

Four bugs have been found and fixed so far — two by the tests, two by building the sample scene
that exercises the runtime layer the tests cannot reach:

1. **`AiTickScheduler` ignored the frame rate in the profile it was handed**, reading it back off
   the `PerformanceDirector` instead and silently falling back to a hardcoded 30 when no director
   was registered. Bucket counts — and therefore every agent's tick rate — were computed from a
   different profile than the one being applied.
2. **`PerformanceDirector` read `Time.unscaledDeltaTime` directly**, which made the governor
   untestable despite being explicitly designed to be testable without a device. Its time base is
   now injectable, defaulting to `Time.unscaledDeltaTime`.
3. **`LevelConstructor` never injected services into spawned archetypes.** §3 and the bootstrap
   both state that runtime-spawned objects are injected by whoever spawned them — but the level
   constructor did not. A spawned `AiAgentBehaviour` therefore never reached the tick scheduler and
   simply stood still, with no error to explain why. Injection is now a shared
   `ServiceInjection.Inject` used by both the bootstrap and the constructor.
4. **`PooledArchetypeFactory` reused pooled instances without resetting them.** `ChunkInstancePool`
   had a reset hook; the archetype factory did not, so a recycled NPC kept the patrol origin it
   captured in its previous chunk and teleported back to it on its first tick. The reset contract
   (`IPoolResettable`, moved from `MetaLoop.World` into `Contracts` since both pools now use it) is
   applied on the way *out* of both pools.

Running them:

- **In Unity:** Window → General → Test Runner → EditMode → Run All.
- **Headless (no Unity):** the suite is plain NUnit over plain C#, so it also runs under
  `dotnet test` against a stub of the UnityEngine surface. That is how it was executed here.

What the verification **does** establish: the code compiles across every `#if` branch, references
no non-existent Unity API, and the pure-logic core behaves as specified — including over simulated
timescales no manual test would cover.

What it does **not** establish: anything requiring the Unity runtime. `WorldStreamer`,
`MobileShaderController`, `LevelConstructor`, `PooledArchetypeFactory`, `ServiceInjection` and
`MetaLoopBootstrap` all need real GameObjects, real async frame scheduling and a real render
pipeline, so they are covered by neither the type check nor the edit-mode suite — note that bugs 3
and 4 above both live in exactly that gap, which is the honest measure of how much it hides. Nor
does the headless harness exercise the `InternalsVisibleTo` that Unity needs for `ChunkIndexMap`;
in the flat harness everything compiles into one assembly.

**The editor API surface is the weakest link.** `MetaLoopSampleSetup` was type-checked against
UnityEditor stubs written from memory, so that check proves internal consistency and correct use of
MetaLoop's own types — not that `AssetDatabase`, `PrefabUtility`, `SerializedObject` and
`EditorSceneManager` signatures match the real editor. The sample setup command is the one piece of
this repository that has not been meaningfully verified. Run it first; it fails loudly on a
field-name mismatch by design.

### 7.2 The sample scene

`MetaLoop → Create Sample Setup` builds a running scene under `Assets/MetaLoopSample/`. Its purpose
is not demonstration — it is the only way to exercise the runtime layer above, and the fastest route
to the device measurements in `docs/RISKS.md`. The diagnostics overlay (F1) reports every governed
quantity, and deliberately rebuilds its text at 4 Hz into a reused `StringBuilder`: an overlay that
allocates per frame is itself a GC source large enough to invalidate the GC.Alloc reading it exists
to help you take.

Device behaviour needs a real project, real content and a real phone; see `docs/RISKS.md` for what
to measure first.
