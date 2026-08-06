export const CHUNK_SIZE = 128;
export const WORLD_SEED = 20260805;

export const TIERS = ['Survival', 'Low', 'Medium', 'High', 'Flagship'];
export const TIER_INDEX = { Survival: 0, Low: 1, Medium: 2, High: 3, Flagship: 4 };

export const PROFILES = [
  { lodBias: 0.5, shadowDist: 0, mipLimit: 3, renderScale: 0.55, streamRadius: 1, streamBudgetMs: 1.5, aiHz: 3 },
  { lodBias: 1.0, shadowDist: 20, mipLimit: 2, renderScale: 0.70, streamRadius: 2, streamBudgetMs: 2.0, aiHz: 5 },
  { lodBias: 1.5, shadowDist: 40, mipLimit: 1, renderScale: 0.85, streamRadius: 3, streamBudgetMs: 2.5, aiHz: 10 },
  { lodBias: 2.0, shadowDist: 60, mipLimit: 0, renderScale: 1.0, streamRadius: 4, streamBudgetMs: 3.0, aiHz: 15 },
  { lodBias: 2.5, shadowDist: 80, mipLimit: 0, renderScale: 1.0, streamRadius: 5, streamBudgetMs: 4.0, aiHz: 20 },
];

export const BIOMES = [
  { id: 'scrubland', name: 'Scrubland', faction: 'nomads', tone: 'wary', color: 0x9a5a42, hostility: 0.55, civ: 0.25 },
  { id: 'badlands', name: 'Badlands', faction: 'raiders', tone: 'hostile', color: 0x7a3a32, hostility: 0.85, civ: 0.10 },
  { id: 'grassland', name: 'Grassland', faction: 'settlers', tone: 'neutral', color: 0x4a7a3a, hostility: 0.35, civ: 0.65 },
  { id: 'highland', name: 'Highland', faction: 'clans', tone: 'stoic', color: 0x3a6a5a, hostility: 0.45, civ: 0.40 },
  { id: 'marsh', name: 'Marsh', faction: 'hermits', tone: 'cryptic', color: 0x3a5a4a, hostility: 0.60, civ: 0.15 },
  { id: 'tundra', name: 'Tundra', faction: 'watchers', tone: 'cold', color: 0x4a6a8a, hostility: 0.50, civ: 0.30 },
];

export function chunkCoordFromWorld(x, z) {
  return {
    x: Math.floor(x / CHUNK_SIZE),
    z: Math.floor(z / CHUNK_SIZE),
    key() { return ((this.x & 0xffffffff) << 32) | (this.z & 0xffffffff); },
    equals(o) { return this.x === o.x && this.z === o.z; },
    ringDistance(o) { return Math.max(Math.abs(this.x - o.x), Math.abs(this.z - o.z)); },
    toString() { return `(${this.x},${this.z})`; },
  };
}

export function hash32(a, b, c = 0) {
  let h = WORLD_SEED ^ (a * 374761393) ^ (b * 668265263) ^ (c * 1274126177);
  h = Math.imul(h ^ (h >>> 13), 1274126177);
  return (h ^ (h >>> 16)) >>> 0;
}

export function biomeForChunk(cx, cz) {
  const h = hash32(cx, cz, 7);
  return BIOMES[h % BIOMES.length];
}

export function rngForChunk(cx, cz, salt = 0) {
  let state = hash32(cx, cz, salt);
  return {
    next() {
      state ^= state << 13;
      state ^= state >>> 17;
      state ^= state << 5;
      return (state >>> 0) / 0xffffffff;
    },
    range(min, max) { return min + this.next() * (max - min); },
    int(min, max) { return Math.floor(this.range(min, max + 1)); },
  };
}

export function directivesForChunk(cx, cz, biome) {
  const rng = rngForChunk(cx, cz, 3);
  const margin = CHUNK_SIZE * 0.06;
  const min = margin;
  const max = CHUNK_SIZE - margin;
  const baseX = cx * CHUNK_SIZE;
  const baseZ = cz * CHUNK_SIZE;

  const spawnerCount = Math.floor(1 + biome.hostility * 4);
  const lootCount = Math.floor(1 + biome.civ * 3);
  const props = 2 + rng.int(0, 3);

  const list = [];

  for (let i = 0; i < spawnerCount; i++) {
    list.push({
      type: 'npc',
      x: baseX + rng.range(min, max),
      z: baseZ + rng.range(min, max),
      patrol: rng.range(4, 9),
      speed: rng.range(1.8, 3.2),
    });
  }

  for (let i = 0; i < lootCount; i++) {
    list.push({
      type: 'loot',
      x: baseX + rng.range(min, max),
      z: baseZ + rng.range(min, max),
    });
  }

  for (let i = 0; i < props; i++) {
    list.push({
      type: 'rock',
      x: baseX + rng.range(min, max),
      z: baseZ + rng.range(min, max),
      scale: rng.range(0.6, 1.4),
    });
  }

  if (rng.next() > 0.85) {
    list.push({
      type: 'landmark',
      x: baseX + CHUNK_SIZE * 0.5,
      z: baseZ + CHUNK_SIZE * 0.5,
    });
  }

  return list;
}
