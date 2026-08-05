export class TouchInput {
  constructor() {
    this.move = { x: 0, y: 0 };
    this.look = { x: 0, y: 0 };
    this.sprinting = false;
    this._joyActive = false;
    this._joyId = null;
    this._joyCenter = { x: 0, y: 0 };
    this._lookId = null;
    this._lookLast = { x: 0, y: 0 };

    this.joystickZone = document.getElementById('joystick-zone');
    this.joystickKnob = document.getElementById('joystick-knob');
    this.lookZone = document.getElementById('look-zone');
    this.sprintBtn = document.getElementById('sprint-btn');

    this._bind();
  }

  _bind() {
    const maxRadius = 40;

    const updateJoystick = (clientX, clientY) => {
      let dx = clientX - this._joyCenter.x;
      let dy = clientY - this._joyCenter.y;
      const len = Math.hypot(dx, dy);
      if (len > maxRadius) {
        dx = (dx / len) * maxRadius;
        dy = (dy / len) * maxRadius;
      }
      this.joystickKnob.style.transform = `translate(${dx}px, ${dy}px)`;
      this.move.x = dx / maxRadius;
      this.move.y = -dy / maxRadius;
    };

    const resetJoystick = () => {
      this._joyActive = false;
      this._joyId = null;
      this.move.x = 0;
      this.move.y = 0;
      this.joystickKnob.style.transform = 'translate(0, 0)';
    };

    this.joystickZone.addEventListener('touchstart', (e) => {
      e.preventDefault();
      const t = e.changedTouches[0];
      this._joyActive = true;
      this._joyId = t.identifier;
      const rect = this.joystickZone.getBoundingClientRect();
      this._joyCenter = { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2 };
      updateJoystick(t.clientX, t.clientY);
    }, { passive: false });

    this.joystickZone.addEventListener('touchmove', (e) => {
      e.preventDefault();
      for (const t of e.changedTouches) {
        if (t.identifier === this._joyId) updateJoystick(t.clientX, t.clientY);
      }
    }, { passive: false });

    this.joystickZone.addEventListener('touchend', (e) => {
      e.preventDefault();
      for (const t of e.changedTouches) {
        if (t.identifier === this._joyId) resetJoystick();
      }
    }, { passive: false });

    this.lookZone.addEventListener('touchstart', (e) => {
      e.preventDefault();
      const t = e.changedTouches[0];
      this._lookId = t.identifier;
      this._lookLast = { x: t.clientX, y: t.clientY };
    }, { passive: false });

    this.lookZone.addEventListener('touchmove', (e) => {
      e.preventDefault();
      for (const t of e.changedTouches) {
        if (t.identifier === this._lookId) {
          const dx = t.clientX - this._lookLast.x;
          const dy = t.clientY - this._lookLast.y;
          this.look.x += dx * 0.004;
          this.look.y += dy * 0.003;
          this.look.y = Math.max(-1.2, Math.min(1.2, this.look.y));
          this._lookLast = { x: t.clientX, y: t.clientY };
        }
      }
    }, { passive: false });

    this.lookZone.addEventListener('touchend', (e) => {
      for (const t of e.changedTouches) {
        if (t.identifier === this._lookId) this._lookId = null;
      }
    });

    const setSprint = (on) => {
      this.sprinting = on;
      this.sprintBtn.classList.toggle('active', on);
    };

    this.sprintBtn.addEventListener('touchstart', (e) => {
      e.preventDefault();
      setSprint(true);
    }, { passive: false });
    this.sprintBtn.addEventListener('touchend', (e) => {
      e.preventDefault();
      setSprint(false);
    }, { passive: false });
    this.sprintBtn.addEventListener('mousedown', () => setSprint(true));
    this.sprintBtn.addEventListener('mouseup', () => setSprint(false));

    // Desktop fallback
    window.addEventListener('keydown', (e) => {
      if (e.code === 'ShiftLeft' || e.code === 'ShiftRight') setSprint(true);
      if (e.code === 'KeyW') this.move.y = 1;
      if (e.code === 'KeyS') this.move.y = -1;
      if (e.code === 'KeyA') this.move.x = -1;
      if (e.code === 'KeyD') this.move.x = 1;
    });
    window.addEventListener('keyup', (e) => {
      if (e.code === 'ShiftLeft' || e.code === 'ShiftRight') setSprint(false);
      if (['KeyW', 'KeyS'].includes(e.code)) this.move.y = 0;
      if (['KeyA', 'KeyD'].includes(e.code)) this.move.x = 0;
    });

    let mouseDown = false;
    this.lookZone.addEventListener('mousedown', (e) => {
      mouseDown = true;
      this._lookLast = { x: e.clientX, y: e.clientY };
    });
    window.addEventListener('mousemove', (e) => {
      if (!mouseDown) return;
      const dx = e.clientX - this._lookLast.x;
      const dy = e.clientY - this._lookLast.y;
      this.look.x += dx * 0.004;
      this.look.y += dy * 0.003;
      this.look.y = Math.max(-1.2, Math.min(1.2, this.look.y));
      this._lookLast = { x: e.clientX, y: e.clientY };
    });
    window.addEventListener('mouseup', () => { mouseDown = false; });
  }

  consumeLook() {
    const out = { ...this.look };
    this.look.x *= 0.85;
    this.look.y *= 0.85;
    if (Math.abs(this.look.x) < 0.0001) this.look.x = 0;
    if (Math.abs(this.look.y) < 0.0001) this.look.y = 0;
    return out;
  }
}
