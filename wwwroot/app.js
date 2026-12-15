const $ = (id) => document.getElementById(id);

const MAX_UPLOAD_BYTES = 10 * 1024 * 1024;
const MAX_SIDE = 1600;
const HISTORY_STEPS = 60;
const HISTORY_BYTES = 160 * 1024 * 1024;

const PALETTE = [
  ['Red', '#d92b2b'], ['Vermilion', '#e4572e'], ['Orange', '#f58a1f'], ['Amber', '#fbb52a'],
  ['Yellow', '#ffe04a'], ['Lime', '#b5d63d'], ['Leaf green', '#5fb04a'], ['Forest green', '#23703f'],
  ['Teal', '#169c93'], ['Aqua', '#7fd6dc'], ['Sky blue', '#59b2ec'], ['Blue', '#2b69d1'],
  ['Navy', '#25356e'], ['Violet', '#7249b8'], ['Lavender', '#bba4e6'], ['Magenta', '#c53a94'],
  ['Pink', '#f58fb4'], ['Blush', '#fcd0cf'], ['Peach', '#f7c8a0'], ['Tan', '#d69d6c'],
  ['Brown', '#8f5a37'], ['Dark brown', '#523325'], ['Light gray', '#c6cbd3'], ['Gray', '#7d8592'],
  ['Black', '#22242a'],
];

const app = $('app'), desk = $('desk'), page = $('page');
const paintCanvas = $('paint'), strokeCanvas = $('stroke'), linesCanvas = $('lines');
const paint = paintCanvas.getContext('2d', { willReadFrequently: true });
const strokeLayer = strokeCanvas.getContext('2d');
const lines = linesCanvas.getContext('2d');

let photo = null;          // source of the current page; lives only in this tab
let incomingPhoto = null;  // a newly chosen photo whose outlines haven't arrived yet
let lineDistance = null;   // per pixel: steps to the nearest outline, capped at 255
let tool = 'fill';
let color = PALETTE[1][1];
let view = { scale: 1, x: 0, y: 0, fitted: true };

const hasPage = () => lineDistance !== null;

// ------------------------------------------------------------------ messages

function showError(text) {
  $('messageText').textContent = text;
  $('message').hidden = false;
}
const hideError = () => { $('message').hidden = true; };
$('messageClose').onclick = hideError;

// ------------------------------------------------------- photo and outlines

async function choosePhoto(file) {
  if (!file) return;
  hideError();
  if (!['image/jpeg', 'image/png', 'image/webp'].includes(file.type))
    return showError('Only JPEG, PNG and WEBP photos are supported.');
  if (file.size > MAX_UPLOAD_BYTES)
    return showError('This photo is too large. The limit is 10 MB.');
  if (history.hasPaint() && !(await confirmNewPage())) return;

  incomingPhoto = await shrink(file);
  await requestOutlines();
}

/**
 * Shrinks big photos before upload, so retuning the outlines is quick on mobile data.
 * Anything the browser can't read goes up unchanged and the server explains what's wrong.
 */
async function shrink(file) {
  let bitmap;
  try {
    bitmap = await createImageBitmap(file);
  } catch {
    return file;
  }
  const ratio = MAX_SIDE / Math.max(bitmap.width, bitmap.height);
  if (ratio >= 1) return file;

  const canvas = document.createElement('canvas');
  canvas.width = Math.max(1, Math.round(bitmap.width * ratio));
  canvas.height = Math.max(1, Math.round(bitmap.height * ratio));
  const ctx = canvas.getContext('2d');
  ctx.fillStyle = '#fff';
  ctx.fillRect(0, 0, canvas.width, canvas.height);
  ctx.imageSmoothingQuality = 'high';
  ctx.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
  bitmap.close();
  return new Promise((resolve) => canvas.toBlob((blob) => resolve(blob ?? file), 'image/jpeg', 0.92));
}

let pending = null;

