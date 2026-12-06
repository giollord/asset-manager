// Hover turntable of a model card in the grid (spec "Inline audio and model inspection", design D10). The card gets the
// primary view's ring once, primary view first; from then on the pointer drives it here, with no .NET round trip:
// - over the preview, the pointer's x picks the azimuth (left edge to right edge = one full turn)
// - on the card but off the preview (e.g. the name line), the ring cycles on its own
// - leaving the card shows the primary view (the card's thumbnail) again
// A spin (the Space key on the focused card) cycles the ring whatever the pointer does, until it is turned off.

const cards = new WeakMap();

function image(s) {
    return s.preview.querySelector('img');
}

function show(s, index) {
    const n = s.views.length;
    s.index = ((index % n) + n) % n;
    const img = image(s);
    if (img) {
        img.src = s.views[s.index];
        img.dataset.view = String(s.index);
    }
}

function startCycling(s) {
    if (s.timer) return;
    s.timer = setInterval(() => show(s, s.index + 1), s.interval);
}

function stopCycling(s) {
    if (s.timer) clearInterval(s.timer);
    s.timer = null;
}

function restore(s) {
    stopCycling(s);
    s.index = 0;
    const img = image(s);
    if (img && s.original) {
        img.src = s.original;
        delete img.dataset.view;
    }
}

/** Index of the azimuth under clientX: the preview's width covers the ring once. */
export function azimuthAt(rect, clientX, count) {
    const f = rect.width > 0 ? (clientX - rect.left) / rect.width : 0;
    return Math.min(count - 1, Math.max(0, Math.floor(f * count)));
}

/**
 * Takes over the card's hover. `views` are data URLs of the ring, primary first. Called on the first pointer entry, so it
 * starts in the state the pointer is in now.
 */
export function attach(card, preview, views, interval) {
    detach(card);
    if (!card || !preview || !views || views.length < 2) return;
    const s = { card, preview, views, interval, index: 0, timer: null, spin: false, original: image({ preview })?.getAttribute('src') };
    // Decoded up front, so moving across the image shows no loading gaps.
    s.preload = views.map(url => { const i = new Image(); i.src = url; return i; });
    s.onMove = e => {
        if (s.spin) return;
        stopCycling(s);
        show(s, azimuthAt(preview.getBoundingClientRect(), e.clientX, views.length));
    };
    s.onPreviewLeave = e => {
        if (!s.spin && card.contains(e.relatedTarget)) startCycling(s);
    };
    s.onCardEnter = () => {
        if (!s.spin && !preview.matches(':hover')) startCycling(s);
    };
    s.onCardLeave = () => {
        if (!s.spin) restore(s);
    };
    preview.addEventListener('pointermove', s.onMove);
    preview.addEventListener('pointerleave', s.onPreviewLeave);
    card.addEventListener('pointerenter', s.onCardEnter);
    card.addEventListener('pointerleave', s.onCardLeave);
    cards.set(card, s);
    if (card.matches(':hover') && !preview.matches(':hover')) startCycling(s);
}

/** Space-key spin: cycles the ring regardless of the pointer; turned off, the card shows its primary view again. */
export function spin(card, on) {
    const s = card && cards.get(card);
    if (!s) return;
    s.spin = on;
    if (on) startCycling(s);
    else if (!card.matches(':hover')) restore(s);
    else stopCycling(s);
}

export function detach(card) {
    const s = card && cards.get(card);
    if (!s) return;
    restore(s);
    s.preview.removeEventListener('pointermove', s.onMove);
    s.preview.removeEventListener('pointerleave', s.onPreviewLeave);
    s.card.removeEventListener('pointerenter', s.onCardEnter);
    s.card.removeEventListener('pointerleave', s.onCardLeave);
    cards.delete(card);
}
