# Top 5 technical risks — Android open-world FPS RPG

Ranked by expected damage × likelihood on this architecture. Each mitigation names the code that
implements it, and each entry states what is *not* covered so nobody mistakes a scaffold for a
solved problem.

---

## Risk 1 — GC pauses on the streaming path

**Why it is #1.** Boehm/incremental GC on ARM collects a few hundred KB in 3–12 ms. That is a
dropped frame, and it lands preferentially when the player rounds a corner into new terrain —
because that is exactly when the streamer, the level constructor and the narrative assembler all
allocate at once. It never reproduces in the editor on a desktop CPU.

**Allocation sources this architecture would otherwise have:** boxed event payloads, string biome
keys, `Dictionary<Type, object>` service lookups, `GetComponentsInChildren` returning fresh arrays
per chunk, LINQ in ring evaluation, per-chunk directive arrays, sorted-insert comparers.

**Mitigations, implemented:**

| Mitigation | Code |
|---|---|
| `MetaEventHandler<T>(in T) where T : struct` — boxing is impossible, large payloads are not copied | `Contracts/Core/EventContracts.cs` |
| `TypeIndex<T>` dense integer index — service resolve and event publish are one array index, no `Type`, no comparer | `Core/TypeIndex.cs` |
| `StringId` (FNV-1a interned int) everywhere a string key would appear; debug names compiled out of release | `Contracts/Core/StringId.cs` |
| `ChunkIndexMap` — open-addressed `long→int` with an inlined compare, avoiding `EqualityComparer<long>.Default`'s virtual call per probe under IL2CPP | `World/ChunkIndexMap.cs` |
| Ring-by-ring outward walk produces distance ordering **for free** — no sort, no comparer, no allocation | `World/WorldStreamer.RebuildLoadQueue` |
| Cursor dequeue instead of `List.RemoveAt(0)` — no O(n) shift on the frame a ring rebuilds | `World/WorldStreamer.PumpLoadQueue` |
| `DirectiveBufferPool` — power-of-two bucketed reuse of directive arrays, shared across all sources | `Gameplay/Level/DirectiveBufferPool.cs` |
| Shared `List<T>` buffers for `GetComponentsInChildren` instead of the array-returning overload | `Rendering/MobileShaderController` |
| Object pooling at both chunk and archetype granularity | `World/ChunkInstancePool.cs`, `Gameplay/Level/PooledArchetypeFactory.cs` |

**Not covered — do this in the project:** enable **Incremental GC** in Player Settings, and gate CI
on a Memory Profiler snapshot diff across a scripted 10-minute traversal. Target: **zero** GC.Alloc
in the steady-state streaming loop, verified with the Profiler's GC Alloc column, not by inspection.

---

## Risk 2 — Thermal throttling, and the governor that oscillates trying to fix it

**Why it hurts.** Sustained-performance clocks on Android are roughly 55–70% of burst. A game tuned
to burst performance is a game that looks great for 4 minutes and then degrades for the next 40.
Worse, the naive fix — scale down when hot, scale up when cool — produces a visible sawtooth every
20–40 seconds, which players report as "stuttering" far more often than a consistently lower tier.

**Mitigations, implemented in `Performance/PerformanceDirector.cs`:**

| Mitigation | Detail |
|---|---|
| **Predictive** headroom term | `PowerManager.getThermalHeadroom(10)` (API 30) forecasts throttling *before* clocks are clamped. Reacting to `THERMAL_STATUS_SEVERE` means reacting after the player already saw the stutter. |
| Three-signal fusion, combined with **max not average** | OS severity ∪ headroom forecast ∪ smoothed frame time. Averaging lets a good signal mask a bad one. |
| **Asymmetric dwell** | Downgrade in ~2 s, upgrade in ~20 s. Heat hurts immediately; recovery is not urgent. |
| **Hysteresis band** | Separate up/down thresholds (0.38 / 0.72). Pressure hovering mid-range changes nothing. |
| **Regret backoff** | An upgrade undone within 25 s doubles the next upgrade dwell, up to 4×. The governor converges on the tier the device *sustains* instead of hunting around it. |
| **Emergency bypass** | At authoritative `Severe`+, drop straight to `Survival`, ignoring every timer. There is no scenario where riding out a dwell at that severity is right. |
| Heuristic signals **discounted** (×0.75) and never allowed to trigger the emergency path | `ThermalSample.IsAuthoritative` |
| Governor runs on **unscaled** time | A device does not cool down because the player opened the pause menu. |
| Graceful degradation | `AndroidPowerThermalProvider` is inert below API 29 and off-device; `FrameTimeThermalProvider` covers everything else and catches non-thermal regressions too. |