/** Draws the incoming photo, or redraws the current one. A newer request cancels an older one. */
async function requestOutlines() {
  const source = incomingPhoto ?? photo;
  if (!source) return;
  const isNewPhoto = incomingPhoto !== null;

  pending?.abort();
  const request = pending = new AbortController();
  $('busy').hidden = false;
  try {
    const form = new FormData();
    form.append('detail', $('detail').value);
    form.append('thickness', $('thickness').value);
    form.append('file', source, 'photo');

    const response = await fetch('api/lineart', { method: 'POST', body: form, signal: request.signal });
    if (!response.ok) {
      const problem = await response.json().catch(() => null);
      throw new Error(problem?.error ?? 'The outlines could not be drawn. Please try again.');
    }
    const bitmap = await createImageBitmap(await response.blob());
    if (request.signal.aborted) return;

    cancelGesture();
    showOutlines(bitmap, isNewPhoto);
    photo = source;
    incomingPhoto = null;
    hideError();
  } catch (error) {
    if (request.signal.aborted) return;
    incomingPhoto = null;
    showError(error instanceof TypeError
      ? "Couldn't reach the studio. Check your connection and try again."
      : error.message);
  } finally {
    if (pending === request) {
      pending = null;
      $('busy').hidden = true;
    }
  }
}

function showOutlines(bitmap, isNewPhoto) {
  const { width, height } = bitmap;
  if (isNewPhoto) {
    for (const canvas of [paintCanvas, strokeCanvas, linesCanvas]) {
      canvas.width = width;
      canvas.height = height;
    }
    page.style.width = `${width}px`;
    page.style.height = `${height}px`;
  }

  // Black-on-white becomes black-on-transparent, so color always sits underneath the lines.
  lines.globalCompositeOperation = 'copy';
  lines.drawImage(bitmap, 0, 0);
  bitmap.close();
  const image = lines.getImageData(0, 0, width, height);
  const data = image.data;
  for (let i = 0; i < data.length; i += 4) {
    data[i + 3] = 255 - data[i];
    data[i] = data[i + 1] = data[i + 2] = 0;
  }
  lines.putImageData(image, 0, 0);
  lineDistance = measureLineDistance(data, width, height);

  if (isNewPhoto) {
    history.reset();
    app.classList.add('has-page');
    $('welcome').hidden = true;
    page.hidden = false;
    fitView();
  }
}

/** Breadth-first from every line pixel; 0 = on a line. */
function measureLineDistance(rgba, width, height) {
  const distance = new Uint8Array(width * height).fill(255);
  const queue = new Int32Array(width * height);
  let tail = 0;
  for (let i = 0; i < distance.length; i++)
    if (rgba[i * 4 + 3] > 110) { distance[i] = 0; queue[tail++] = i; }

  const reach = Number($('gap').max) + 1;
  for (let head = 0; head < tail; head++) {
    const i = queue[head], next = distance[i] + 1;
    if (next > reach) break;
    const x = i % width, y = (i / width) | 0;
    for (let ny = Math.max(0, y - 1); ny <= Math.min(height - 1, y + 1); ny++)
      for (let nx = Math.max(0, x - 1); nx <= Math.min(width - 1, x + 1); nx++) {
        const n = ny * width + nx;
        if (distance[n] === 255) { distance[n] = next; queue[tail++] = n; }
      }
  }
  return distance;
}

// ------------------------------------------------------------------- history

/** Each step stores only the rectangle it changed, before and after. */
const history = {
  done: [], undone: [], bytes: 0,

  add(before, x, y) {
    const after = paint.getImageData(x, y, before.width, before.height);
    this.bytes -= sizeOf(this.undone);
    this.undone = [];
    this.done.push({ before, after, x, y });
    this.bytes += before.data.length * 2;
    while (this.done.length > 1 && (this.done.length > HISTORY_STEPS || this.bytes > HISTORY_BYTES))
      this.bytes -= sizeOf([this.done.shift()]);
    this.refresh();
  },
  undo() {
    const step = this.done.pop();
    if (!step) return;
    paint.putImageData(step.before, step.x, step.y);
    this.undone.push(step);
    this.refresh();
  },
  redo() {
    const step = this.undone.pop();
    if (!step) return;
    paint.putImageData(step.after, step.x, step.y);
    this.done.push(step);
    this.refresh();
  },
  reset() {
    this.done = [];
    this.undone = [];
    this.bytes = 0;
    this.refresh();
  },
  hasPaint() {
    if (!hasPage()) return false;
    const { data } = paint.getImageData(0, 0, paintCanvas.width, paintCanvas.height);
    for (let i = 3; i < data.length; i += 4) if (data[i]) return true;
    return false;
  },
  refresh() {
    $('undo').disabled = !this.done.length;
    $('redo').disabled = !this.undone.length;
    $('clear').disabled = !this.hasPaint();
  },
};
const sizeOf = (steps) => steps.reduce((sum, s) => sum + s.before.data.length * 2, 0);

