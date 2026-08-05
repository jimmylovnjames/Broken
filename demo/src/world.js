import * as THREE from 'three';
import {
  CHUNK_SIZE,
  biomeForChunk,
  chunkCoordFromWorld,
  directivesForChunk,
} from './constants.js';

function makeGroundMaterial(color, tierIndex) {
  const darken = 1 - tierIndex * 0.04;
  const c = new THREE.Color(color).multiplyScalar(darken);
  return new THREE.MeshStandardMaterial({
    color: c,
    roughness: 0.92,
    metalness: 0.02,
  });
}

function makeNpcMesh() {
  const geo = new THREE.CapsuleGeometry(0.35, 1.0, 4, 8);
  const mat = new THREE.MeshStandardMaterial({ color: 0x8899aa, roughness: 0.6 });
  const mesh = new THREE.Mesh(geo, mat);
  mesh.position.y = 0.85;
  mesh.castShadow = true;
  return mesh;
}

export class WorldStreamer {
  constructor(scene, director) {
    this.scene = scene;
    this.director = director;
    this.chunks = new Map();
    this.npcs = [];
    this.focusChunk = null;
    this.pendingLoads = 0;
    this.loadQueue = [];
    this.budgetUsedMs = 0;
    this.onChunkCrossed = null;
  }

  setFocus(x, z) {
    const chunk = chunkCoordFromWorld(x, z);
    if (!this.focusChunk || !this.focusChunk.equals(chunk)) {
      const prev = this.focusChunk;
      this.focusChunk = chunk;
      this._ringDirty = true;
      if (this.onChunkCrossed && prev) {
        const biome = biomeForChunk(chunk.x, chunk.z);
        this.onChunkCrossed(chunk, biome);
      }
    }
  }

  tick(dt) {
    if (!this.focusChunk) return;

    const radius = this.director.profile.streamRadius;
    const budgetMs = this.director.profile.streamBudgetMs;
    const needed = new Set();

    for (let dx = -radius; dx <= radius; dx++) {
      for (let dz = -radius; dz <= radius; dz++) {
        const cx = this.focusChunk.x + dx;
        const cz = this.focusChunk.z + dz;
        needed.add(`${cx},${cz}`);
      }
    }

    for (const [key, chunk] of this.chunks) {
      const dist = Math.max(
        Math.abs(chunk.cx - this.focusChunk.x),
        Math.abs(chunk.cz - this.focusChunk.z),
      );
      if (dist > radius + 1) {
        this._unloadChunk(key, chunk);
      }
    }

    this.loadQueue = [];
    for (const key of needed) {
      if (!this.chunks.has(key)) {
        const [cx, cz] = key.split(',').map(Number);
        const dist = Math.max(
          Math.abs(cx - this.focusChunk.x),
          Math.abs(cz - this.focusChunk.z),
        );
        this.loadQueue.push({ cx, cz, dist });
      }
    }
    this.loadQueue.sort((a, b) => a.dist - b.dist);

    this.budgetUsedMs = 0;
    const t0 = performance.now();

    while (this.loadQueue.length > 0 && this.budgetUsedMs < budgetMs) {
      const item = this.loadQueue.shift();
      const key = `${item.cx},${item.cz}`;
      if (!this.chunks.has(key)) {
        this._loadChunk(item.cx, item.cz);
      }
      this.budgetUsedMs = performance.now() - t0;
    }

    this.pendingLoads = this.loadQueue.length;
    this._tickNpcs(dt);
  }