**Measured** (`SawtoothScenario_ConvergesInsteadOfOscillatingForever`, 30 simulated minutes against
a device that sustains Balanced but not High):

| Governor design | Behaviour | Transitions in 30 min |
|---|---|---|
| Bare dwell only | 22 s cycle (20 s upgrade + 2 s downgrade) | ~163 |
| + global regret backoff, capped 4× | widens to an 82 s cycle | 46 |
| **+ per-tier strike lockout (shipped)** | **converges; silent after ~16 min** | **10** |

Global backoff alone only slows the sawtooth, because it never learns *which* tier the device
cannot hold — it just waits longer before making the same mistake again. The shipped governor
charges a **strike to the tier it upgraded into** whenever that upgrade is regretted inside the
window, and locks that tier out entirely after two strikes. Lockout length doubles per additional
strike (120 s, 240 s, 480 s, …), so a device that keeps failing at High stops being offered High.

Net effect: **16× fewer tier changes** than bare dwell, and the last transition in a 30-minute
session lands around the 16-minute mark — the rest of the session is quiet.

Three deliberate limits on that mechanism, each covered by a test:
- Lockouts **expire**. A permanent one would strand a phone that genuinely cooled down (pocket,
  charger, air conditioning) on a tier well below what it can now sustain.
- Strikes gate **upgrades only**. Blocking a downgrade would trap the game on a tier the device is
  actively overheating on — the exact opposite of the intent.
- `ResetAdaptation()` clears everything, for QA and for a real context change.

**Not covered:** the tuning constants are informed defaults, not measured ones. Retune
`PerformanceProfileTable` per device class during certification — that is why they live in an asset
and not in code. Profile the **sustained** frame budget after 20 minutes of play, never the first
minute.

---

## Risk 3 — Streaming hitches: Instantiate, shader compile, texture upload

**Why it hurts.** Three separate costs land on the frame a chunk appears, and each alone can exceed
the whole frame budget:

- `Instantiate` of a deep hierarchy — Awake/OnEnable for every component, renderer registration
- **First-use shader variant compilation** — 100–300 ms on mid-range Android, per variant
- Texture/mesh upload contending with rendering for the same bus

**Mitigations, implemented:**

| Mitigation | Code |
|---|---|
| **Budgeted activation** — top-level children enabled in batches of 4, charged against `StreamingBudgetMs`, spilling to the next frame | `World/WorldStreamer.ActivateBudgetedAsync` |
| **Budgeted spawning** — directives placed in batches against 50% of the same budget | `Gameplay/Level/LevelConstructor.SpawnBatchAsync` |
| **Chunk hierarchy pooling** — `Destroy` on a deep hierarchy is not free; deactivate + reparent is a fraction of the cost | `World/ChunkInstancePool.cs` |
| **`ShaderVariantCollection.WarmUp()` at boot** — moves the compile to the loading screen, the one moment where 300 ms costs nothing | `Rendering/MobileShaderController.WarmUp` |
| Materials rewritten **before** the chunk renders, never after | `WorldStreamer` calls `ApplyToHierarchy` pre-activation |
| GPU tier resolved **once**, never re-resolved on thermal change — re-resolving would trigger the very compile hitches warm-up exists to avoid | `MobileShaderController` |
| **`asyncUploadTimeSlice` / `asyncUploadBufferSize` per tier** — decides whether a 2K texture arrives over four invisible frames or one visible hitch. Almost always left at engine default in shipped mobile titles. | `Performance/QualitySettingsScalable.cs` |
| Budget re-checks the frame stamp inside async continuations, so accounting survives resumption mid-frame | `WorldStreamer.HasStreamingBudget` |

