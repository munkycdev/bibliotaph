// The player's sound: an <audio> element a layer, each fed a track's whole file as a blob. Two layers hold the music,
// so one track can fade out while the next fades in; three more loop as ambience under it, and two play a sound once
// over everything. A layer is made when it is first used. A track's bytes come through the same cache as a book's, so
// one played before plays again without the network.
//
// How loud a layer plays is a Web Audio gain rather than the element's own volume, which iOS Safari ignores and which
// can only be stepped: a gain ramps smoothly, and that is what a fade is. Where the browser gives no audio context, or
// hasn't let it start yet, the element's volume is stepped in its place.
//
// The music shows in the browser's and the system's media controls (the Media Session API), whose keys come back to
// the page as commands; the ambience and the one-shots stay out of them.
import { BookCache, trim } from './bookcache.js';

let owner = null;
let context;
/** The music layer whose place the bar and the media controls show. */
let front = 'music0';
const layers = {};

function clamp(value) { return Math.min(1, Math.max(0, Number.isFinite(value) ? value : 0)); }

function finite(value) { return Number.isFinite(value) ? value : 0; }

/** The page's audio context, made once: null where the browser has none. */
function audioContext() {
  if (context !== undefined) return context;
  const Make = window.AudioContext ?? window.webkitAudioContext;
  try { context = Make ? new Make({ latencyHint: 'playback' }) : null; } catch { context = null; }
  // Safari: this is something to listen to, so it plays with the ring switch off, as a music app does.
  try { if (navigator.audioSession) navigator.audioSession.type = 'playback'; } catch { }
  return context;
}

/** Starts the audio context if the browser will let it: it waits for a click or a key on a page that has had none. */
async function wake() {
  const audio = audioContext();
  if (!audio || audio.state === 'running') return;
  try { await Promise.race([audio.resume(), new Promise(resolve => setTimeout(resolve, 400))]); } catch { }
}

class Layer {
  constructor(name) {
    this.name = name;
    this.audio = new Audio();
    this.audio.preload = 'auto';
    this.url = null;
    this.ready = false;
    this.load = 0;
    this.lastTick = 0;
    this.gain = null;
    // Where the volume is going: from one level to another between two moments, so where it is now can be worked out.
    this.from = 1;
    this.to = 1;
    this.began = 0;
    this.lasts = 0;
    this.stepper = null;
    this.after = null;
    this.audio.addEventListener('ended', () => { if (!this.audio.loop) owner?.invokeMethodAsync('Ended', this.name); });
    this.audio.addEventListener('error', () => {
      // Only once it played: a file that won't open says why to open().
      if (this.ready) owner?.invokeMethodAsync('Failed', this.name, failure(this.audio.error));
    });
    this.audio.addEventListener('timeupdate', () => {
      // A few times a second is enough for the bar; timeupdate can come much faster.
      const now = performance.now();
      if (this.name !== front || now - this.lastTick < 240) return;
      this.lastTick = now;
      owner?.invokeMethodAsync('Tick', this.audio.currentTime, finite(this.audio.duration));
      position(this.audio);
    });
  }

  async open(track, loop) {
    const load = ++this.load;
    this.close();
    this.load = load;
    this.audio.loop = !!loop;
    let bytes;
    try {
      const cache = await BookCache.open(track.key, track.size, () => owner.invokeMethodAsync('Link', track.documentId),
        { title: track.title, entryId: track.entryId, documentId: track.documentId });
      trim(track.key).catch(() => { });
      bytes = await cache.read(0, track.size);
    } catch (e) {
      return load === this.load ? "The file couldn't be read from your storage. Its drive may need connecting again." : 'moved on';
    }
    if (load !== this.load) return 'moved on';
    this.url = URL.createObjectURL(new Blob([bytes], { type: track.mediaType }));
    this.audio.src = this.url;
    try {
      await new Promise((resolve, reject) => {
        this.audio.addEventListener('canplay', resolve, { once: true });
        this.audio.addEventListener('error', () => reject(this.audio.error), { once: true });
      });
    } catch (e) {
      if (load !== this.load) return 'moved on';
      this.close();
      return failure(e);
    }
    if (load !== this.load) return 'moved on';
    this.ready = true;
    return null;
  }

  close() {
    this.load++;
    this.ready = false;
    this.settle();
    this.audio.pause();
    if (this.url) {
      this.audio.removeAttribute('src');
      this.audio.load();
      URL.revokeObjectURL(this.url);
      this.url = null;
    }
  }

  /** Forgets what was to happen at the end of a fade: something newer was asked of the layer. */
  settle() {
    clearTimeout(this.after);
    this.after = null;
  }

  /** Routes the element through a gain, once the audio context runs; false while it has to make do with its own volume. */
  attach() {
    if (this.gain) return true;
    const audio = audioContext();
    if (!audio || audio.state !== 'running') return false;
    try {
      const source = audio.createMediaElementSource(this.audio);
      this.gain = audio.createGain();
      this.gain.gain.value = this.now();
      source.connect(this.gain).connect(audio.destination);
      this.audio.volume = 1;
      return true;
    } catch {
      this.gain = null;
      return false;
    }
  }

  /** How loud the layer is at this moment, part-way through a fade or at rest. */
  now() {
    if (this.lasts <= 0) return this.to;
    const part = Math.min(1, (performance.now() - this.began) / this.lasts);
    return this.from + (this.to - this.from) * part;
  }