  _loadChunk(cx, cz) {
    const key = `${cx},${cz}`;
    const biome = biomeForChunk(cx, cz);
    const tierIndex = this.director.tierIndex;
    const group = new THREE.Group();
    group.position.set(cx * CHUNK_SIZE, 0, cz * CHUNK_SIZE);

    const ground = new THREE.Mesh(
      new THREE.PlaneGeometry(CHUNK_SIZE, CHUNK_SIZE),
      makeGroundMaterial(biome.color, tierIndex),
    );
    ground.rotation.x = -Math.PI / 2;
    ground.receiveShadow = true;
    group.add(ground);

    const grid = new THREE.GridHelper(CHUNK_SIZE, 8, 0x000000, 0x000000);
    grid.material.opacity = 0.08;
    grid.material.transparent = true;
    grid.position.set(CHUNK_SIZE / 2, 0.02, CHUNK_SIZE / 2);
    group.add(grid);

    const directives = directivesForChunk(cx, cz, biome);
    const entities = [];

    for (const d of directives) {
      if (d.type === 'npc') {
        const npc = {
          mesh: makeNpcMesh(),
          originX: d.x,
          originZ: d.z,
          patrol: d.patrol,
          speed: d.speed,
          angle: Math.random() * Math.PI * 2,
          cx,
          cz,
        };
        npc.mesh.position.set(d.x - cx * CHUNK_SIZE, 0, d.z - cz * CHUNK_SIZE);
        group.add(npc.mesh);
        this.npcs.push(npc);
        entities.push(npc);
      } else if (d.type === 'loot') {
        const box = new THREE.Mesh(
          new THREE.BoxGeometry(0.7, 0.7, 0.7),
          new THREE.MeshStandardMaterial({ color: 0xc8a84a, roughness: 0.5 }),
        );
        box.position.set(d.x - cx * CHUNK_SIZE, 0.35, d.z - cz * CHUNK_SIZE);
        box.castShadow = true;
        group.add(box);
        entities.push(box);
      } else if (d.type === 'rock') {
        const rock = new THREE.Mesh(
          new THREE.SphereGeometry(0.8 * d.scale, 8, 6),
          new THREE.MeshStandardMaterial({ color: 0x666666, roughness: 0.95 }),
        );
        rock.scale.y = 0.7;
        rock.position.set(d.x - cx * CHUNK_SIZE, 0.3 * d.scale, d.z - cz * CHUNK_SIZE);
        rock.castShadow = true;
        group.add(rock);
        entities.push(rock);
      } else if (d.type === 'landmark') {
        const tower = new THREE.Mesh(
          new THREE.BoxGeometry(3, 18, 3),
          new THREE.MeshStandardMaterial({ color: 0x99aacc, roughness: 0.4 }),
        );
        tower.position.set(CHUNK_SIZE / 2, 9, CHUNK_SIZE / 2);
        tower.castShadow = true;
        group.add(tower);
        entities.push(tower);
      }
    }

    this.scene.add(group);
    this.chunks.set(key, { cx, cz, group, biome, entities });
  }

  _unloadChunk(key, chunk) {
    this.scene.remove(chunk.group);
    chunk.group.traverse((obj) => {
      if (obj.geometry) obj.geometry.dispose();
      if (obj.material) {
        if (Array.isArray(obj.material)) obj.material.forEach((m) => m.dispose());
        else obj.material.dispose();
      }
    });
    this.npcs = this.npcs.filter((n) => n.cx !== chunk.cx || n.cz !== chunk.cz);
    this.chunks.delete(key);
  }

  _tickNpcs(dt) {
    const aiHz = this.director.profile.aiHz;
    if (!this._aiAccum) this._aiAccum = 0;
    this._aiAccum += dt;
    const tickInterval = 1 / aiHz;
    let ticked = 0;

    while (this._aiAccum >= tickInterval) {
      this._aiAccum -= tickInterval;
      for (const npc of this.npcs) {
        npc.angle += (npc.speed / npc.patrol) * tickInterval;
        const lx = Math.cos(npc.angle) * npc.patrol;
        const lz = Math.sin(npc.angle) * npc.patrol;
        const chunk = this.chunks.get(`${npc.cx},${npc.cz}`);
        if (chunk) {
          npc.mesh.position.x = (npc.originX - npc.cx * CHUNK_SIZE) + lx;
          npc.mesh.position.z = (npc.originZ - npc.cz * CHUNK_SIZE) + lz;
          npc.mesh.rotation.y += 1.5 * tickInterval;
        }
        ticked++;
      }
    }

    this.lastAiTickCount = ticked;
  }

  residentCount() {
    return this.chunks.size;
  }

  updateTierMaterials() {
    const tierIndex = this.director.tierIndex;
    for (const chunk of this.chunks.values()) {
      const ground = chunk.group.children[0];
      if (ground && ground.material) {
        ground.material.dispose();
        ground.material = makeGroundMaterial(chunk.biome.color, tierIndex);
      }
    }
  }
}