function clearPaint() {
  if (!history.hasPaint()) return;
  const before = paint.getImageData(0, 0, paintCanvas.width, paintCanvas.height);
  paint.clearRect(0, 0, paintCanvas.width, paintCanvas.height);
  history.add(before, 0, 0);
}

// ---------------------------------------------------------------- flood fill

function fillAt(startX, startY) {
  const width = paintCanvas.width, height = paintCanvas.height;
  startX = Math.floor(startX);
  startY = Math.floor(startY);
  if (startX < 0 || startY < 0 || startX >= width || startY >= height) return;

  const start = nearestOpenPixel(startX, startY, width, height);
  if (start < 0) return;

  const image = paint.getImageData(0, 0, width, height);
  const data = image.data;
  // Compare colors as seen on white paper, so clear and nearly clear pixels match.
  const onWhite = (i, channel) => 255 + (data[i * 4 + channel] - 255) * data[i * 4 + 3] / 255;
  const target = [0, 1, 2].map((channel) => onWhite(start, channel));
  const sameColor = (i) =>
    Math.abs(onWhite(i, 0) - target[0]) < 28
    && Math.abs(onWhite(i, 1) - target[1]) < 28
    && Math.abs(onWhite(i, 2) - target[2]) < 28;

  const filled = new Uint8Array(width * height);
  const queue = new Int32Array(width * height);
  let head = 0, tail = 0;
  const visit = (i) => { filled[i] = 1; queue[tail++] = i; };

  // Keeping this far from the lines stops the fill slipping through small breaks in them.
  // Starting in a spot narrower than that means bridging less.
  const gap = Math.min(Number($('gap').value), lineDistance[start] - 1);
  const spread = (i) => { if (!filled[i] && lineDistance[i] > gap && sameColor(i)) visit(i); };

  visit(start);
  while (head < tail) {
    const i = queue[head++], x = i % width;
    if (x > 0) spread(i - 1);
    if (x < width - 1) spread(i + 1);
    if (i >= width) spread(i - width);
    if (i < width * (height - 1)) spread(i + width);
  }

  /** Expands the filled area by a number of pixels, starting from everything filled so far. */
  const grow = (steps, allowed) => {
    head = 0;
    for (let s = 0; s < steps; s++) {
      for (const end = tail; head < end; head++) {
        const i = queue[head], x = i % width, y = (i / width) | 0;
        for (let ny = Math.max(0, y - 1); ny <= Math.min(height - 1, y + 1); ny++)
          for (let nx = Math.max(0, x - 1); nx <= Math.min(width - 1, x + 1); nx++) {
            const n = ny * width + nx;
            if (!filled[n] && allowed(n)) visit(n);
          }
      }
    }
  };
  // Grow back the margin that was kept, up to the lines.
  grow(gap, (i) => lineDistance[i] > 0 && sameColor(i));
  // Then cover the soft edge of neighbouring color, and tuck under the lines so no white shows.
  grow(1, () => true);
  grow(2, (i) => lineDistance[i] === 0);

  const [r, g, b] = [1, 3, 5].map((k) => parseInt(color.slice(k, k + 2), 16));
  let minX = width, maxX = 0, minY = height, maxY = 0;
  for (let k = 0; k < tail; k++) {
    const i = queue[k], x = i % width, y = (i / width) | 0;
    if (x < minX) minX = x;
    if (x > maxX) maxX = x;
    if (y < minY) minY = y;
    if (y > maxY) maxY = y;
    const p = i * 4;
    data[p] = r; data[p + 1] = g; data[p + 2] = b; data[p + 3] = 255;
  }
  const before = paint.getImageData(minX, minY, maxX - minX + 1, maxY - minY + 1);
  paint.putImageData(image, 0, 0);
  history.add(before, minX, minY);
}