**Not covered:** `Instantiate` of the chunk root itself is still one synchronous call. Keep chunk
prefabs shallow and push detail into pooled archetypes. Record the variant collection from a **full
playthrough** — a collection recorded from a five-minute editor session is worse than none, because
it creates false confidence.

---

## Risk 4 — Memory ceiling and OOM kill

**Why it hurts.** Android per-app heap limits on 4 GB devices are commonly 256–512 MB of *managed*
heap, with total process RSS policed separately. Texture memory dominates and is the least visible
in a managed profiler. The failure mode is not a slowdown — it is `onTrimMemory` followed by the
OS killing the process. To the player, the game "crashed", and it will not reproduce on the
reviewer's flagship.

**Mitigations, implemented:**

| Mitigation | Code |
|---|---|
| **`TextureMipmapLimit` per tier** (0/0/0/1/2) — the largest single lever on texture RSS, and it is already wired to the thermal governor | `Performance/QualitySettingsScalable.cs` |
| **Hard live ceilings per archetype** — a bad directive batch cannot spawn 500 enemies | `PooledArchetypeFactory` `LiveCeiling` |
| **`Application.lowMemory` → `TrimPools()`** — pools are the first thing to give back when the OS asks | `Gameplay/Level/LevelConstructor.OnLowMemory` |
| Balanced payload ownership — every successful `LoadAsync` is released exactly once, including on the cancelled and slot-recycled paths | `WorldStreamer.LoadChunkAsync` `finally` |
| `CancellationTokenSource` cancelled **and disposed** per chunk | `WorldStreamer.ReleaseSlot` |
| **`sharedMaterials`, never `materials`** — touching `Renderer.material` clones per renderer; on a streamed world that is thousands of leaked Materials and a memory graph that looks like a mystery leak until someone profiles it | `MobileShaderController.RewriteRenderer` |
| Pool caps at every level (chunks per key, idle per archetype, retained buffers per bucket) | pool classes |
| Live-subscriber leak report at teardown, dev builds | `EventBus.Dispose` |
| Streaming radius itself scales with thermal tier (5→2 chunks), and radius is the dominant term in resident memory | `PerformanceProfileTable` |

**Addressables backend, now shipped.** `AddressableChunkPayloadProvider` replaces the prefab
provider without a code change — `WorldInstaller` serializes the abstract `ChunkPayloadProviderAsset`,
so it is an inspector swap. It reference-counts through Addressables, releases handles on the
cancelled and failed paths as well as the happy one, and warns once if outstanding handles climb
past the resident chunk count (which is what a missing `Release` looks like).

It lives in an optional assembly that Unity **skips entirely** when the package is absent —
`versionDefines` maps `com.unity.addressables` to `METALOOP_ADDRESSABLES`, and `defineConstraints`
requires that symbol, so the assembly and its package reference both vanish together. The core
package still compiles with zero optional dependencies.

**Proactive eviction, now shipped.** `MemoryDirector` watches how close the OS is to killing the
process and sheds reclaimable memory in escalating stages before it does.

Two design calls worth stating, because the obvious approach fails silently:

- **It reads system availability, not our own footprint.** The tempting signal,
  `Profiler.GetTotalAllocatedMemoryLong()`, requires `ENABLE_PROFILER` and returns **0 in a release
  player** — a memory governor built on it governs nothing in the build that ships. Instead
  `AndroidMemoryProbe` reads `ActivityManager.MemoryInfo` over JNI: `availMem` measured against
  `threshold`, the level at which the OS starts killing background processes. That is release-safe
  and is a direct read on how close we are to being next.
- **It does not invent a second scaling system.** Streaming radius and mip limit are the biggest
  levers on resident memory and the tier governor already owns both, so `MemoryDirector` exposes
  `IMemoryPressureSource` and `PerformanceDirector` folds it into the same `max()` fusion it runs
  for heat. Memory pressure shrinks the streaming ring through machinery that is already tested.
  What lives in the memory director is only what tiers cannot express: trimming pools.