  /** Moves the volume to a level, from where it is now, over some seconds; at once with none. */
  level(value, seconds = 0) {
    const from = this.now();
    this.from = from;
    this.to = clamp(value);
    this.began = performance.now();
    this.lasts = Math.max(0, seconds) * 1000;
    clearInterval(this.stepper);
    this.stepper = null;
    if (this.attach()) {
      const gain = this.gain.gain;
      const at = context.currentTime;
      gain.cancelScheduledValues(at);
      gain.setValueAtTime(from, at);
      if (this.lasts > 0) gain.linearRampToValueAtTime(this.to, at + seconds);
      else gain.setValueAtTime(this.to, at);
      return;
    }
    if (this.lasts <= 0) {
      this.audio.volume = this.to;
      return;
    }
    this.stepper = setInterval(() => {
      this.audio.volume = clamp(this.now());
      if (performance.now() - this.began >= this.lasts) {
        clearInterval(this.stepper);
        this.stepper = null;
      }
    }, 30);
  }
}

function layer(name) { return layers[name] ??= new Layer(name); }

function failure(error) {
  switch (error?.code) {
    case 4: return "This browser can't play this kind of audio file.";
    case 3: return 'The file is damaged, so the browser stopped playing it.';
    default: return 'The browser stopped playing the file.';
  }
}

function position(audio) {
  try {
    if (navigator.mediaSession?.setPositionState && Number.isFinite(audio.duration) && audio.duration > 0)
      navigator.mediaSession.setPositionState({ duration: audio.duration, position: Math.min(audio.currentTime, audio.duration), playbackRate: 1 });
  } catch { }
}

/** Starts the player for the page, which hears back through Ended, Failed, Tick, Key and Link. */
export function init(page) {
  owner = page;
  audioContext();
  // The audio context starts with the first click or key, and again after the browser has put it to sleep.
  for (const gesture of ['pointerdown', 'keydown', 'touchend']) document.addEventListener(gesture, () => { wake(); }, { capture: true, passive: true });
  document.addEventListener('visibilitychange', () => { if (!document.hidden) wake(); });
  const session = navigator.mediaSession;
  if (!session) return;
  for (const [action, key] of [['play', 'play'], ['pause', 'pause'], ['nexttrack', 'next'], ['previoustrack', 'previous'], ['stop', 'stop']]) {
    try { session.setActionHandler(action, () => owner?.invokeMethodAsync('Key', key)); } catch { }
  }
  try { session.setActionHandler('seekto', e => seek(e.seekTime)); } catch { }
}

/**
 * Loads a track on a layer, ready to play: null once it can, else why it can't.
 * @param {string} name the layer: music0, music1, loop0…, once0…
 * @param {{key: string, size: number, mediaType: string, title: string, entryId: number, documentId: number}} track
 * @param {boolean} loop whether it goes round until it is stopped
 */
export function open(name, track, loop) { return layer(name).open(track, loop); }

/**
 * Plays a layer at a level from 0 to 1, fading in from silence over some seconds, or at once with none. False when
 * the browser wants a click first: the bar shows Play.
 */
export async function play(name, level, seconds) {
  const playing = layer(name);
  await wake();
  playing.settle();
  if (seconds > 0) {
    playing.level(0);
    playing.level(level, seconds);
  } else playing.level(level);
  try {
    await playing.audio.play();
    return true;
  } catch {
    return false;
  }
}

/**
 * Moves a layer's volume to a level over some seconds and then, if asked, pauses it or closes it: a fade out. A
 * later play or fade of the layer calls that off.
 * @param {'pause'|'close'|null} then
 */
export function fade(name, level, seconds, then) {
  const fading = layers[name];
  if (!fading) return;
  fading.settle();
  fading.level(level, seconds);
  if (!then) return;
  const load = fading.load;
  fading.after = setTimeout(() => {
    fading.after = null;
    if (then === 'close') {
      if (load === fading.load) fading.close();
    } else fading.audio.pause();
  }, Math.max(0, seconds) * 1000 + 40);
}

export function pause(name) {
  const paused = layers[name];
  if (!paused) return;
  paused.settle();
  paused.audio.pause();
}

export function close(name) { layers[name]?.close(); }

export function closeAll() { for (const each of Object.values(layers)) each.close(); }

/** The music layer whose place the bar shows, and which Seek, Restart and Where speak of. */
export function setFront(name) { front = name; }

export function seek(seconds) {
  const audio = layer(front).audio;
  audio.currentTime = Math.max(0, seconds);
  position(audio);
}

export function restart() { seek(0); }

export function where() { return layer(front).audio.currentTime; }

/** How long the cross-fade is, kept in this browser as light or dark is: null before one was chosen. */
export function crossFade() {
  try { return localStorage.getItem('bibliotaph.cross-fade'); } catch { return null; }
}

export function setCrossFade(seconds) {
  try { localStorage.setItem('bibliotaph.cross-fade', String(seconds)); } catch { /* private window: kept for this page only */ }
}

/** What the media controls show for the music, or nothing. */
export function nowPlaying(track, playing) {
  const session = navigator.mediaSession;
  if (!session) return;
  if (!track) {
    session.metadata = null;
    session.playbackState = 'none';
    return;
  }
  session.metadata = new MediaMetadata({
    title: track.title,
    artist: track.artist ?? '',
    album: track.album ?? '',
    artwork: track.cover ? [{ src: track.cover }] : [],
  });
  session.playbackState = playing ? 'playing' : 'paused';
  try {
    session.setActionHandler('nexttrack', track.canGoNext ? () => owner?.invokeMethodAsync('Key', 'next') : null);
  } catch { }
}
