# MetaLoop Mobile Demo

A browser-playable demo of the MetaLoop open-world scaffold. No Unity or app install required — open the URL on your phone and play.

## What you'll see

- **Chunk streaming** — terrain tiles load and unload as you move (128 m chunks, same as the Unity sample)
- **NPC patrol** — capsule agents orbit at AI tick rates governed by performance tier
- **Thermal governance** — sprint to heat the device; the governor drops tier, shrinking stream radius, AI Hz, and render scale
- **Narrative context** — crossing chunk boundaries updates biome/faction/tone (logged to console; toast on screen)
- **Diagnostics overlay** — tap **ℹ** for the same quantities the Unity `MetaLoopDiagnosticsOverlay` reports

## Play on your phone

### Option A — Local network (fastest for development)

```bash
cd demo
npx --yes serve -l 4173
```

Find your machine's LAN IP (e.g. `192.168.1.42`), then on your phone open:

```
http://192.168.1.42:4173
```

Phone and computer must be on the same Wi‑Fi.

### Option B — GitHub Pages / any static host

Deploy the `demo/` folder to any static host. The demo uses ES modules and loads Three.js from jsDelivr CDN — no build step.

## Controls

| Input | Action |
|-------|--------|
| Left thumbstick | Move |
| Right side drag | Look |
| Sprint button | Run faster (stresses streaming + thermal governor) |
| ℹ button | Toggle diagnostics |

Desktop: WASD + mouse drag + Shift.

## Unity Android build

For the full Unity sample with JNI thermal probes and the real `WorldStreamer`:

1. Create a Unity 2022+ project and copy `Assets/MetaLoop/`
2. Run **MetaLoop → Create Sample Setup**
3. File → Build Settings → Android → Build and Run

See the root [README.md](../README.md) for details.

## Tech

- Three.js (WebGL)
- No bundler — static files + import maps
- Mirrors MetaLoop sample constants (`CHUNK_SIZE=128`, `WORLD_SEED=20260805`)