| Stage | Entry pressure | Trim | Cost to recover |
|---|---|---|---|
| Elevated | 0.50 | `Soft` — halve pools, keep 1 chunk/key | One Instantiate per refill |
| High | 0.75 | `Hard` — empty every pool | A visible hitch when content respawns |
| Critical | 0.92 | `Critical` + `UnloadUnusedAssets` + `GC.Collect` | Hundreds of ms — taken only against an OOM kill |

Trimmables run cheapest-first by `TrimPriority` (directive buffers 0 → archetype pools 10 → chunk
hierarchies 20), so the free reclaim is exhausted before anything the player notices. Escalation is
immediate but **re-trimming is paced at 20 s**: every trim destroys instances that must be rebuilt,
and trimming on a tight loop trades a memory problem for a frame-time one. Recovery needs pressure
to clear a 0.12 band for 12 s. `Application.lowMemory` is wired as the emergency floor, not the
primary signal — by the time it fires you are already in the blast radius.

**Still not covered:** the comfort multiplier and stage thresholds are informed defaults, not
measured ones — retune `MemoryBudgetTable` per device class. And ship ASTC, not ETC2, wherever the
tier supports it.

---

## Risk 5 — Network-dependent world generation (ione)

**Why it hurts.** This is the risk unique to this architecture. A generative service in the world-
build path introduces three failure modes at once: **stalls** (a chunk that waits on a 4-second
round trip is a hole the player is already standing in), **non-determinism** (two players — or the
same player twice — see different worlds from the same seed, which makes every bug report useless),
and **untrusted content** (a model or a compromised endpoint naming archetypes designers never
approved).

**Mitigations, implemented in `Gameplay/Level/IoneLevelDirectiveSource.cs`:**

| Mitigation | Detail |
|---|---|
| **Infallible tail** | The source chain always ends in `DeterministicLevelDirectiveSource` — no I/O, no network, cannot fail. A chunk always populates. Removing that tail is how you ship a game with holes in it on a bad connection. |
| **Never on the critical path** | Cache → baked → remote, with a hard timeout (default 4 s). The constructor moves on; it does not wait. |
| **Disk cache** keyed by (world seed, bake version, ruleset) | A player sees a chunk built the same way every time; a returning player pays no network cost. This is what restores reproducibility. |
| **Concurrency gate** | Crossing a biome border can request a dozen chunks in one frame; letting all of them hit the network is a 30-second stall on a congested link. |
| **Archetype allow-list validation** | Responses may only name archetypes present in `BiomeArchetypeTable` for that biome. Generation stays creative; reachable content stays authored. Treat the response as untrusted input, because it is. |
| **Positions clamped, not trusted** | Out-of-chunk placement would parent to the wrong root and stream out at the wrong time. NaN rejected outright. |
| **Response size capped** at 256 directives before parsing | Bounds the blast radius of a malformed or hostile payload. |
| **No credentials in assets** | `SetAuthorizationToken` takes a short-lived token from your own backend. A provider key shipped inside an APK is a key you have published. |
| **Ruleset versioning** | Placement-logic changes invalidate every cache entry, and salting the RNG by ruleset makes regressions obvious in review instead of invisible. |
| Failure is a **non-event** | Any exception, timeout or parse failure returns `Empty` and falls through. Logged at warning, never fatal. |

**Not covered:** the intended production posture is **bake-time** generation with this runtime path
as enrichment only. Before enabling `IoneEndpointConfig.Enabled` in a shipping build, decide
explicitly what happens to a player who is offline for the entire session — the answer should be
"they get the deterministic world and never notice", and that should be tested in CI with the
network disabled.

---

## What to measure first, in order

1. **GC.Alloc per frame** during scripted traversal — must be 0 in steady state.
2. **Sustained** frame time at minute 20, not minute 1, on a mid-range device.
3. Peak process RSS across a 30-minute session against the target device class ceiling.
4. Frame-time spike distribution at chunk boundaries (p99, not mean).
5. Governor tier timeline over a 30-minute session — look for a sawtooth; there should not be one.