/** A tap that lands on a line counts for the closest open spot. */
function nearestOpenPixel(x, y, width, height) {
  for (let radius = 0; radius <= 12; radius++) {
    let best = -1, bestDistance = Infinity;
    for (let ny = Math.max(0, y - radius); ny <= Math.min(height - 1, y + radius); ny++)
      for (let nx = Math.max(0, x - radius); nx <= Math.min(width - 1, x + radius); nx++) {
        if (lineDistance[ny * width + nx] === 0) continue;
        const d = (nx - x) ** 2 + (ny - y) ** 2;
        if (d < bestDistance) { best = ny * width + nx; bestDistance = d; }
      }
    if (best >= 0) return best;
  }
  return -1;
}

// --------------------------------------------------------- brush and eraser

let stroke = null;

function beginStroke(point) {
  const erasing = tool === 'eraser';
  const ctx = erasing ? paint : strokeLayer;
  stroke = {
    ctx, erasing,
    size: Number($('size').value),
    opacity: erasing ? 1 : Number($('opacity').value) / 100,
    // The eraser edits the paint directly, so keep a copy to undo to.
    backup: erasing ? copyCanvas(paintCanvas) : null,
    last: point, mid: point,
    minX: point.x, maxX: point.x, minY: point.y, maxY: point.y,
  };
  ctx.save();
  ctx.globalCompositeOperation = erasing ? 'destination-out' : 'source-over';
  ctx.strokeStyle = ctx.fillStyle = color;
  ctx.lineWidth = stroke.size;
  ctx.lineCap = ctx.lineJoin = 'round';
  // Painting opaque on its own layer keeps overlaps within one stroke from getting darker.
  strokeCanvas.style.opacity = stroke.opacity;
  ctx.beginPath();
  ctx.arc(point.x, point.y, stroke.size / 2, 0, Math.PI * 2);
  ctx.fill();
}

function extendStroke(point) {
  const { ctx, last, mid } = stroke;
  const nextMid = { x: (last.x + point.x) / 2, y: (last.y + point.y) / 2 };
  ctx.beginPath();
  ctx.moveTo(mid.x, mid.y);
  ctx.quadraticCurveTo(last.x, last.y, nextMid.x, nextMid.y);
  ctx.stroke();
  stroke.mid = nextMid;
  stroke.last = point;
  stroke.minX = Math.min(stroke.minX, point.x);
  stroke.maxX = Math.max(stroke.maxX, point.x);
  stroke.minY = Math.min(stroke.minY, point.y);
  stroke.maxY = Math.max(stroke.maxY, point.y);
}

function finishStroke() {
  const s = stroke;
  s.ctx.beginPath();
  s.ctx.moveTo(s.mid.x, s.mid.y);
  s.ctx.lineTo(s.last.x, s.last.y);
  s.ctx.stroke();
  s.ctx.restore();
  stroke = null;

  const pad = s.size / 2 + 2;
  const x = Math.max(0, Math.floor(s.minX - pad)), y = Math.max(0, Math.floor(s.minY - pad));
  const w = Math.min(paintCanvas.width, Math.ceil(s.maxX + pad)) - x;
  const h = Math.min(paintCanvas.height, Math.ceil(s.maxY + pad)) - y;

  if (w > 0 && h > 0) {
    const before = (s.backup?.getContext('2d') ?? paint).getImageData(x, y, w, h);
    if (!s.erasing) {
      paint.globalAlpha = s.opacity;
      paint.drawImage(strokeCanvas, 0, 0);
      paint.globalAlpha = 1;
    }
    history.add(before, x, y);
  }
  clearStrokeLayer();
}

function cancelStroke() {
  if (!stroke) return;
  stroke.ctx.restore();
  if (stroke.erasing) {
    paint.globalCompositeOperation = 'copy';
    paint.drawImage(stroke.backup, 0, 0);
    paint.globalCompositeOperation = 'source-over';
  }
  stroke = null;
  clearStrokeLayer();
}

const clearStrokeLayer = () => strokeLayer.clearRect(0, 0, strokeCanvas.width, strokeCanvas.height);

