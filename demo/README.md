# MetaLoop Mobile Demo

A browser-playable demo of the MetaLoop open-world scaffold. No Unity or app install required — open the URL on your phone and play.

## What you'll see

- **Chunk streaming** — terrain tiles load and unload as you move (128 m chunks, same as the Unity sample)
- **NPC patrol** — capsule agents orbit at AI tick rates governed by performance tier
- **Thermal governance** — sprint to heat the device; the governor drops tier, shrinking stream radius, AI Hz, and render scale
- **Narrative context** — crossing chunk boundaries updates biome/faction/tone (logged to console; toast on screen)
- **Diagnostics overlay** — tap **ℹ** for the same quantities the Unity `MetaLoopDiagnosticsOverlay` reports

## Play on your phone (no computer)

Open this link in **Safari** or **Chrome** on your phone:

**https://raw.githack.com/jimmylovnjames/Broken/cursor/mobile-web-demo-0eca/demo/index.html**

Tap **Tap to Play**. No install, no server, no computer needed.

> Do **not** use the `cdn.jsdelivr.net/gh/...` link — jsDelivr serves HTML as plain text on mobile, so you see source code instead of the game.

### Option A — Local network (if you have a computer)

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
