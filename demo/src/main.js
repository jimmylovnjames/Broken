import { Game } from './game.js';

const loading = document.getElementById('loading');
const startScreen = document.getElementById('start-screen');
const hud = document.getElementById('hud');
const controls = document.getElementById('controls');
const canvas = document.getElementById('game');
const playBtn = document.getElementById('play-btn');

let game = null;

async function boot() {
  try {
    game = new Game(canvas);
    loading.classList.add('hidden');
    startScreen.classList.remove('hidden');
  } catch (err) {
    loading.querySelector('p').textContent = `Failed to load: ${err.message}`;
    console.error(err);
  }
}

playBtn.addEventListener('click', () => {
  startScreen.classList.add('hidden');
  hud.classList.remove('hidden');
  controls.classList.remove('hidden');
  game.start();
});

// Prevent pull-to-refresh on mobile
document.body.addEventListener('touchmove', (e) => {
  if (e.target === document.body) e.preventDefault();
}, { passive: false });

boot();