function copyCanvas(source) {
  const copy = document.createElement('canvas');
  copy.width = source.width;
  copy.height = source.height;
  copy.getContext('2d', { willReadFrequently: true }).drawImage(source, 0, 0);
  return copy;
}

// ---------------------------------------------------------------------- view

function applyView() {
  page.style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.scale})`;
  page.classList.toggle('pixels', view.scale * devicePixelRatio >= 4);
}

function fitScale() {
  const margin = Math.min(28, desk.clientWidth * 0.03);
  const scale = Math.min(
    (desk.clientWidth - margin * 2) / paintCanvas.width,
    (desk.clientHeight - margin * 2) / paintCanvas.height);
  return Math.max(0.02, scale);
}

function fitView() {
  const scale = fitScale();
  view = {
    scale,
    x: (desk.clientWidth - paintCanvas.width * scale) / 2,
    y: (desk.clientHeight - paintCanvas.height * scale) / 2,
    fitted: true,
  };
  applyView();
}

/** Zooms around a point given in desk coordinates. */
function zoomAt(factor, cx, cy) {
  const scale = Math.min(12, Math.max(fitScale() * 0.5, view.scale * factor));
  const change = scale / view.scale;
  moveView(scale, cx - (cx - view.x) * change, cy - (cy - view.y) * change);
}

/** Always leaves some of the page on screen. */
function moveView(scale, x, y) {
  const keep = 60;
  view = {
    scale,
    x: Math.min(desk.clientWidth - keep, Math.max(keep - paintCanvas.width * scale, x)),
    y: Math.min(desk.clientHeight - keep, Math.max(keep - paintCanvas.height * scale, y)),
    fitted: false,
  };
  applyView();
}

function onDesk(e) {
  const box = desk.getBoundingClientRect();
  return { x: e.clientX - box.left, y: e.clientY - box.top };
}

function onPage(e) {
  const p = onDesk(e);
  return { x: (p.x - view.x) / view.scale, y: (p.y - view.y) / view.scale };
}

new ResizeObserver(() => { if (hasPage() && view.fitted) fitView(); }).observe(desk);

// ------------------------------------------------------------------ pointers

const pointers = new Map();
let gesture = null;   // 'paint' | 'pan' | 'pinch'
let pinch = null;
let spaceDown = false;

function cancelGesture() {
  cancelStroke();
  gesture = null;
  desk.classList.remove('panning');
}

desk.addEventListener('pointerdown', (e) => {
  if (!hasPage() || e.target.closest('button') || !$('busy').hidden) return;
  // Third fingers and extra mouse buttons don't start anything new.
  if (pointers.size >= 2 || (pointers.size === 1 && e.pointerType === 'mouse')) return;
  e.preventDefault();
  document.activeElement?.blur();
  desk.setPointerCapture(e.pointerId);
  pointers.set(e.pointerId, onDesk(e));

  if (pointers.size === 2) {
    cancelGesture();
    gesture = 'pinch';
    pinch = measurePinch();
  } else if (e.button === 1 || spaceDown) {
    gesture = 'pan';
    desk.classList.add('panning');
  } else if (e.button === 0) {
    gesture = 'paint';
    if (tool !== 'fill') beginStroke(onPage(e));
  }
});

desk.addEventListener('pointermove', (e) => {
  moveCursor(e);
  const previous = pointers.get(e.pointerId);
  if (!previous) return;
  const current = onDesk(e);
  pointers.set(e.pointerId, current);

  if (gesture === 'pan') {
    moveView(view.scale, view.x + current.x - previous.x, view.y + current.y - previous.y);
  } else if (gesture === 'pinch') {
    const now = measurePinch();
    moveView(view.scale, view.x + now.x - pinch.x, view.y + now.y - pinch.y);
    zoomAt(now.spread / pinch.spread, now.x, now.y);
    pinch = now;
  } else if (stroke) {
    const events = e.getCoalescedEvents?.() ?? [];
    for (const point of events.length ? events : [e]) extendStroke(onPage(point));
  }
});

desk.addEventListener('pointerup', (e) => endPointer(e, true));
desk.addEventListener('pointercancel', (e) => endPointer(e, false));
desk.addEventListener('pointerleave', () => { $('cursor').hidden = true; });

function endPointer(e, completed) {
  if (!pointers.delete(e.pointerId)) return;
  if (gesture === 'paint' && completed) {
    if (stroke) finishStroke();
    // Filling on release means a two-finger zoom never fills by accident.
    else if (tool === 'fill') {
      const p = onPage(e);
      fillAt(p.x, p.y);
    }
  }
  // After a pinch, the finger still down must lift before painting again.
  cancelGesture();
}

function measurePinch() {
  const [a, b] = [...pointers.values()];
  return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2, spread: Math.max(10, Math.hypot(a.x - b.x, a.y - b.y)) };
}

function moveCursor(e) {
  const ring = $('cursor');
  ring.hidden = !hasPage() || tool === 'fill' || e.pointerType === 'touch'
    || gesture === 'pan' || spaceDown || Boolean(e.target.closest('button'));
  if (ring.hidden) return;
  const size = Math.max(4, Number($('size').value) * view.scale), p = onDesk(e);
  ring.style.width = ring.style.height = `${size}px`;
  ring.style.transform = `translate(${p.x - size / 2}px, ${p.y - size / 2}px)`;
}

desk.addEventListener('wheel', (e) => {
  if (!hasPage()) return;
  e.preventDefault();
  const p = onDesk(e);
  const pixels = Math.max(-200, Math.min(200, e.deltaMode === 1 ? e.deltaY * 16 : e.deltaY));
  // Trackpad pinches arrive as small ctrl+wheel steps.
  zoomAt(Math.exp(-pixels * (e.ctrlKey ? 0.01 : 0.002)), p.x, p.y);
}, { passive: false });

const zoomCenter = (factor) => zoomAt(factor, desk.clientWidth / 2, desk.clientHeight / 2);
$('zoomIn').onclick = () => zoomCenter(1.4);
$('zoomOut').onclick = () => zoomCenter(1 / 1.4);
$('zoomFit').onclick = fitView;

// ------------------------------------------------------------ tools and color

function setTool(name) {
  cancelGesture();
  tool = name;
  page.dataset.tool = name;
  document.querySelector(`[name=tool][value=${name}]`).checked = true;
  for (const row of document.querySelectorAll('[data-for]'))
    row.hidden = !row.dataset.for.split(' ').includes(name);
  $('cursor').hidden = true;
}
for (const radio of document.querySelectorAll('[name=tool]'))
  radio.onchange = () => setTool(radio.value);

function setColor(value) {
  color = value;
  $('custom').value = value;
  for (const pencil of $('pencils').children)
    pencil.setAttribute('aria-pressed', pencil.dataset.color === value);
  if (tool === 'eraser') setTool('brush');
}
for (const [name, value] of PALETTE) {
  const pencil = document.createElement('button');
  pencil.type = 'button';
  pencil.className = 'pencil';
  pencil.title = name;
  pencil.setAttribute('aria-label', name);
  pencil.dataset.color = value;
  pencil.style.setProperty('--c', value);
  pencil.onclick = () => setColor(value);
  $('pencils').append(pencil);
}
$('custom').oninput = (e) => setColor(e.target.value);

// ------------------------------------------------------------------- sliders

const formats = {
  size: (v) => `${v} px`,
  opacity: (v) => `${v}%`,
  gap: (v) => (v === '0' ? 'Off' : `${v * 2} px`),
  detail: (v) => `${v}%`,
  thickness: (v) => v,
};
const showValue = (id) => { $(`${id}Out`).value = formats[id]($(id).value); };
for (const id in formats) {
  showValue(id);
  $(id).addEventListener('input', () => showValue(id));
}

let redrawTimer = 0;
function redrawSoon() {
  clearTimeout(redrawTimer);
  redrawTimer = setTimeout(requestOutlines, 350);
}

// A preset is just a pair of slider positions, so it stays selected only while they match.
const presets = [...document.querySelectorAll('[name=preset]')];
for (const id of ['detail', 'thickness'])
  $(id).addEventListener('change', () => {
    for (const preset of presets)
      preset.checked = preset.dataset.detail === $('detail').value && preset.dataset.thickness === $('thickness').value;
    redrawSoon();
  });
for (const preset of presets)
  preset.onchange = () => {
    $('detail').value = preset.dataset.detail;
    $('thickness').value = preset.dataset.thickness;
    showValue('detail');
    showValue('thickness');
    redrawSoon();
  };

// ---------------------------------------------------------- export and print

function renderSheet() {
  const sheet = copyCanvas(linesCanvas);
  const ctx = sheet.getContext('2d');
  ctx.globalCompositeOperation = 'destination-over';
  if (!$('blank').checked) ctx.drawImage(paintCanvas, 0, 0);
  ctx.fillStyle = '#fff';
  ctx.fillRect(0, 0, sheet.width, sheet.height);
  return new Promise((resolve) => sheet.toBlob(resolve, 'image/png'));
}

$('download').onclick = async () => {
  const url = URL.createObjectURL(await renderSheet());
  const link = document.createElement('a');
  link.href = url;
  link.download = $('blank').checked ? 'coloring-page-outlines.png' : 'coloring-page.png';
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 30_000);
};

$('print').onclick = async () => {
  const sheet = $('printSheet');
  const previous = sheet.src;
  sheet.src = URL.createObjectURL(await renderSheet());
  sheet.classList.toggle('wide', linesCanvas.width > linesCanvas.height);
  await sheet.decode();
  if (previous) URL.revokeObjectURL(previous);
  window.print();
};

// --------------------------------------------------------- buttons, keys, drop

function confirmNewPage() {
  const dialog = $('confirm');
  if (dialog.open) return Promise.resolve(false);
  dialog.returnValue = 'cancel';
  dialog.showModal();
  return new Promise((resolve) =>
    dialog.addEventListener('close', () => resolve(dialog.returnValue === 'ok'), { once: true }));
}

$('open').onclick = $('choose').onclick = () => $('file').click();
$('file').onchange = (e) => {
  const [file] = e.target.files;
  e.target.value = '';   // so picking the same photo again still fires
  choosePhoto(file);
};
$('undo').onclick = () => { cancelGesture(); history.undo(); };
$('redo').onclick = () => { cancelGesture(); history.redo(); };
$('clear').onclick = () => { cancelGesture(); clearPaint(); };

addEventListener('keydown', (e) => {
  if (!hasPage() || $('confirm').open) return;
  const key = e.key.toLowerCase();
  if (e.ctrlKey || e.metaKey) {
    if (key === 'z') { e.preventDefault(); $(e.shiftKey ? 'redo' : 'undo').click(); }
    else if (key === 'y') { e.preventDefault(); $('redo').click(); }
    return;
  }
  if (e.altKey) return;
  if (key === ' ' && !e.target.closest('button, input, summary')) { e.preventDefault(); spaceDown = true; }
  else if (key === 'b') setTool('brush');
  else if (key === 'f') setTool('fill');
  else if (key === 'e') setTool('eraser');
  else if (key === '0') fitView();
  else if (key === '[' || key === ']') {
    $('size').value = Number($('size').value) + (key === '[' ? -4 : 4);
    showValue('size');
  }
});
addEventListener('keyup', (e) => { if (e.key === ' ') spaceDown = false; });
addEventListener('blur', () => { spaceDown = false; });

let dragDepth = 0;
const carriesFile = (e) => e.dataTransfer?.types.includes('Files');
addEventListener('dragenter', (e) => { if (carriesFile(e)) { dragDepth++; $('drop').hidden = false; } });
addEventListener('dragleave', (e) => {
  if (carriesFile(e) && --dragDepth <= 0) { dragDepth = 0; $('drop').hidden = true; }
});
addEventListener('dragover', (e) => { if (carriesFile(e)) e.preventDefault(); });
addEventListener('drop', (e) => {
  if (!carriesFile(e)) return;
  e.preventDefault();
  dragDepth = 0;
  $('drop').hidden = true;
  choosePhoto(e.dataTransfer.files[0]);
});

addEventListener('beforeunload', (e) => { if (history.hasPaint()) e.preventDefault(); });

// On small screens the outline settings start folded to leave room for the page.
if (matchMedia('(max-width: 820px)').matches) $('outlineSettings').open = false;

setTool('fill');
setColor(color);
