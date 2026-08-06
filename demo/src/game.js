import * as THREE from 'three';
import { PerformanceDirector } from './performance.js';
import { WorldStreamer } from './world.js';
import { TouchInput } from './input.js';
import { biomeForChunk, chunkCoordFromWorld } from './constants.js';

export class Game {
  constructor(canvas) {
    this.canvas = canvas;
    this.running = false;
    this.diagVisible = false;
    this.prevTier = null;

    this.renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: 'high-performance' });
    this.renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
    this.renderer.setSize(window.innerWidth, window.innerHeight);
    this.renderer.shadowMap.enabled = true;
    this.renderer.shadowMap.type = THREE.PCFSoftShadowMap;
    this.renderer.setClearColor(0x87a8c8);

    this.scene = new THREE.Scene();
    this.scene.fog = new THREE.Fog(0x87a8c8, 80, 420);

    this.camera = new THREE.PerspectiveCamera(70, window.innerWidth / window.innerHeight, 0.2, 600);
    this.camera.position.set(0, 1.7, 0);

    const hemi = new THREE.HemisphereLight(0xc8e0ff, 0x3a4a32, 0.65);
    this.scene.add(hemi);

    this.sun = new THREE.DirectionalLight(0xfff4e0, 1.1);
    this.sun.position.set(60, 100, 40);
    this.sun.castShadow = true;
    this.sun.shadow.mapSize.set(1024, 1024);
    this.sun.shadow.camera.near = 1;
    this.sun.shadow.camera.far = 200;
    this.sun.shadow.camera.left = -80;
    this.sun.shadow.camera.right = 80;
    this.sun.shadow.camera.top = 80;
    this.sun.shadow.camera.bottom = -80;
    this.scene.add(this.sun);

    this.director = new PerformanceDirector();
    this.streamer = new WorldStreamer(this.scene, this.director);
    this.input = new TouchInput();

    this.player = {
      x: 64,
      y: 1.7,
      z: 64,
      yaw: 0,
      pitch: 0,
      speed: 8,
      sprintMult: 2.2,
    };

    this.narrative = {
      biome: null,
      version: 0,
    };

    this.streamer.onChunkCrossed = (chunk, biome) => {
      this.narrative.biome = biome;
      this.narrative.version++;
      this._showBiomeToast(biome);
      console.log(`Dialogue context -> biome=${biome.id} faction=${biome.faction} hostility=${biome.hostility.toFixed(2)}`);
    };

    this._clock = new THREE.Clock();
    this._diagPanel = document.getElementById('diag-panel');
    this._tierBadge = document.getElementById('tier-badge');
    this._biomeToast = document.getElementById('biome-toast');
    this._diagTimer = 0;

    window.addEventListener('resize', () => this._resize());
    document.getElementById('diag-toggle').addEventListener('click', () => {
      this.diagVisible = !this.diagVisible;
      this._diagPanel.classList.toggle('hidden', !this.diagVisible);
    });
  }

  start() {
    this.running = true;
    const chunk = chunkCoordFromWorld(this.player.x, this.player.z);
    this.streamer.focusChunk = chunk;
    this.narrative.biome = biomeForChunk(chunk.x, chunk.z);
    this._loop();
  }

  _resize() {
    const w = window.innerWidth;
    const h = window.innerHeight;
    this.camera.aspect = w / h;
    this.camera.updateProjectionMatrix();
    const scale = this.director.profile.renderScale;
    this.renderer.setSize(w * scale, h * scale, false);
    this.canvas.style.width = `${w}px`;
    this.canvas.style.height = `${h}px`;
  }

  _showBiomeToast(biome) {
    this._biomeToast.textContent = `${biome.name} · ${biome.faction} · ${biome.tone}`;
    this._biomeToast.classList.remove('hidden');
    clearTimeout(this._toastTimer);
    this._toastTimer = setTimeout(() => this._biomeToast.classList.add('hidden'), 2200);
  }

  _loop() {
    if (!this.running) return;
    requestAnimationFrame(() => this._loop());

    const dt = Math.min(this._clock.getDelta(), 0.05);
    this._update(dt);
    this._render();
  }

  _update(dt) {
    const input = this.input;
    const sprinting = input.sprinting;
    const speed = this.player.speed * (sprinting ? this.player.sprintMult : 1);

    if (input.move.x !== 0 || input.move.y !== 0) {
      const len = Math.hypot(input.move.x, input.move.y) || 1;
      const mx = input.move.x / len;
      const my = input.move.y / len;
      const sin = Math.sin(this.player.yaw);
      const cos = Math.cos(this.player.yaw);
      this.player.x += (mx * cos + my * sin) * speed * dt;
      this.player.z += (-mx * sin + my * cos) * speed * dt;
    }

    const look = input.consumeLook();
    this.player.yaw -= look.x;
    this.player.pitch -= look.y;
    this.player.pitch = Math.max(-1.2, Math.min(1.2, this.player.pitch));

    this.director.tick(dt, sprinting);
    this.streamer.setFocus(this.player.x, this.player.z);
    this.streamer.tick(dt);

    if (this.prevTier !== this.director.tier) {
      if (this.prevTier && this.director.tierIndex < tierIndexFromName(this.prevTier)) {
        this.director.noteRegret();
      }
      this.streamer.updateTierMaterials();
      this.prevTier = this.director.tier;
      this._resize();
    }

    const profile = this.director.profile;
    this.sun.castShadow = profile.shadowDist > 0;
    this.sun.shadow.camera.far = Math.max(40, profile.shadowDist * 2);

    this.camera.position.set(this.player.x, this.player.y, this.player.z);
    const euler = new THREE.Euler(this.player.pitch, this.player.yaw, 0, 'YXZ');
    this.camera.quaternion.setFromEuler(euler);

    this._diagTimer += dt;
    if (this._diagTimer > 0.25) {
      this._diagTimer = 0;
      this._updateHud();
    }
  }

  _updateHud() {
    const d = this.director;
    const p = d.profile;
    const s = this.streamer;
    const n = this.narrative.biome;
    const fps = (1000 / Math.max(1, d.smoothedFrameMs())).toFixed(0);

    this._tierBadge.textContent = `TIER ${d.tier}`;
    this._tierBadge.className = `tier-${d.tier.toLowerCase()}`;

    if (!this.diagVisible) return;

    const lines = [
      `FRAME  ${d.smoothedFrameMs().toFixed(1)} ms  (${fps} fps)`,
      `TIER   ${d.tier}   pressure ${d.pressure.toFixed(2)}   thermal ${d.thermalSeverity} (heuristic)`,
      `SCALE  lod ${p.lodBias.toFixed(1)}   shadow ${p.shadowDist > 0 ? p.shadowDist : 'off'}   rscale ${p.renderScale.toFixed(2)}`,
      `WORLD  chunk ${s.focusChunk}   resident ${s.residentCount()}   pending ${s.pendingLoads}   radius ${p.streamRadius}`,
      `AI     agents ${s.npcs.length}   ticked/frame ${s.lastAiTickCount || 0}   hz ${p.aiHz}`,
    ];

    if (n) {
      lines.push(
        `STORY  ${n.id}   faction ${n.faction}   tone ${n.tone}`,
        `       hostility ${n.hostility.toFixed(2)}  civ ${n.civ.toFixed(2)}  v${this.narrative.version}`,
      );
    }

    lines.push('[ℹ] toggle');
    this._diagPanel.textContent = lines.join('\n');
  }

  _render() {
    this.renderer.render(this.scene, this.camera);
  }
}

function tierIndexFromName(name) {
  return ['Survival', 'Low', 'Medium', 'High', 'Flagship'].indexOf(name);
}
