import { PROFILES, TIER_INDEX } from './constants.js';

export class PerformanceDirector {
  constructor() {
    this.tierIndex = TIER_INDEX.High;
    this.pressure = 0;
    this.thermalSeverity = 'None';
    this.dwellDown = 0;
    this.dwellUp = 0;
    this.regretMultiplier = 1;
    this.strikes = new Map();
    this.frameMsHistory = [];
    this.lastSample = { severity: 'None', headroom: 1, authoritative: false };
  }

  get tier() {
    return ['Survival', 'Low', 'Medium', 'High', 'Flagship'][this.tierIndex];
  }

  get profile() {
    return PROFILES[this.tierIndex];
  }

  tick(dt, sprinting) {
    const frameMs = dt * 1000;
    this.frameMsHistory.push(frameMs);
    if (this.frameMsHistory.length > 30) this.frameMsHistory.shift();
    const avgMs = this.frameMsHistory.reduce((a, b) => a + b, 0) / this.frameMsHistory.length;

    const targetFps = sprinting ? 45 : 60;
    const targetMs = 1000 / targetFps;
    const framePressure = Math.max(0, (avgMs - targetMs) / targetMs);
    const sprintPressure = sprinting ? 0.15 : 0;
    this.pressure = Math.min(1, framePressure * 0.7 + sprintPressure);

    this.lastSample = {
      severity: this.pressure > 0.75 ? 'Severe' : this.pressure > 0.5 ? 'Moderate' : 'None',
      headroom: Math.max(0, 1 - this.pressure),
      authoritative: false,
    };
    this.thermalSeverity = this.lastSample.severity;

    if (this.pressure > 0.72) {
      this.dwellDown += dt;
      this.dwellUp = 0;
      if (this.dwellDown > 2 / this.regretMultiplier && this.tierIndex > 0) {
        this.downgrade();
        this.dwellDown = 0;
      }
    } else if (this.pressure < 0.38) {
      this.dwellUp += dt;
      this.dwellDown = 0;
      const dwellNeeded = 20 * this.regretMultiplier;
      if (this.dwellUp > dwellNeeded && this.tierIndex < PROFILES.length - 1) {
        if (!this.isLockedOut(this.tierIndex + 1)) {
          this.upgrade();
        }
        this.dwellUp = 0;
      }
    } else {
      this.dwellDown *= 0.9;
      this.dwellUp *= 0.9;
    }

    if (this.lastSample.severity === 'Severe' && this.tierIndex > 0) {
      this.tierIndex = 0;
      this.dwellDown = 0;
      this.dwellUp = 0;
    }
  }

  downgrade() {
    const from = this.tierIndex;
    this.tierIndex = Math.max(0, this.tierIndex - 1);
    if (from !== this.tierIndex) {
      this.regretMultiplier = Math.min(4, this.regretMultiplier * 1.5);
    }
  }

  upgrade() {
    const to = this.tierIndex + 1;
    this.tierIndex = to;
    this._pendingUpgrade = { tier: to, time: performance.now() };
  }

  noteRegret() {
    if (!this._pendingUpgrade) return;
    const elapsed = performance.now() - this._pendingUpgrade.time;
    if (elapsed < 25000) {
      const tier = this._pendingUpgrade.tier;
      const strikes = (this.strikes.get(tier) || 0) + 1;
      this.strikes.set(tier, strikes);
      this.regretMultiplier = Math.min(4, this.regretMultiplier * 2);
    }
    this._pendingUpgrade = null;
  }

  isLockedOut(tier) {
    const strikes = this.strikes.get(tier) || 0;
    return strikes >= 2;
  }

  smoothedFrameMs() {
    if (!this.frameMsHistory.length) return 16.6;
    return this.frameMsHistory.reduce((a, b) => a + b, 0) / this.frameMsHistory.length;
  }
}
