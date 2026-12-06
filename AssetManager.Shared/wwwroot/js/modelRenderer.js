// Off-screen model renderer (design D6). Runs in the app's WebView; .NET streams a GLB plus textures in and gets
// transparent WebP renders back. The same loading code powers the interactive viewer.
import * as THREE from '../lib/three/three.module.js';
import { GLTFLoader } from '../lib/three/addons/GLTFLoader.js';
import { OrbitControls } from '../lib/three/addons/OrbitControls.js';

const EMPTY_PNG = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==';
const NEUTRAL = 0xb4b4b4;
const deg = d => d * Math.PI / 180;

let shared = null;

function sharedRenderer(width, height) {
    if (!shared) {
        const canvas = document.createElement('canvas');
        const renderer = new THREE.WebGLRenderer({ canvas, alpha: true, antialias: true, preserveDrawingBuffer: true });
        renderer.setClearColor(0x000000, 0);
        renderer.setPixelRatio(1);
        renderer.outputColorSpace = THREE.SRGBColorSpace;
        shared = { canvas, renderer };
    }
    shared.renderer.setSize(width, height, false);
    return shared;
}

async function readStream(ref) {
    return ref ? await ref.arrayBuffer() : null;
}

/** A texture from streamed image bytes, set up like the GLB's own (glTF UVs, sRGB colour unless a normal map). */
async function streamTexture(stream, mime, slot) {
    const bytes = await readStream(stream);
    const bitmap = await createImageBitmap(new Blob([bytes], { type: mime }), { imageOrientation: 'from-image', premultiplyAlpha: 'none', colorSpaceConversion: 'none' });
    const tex = new THREE.Texture(bitmap);
    tex.flipY = false; // glTF UV convention
    tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
    tex.colorSpace = slot === 'normalMap' ? THREE.NoColorSpace : THREE.SRGBColorSpace;
    tex.needsUpdate = true;
    return tex;
}

/** Loads the GLB and applies the streamed textures by material name; materials with missing textures turn neutral. */
async function loadModel(glbRef, textures, neutralMaterials) {
    const buffer = await readStream(glbRef);
    const manager = new THREE.LoadingManager();
    // External image URIs in the GLB point at files the browser cannot reach; textures come from .NET instead.
    manager.setURLModifier(url => (url.startsWith('data:') || url.startsWith('blob:')) ? url : EMPTY_PNG);
    const gltf = await new GLTFLoader(manager).parseAsync(buffer, '');
    const model = gltf.scene;
    model.animations = gltf.animations ?? [];

    const byKey = new Map();
    for (const t of textures ?? []) byKey.set(`${t.material}|${t.slot}`, await streamTexture(t.stream, t.mime, t.slot));
    const neutral = new Set(neutralMaterials ?? []);

    model.traverse(o => {
        if (!o.isMesh) return;
        const mats = Array.isArray(o.material) ? o.material : [o.material];
        for (const m of mats) {
            if (!m) continue;
            // The file's own colour, before a texture or the neutral grey replaces it (the viewer's "Colours" mode).
            if (m.color && !m.userData.baseColor) m.userData.baseColor = m.color.clone();
            const map = byKey.get(`${m.name}|map`);
            if (map) { m.map = map; if (m.color) m.color.set(0xffffff); }
            else if (neutral.has(m.name)) { m.map = null; if (m.color) m.color.set(NEUTRAL); }
            const normal = byKey.get(`${m.name}|normalMap`);
            if (normal) m.normalMap = normal;
            const emissive = byKey.get(`${m.name}|emissiveMap`);
            if (emissive) { m.emissiveMap = emissive; if (m.emissive) m.emissive.set(0xffffff); }
            // The side comes from the file (glTF doubleSided): single-sided faces do not show their back (design D8).
            m.needsUpdate = true;
        }
        if (o.isSkinnedMesh) o.frustumCulled = false; // its bounding sphere is the rest pose, not the animated one
    });
    return model;
}

/**
 * A clip without a mesh (skeleton only) is drawn as a stick figure: a thin cylinder per bone, re-posed by update().
 * Returns null when the model has a mesh.
 */
function addSticks(model) {
    let hasMesh = false;
    model.traverse(o => { if (o.isMesh) hasMesh = true; });
    if (hasMesh) return null;
    const pairs = [];
    model.traverse(o => { if (o !== model && o.parent && o.parent !== model && o.parent.parent !== model) pairs.push([o.parent, o]); });
    if (pairs.length === 0) return null;

    model.updateMatrixWorld(true);
    const inv = new THREE.Matrix4().copy(model.matrixWorld).invert();
    const extent = new THREE.Box3();
    const p = new THREE.Vector3();
    model.traverse(o => { if (o !== model) extent.expandByPoint(p.setFromMatrixPosition(o.matrixWorld).applyMatrix4(inv)); });
    const radius = Math.max(extent.getSize(new THREE.Vector3()).length(), 1e-3) * 0.012;

    const geometry = new THREE.CylinderGeometry(1, 1, 1, 8);
    geometry.translate(0, 0.5, 0);
    const material = new THREE.MeshStandardMaterial({ color: 0x4fc3f7, roughness: 0.6 });
    const group = new THREE.Group();
    model.add(group);
    const sticks = pairs.map(([a, b]) => {
        const mesh = new THREE.Mesh(geometry, material);
        group.add(mesh);
        return { a, b, mesh };
    });
    const up = new THREE.Vector3(0, 1, 0), pa = new THREE.Vector3(), pb = new THREE.Vector3(), dir = new THREE.Vector3();
    const update = () => {
        inv.copy(model.matrixWorld).invert();
        for (const s of sticks) {
            pa.setFromMatrixPosition(s.a.matrixWorld).applyMatrix4(inv);
            pb.setFromMatrixPosition(s.b.matrixWorld).applyMatrix4(inv);
            dir.subVectors(pb, pa);
            const length = dir.length();
            s.mesh.visible = length > 1e-6;
            if (!s.mesh.visible) continue;
            s.mesh.position.copy(pa);
            s.mesh.quaternion.setFromUnitVectors(up, dir.divideScalar(length));
            s.mesh.scale.set(radius, length, radius);
        }
        group.updateMatrixWorld(true);
    };
    update();
    return { update };
}

/**
 * Wraps the model: the orientation correction is a root rotation (X, then Y, then Z, in degrees), and the model is
 * centered on its bounding sphere so the framing never depends on its scale.
 */
function stage(model, orientation, measure) {
    const oriented = new THREE.Group();
    oriented.add(model);
    oriented.rotation.set(deg(orientation?.rotX ?? 0), deg(orientation?.rotY ?? 0), deg(orientation?.rotZ ?? 0), 'ZYX');
    const centered = new THREE.Group();
    centered.add(oriented);
    centered.updateMatrixWorld(true);
    const box = measure ? measure(centered) : new THREE.Box3().setFromObject(centered, true);
    if (box.isEmpty()) throw new Error('The model has no visible geometry.');
    const sphere = box.getBoundingSphere(new THREE.Sphere());
    centered.position.copy(sphere.center).negate();
    centered.updateMatrixWorld(true);

    const scene = new THREE.Scene();
    scene.add(centered);
    scene.add(new THREE.HemisphereLight(0xffffff, 0x404040, 1.6));
    scene.add(new THREE.AmbientLight(0xffffff, 0.35));
    const camera = new THREE.PerspectiveCamera(30, 1, sphere.radius / 100, sphere.radius * 100);
    const key = new THREE.DirectionalLight(0xffffff, 1.6);
    key.position.set(1, 1.5, 2);
    camera.add(key);
    scene.add(camera);
    return { scene, camera, radius: sphere.radius };
}

function place(camera, radius, elevation, azimuth, aspect = 1) {
    const fov = deg(camera.fov);
    const distance = radius / Math.sin(Math.min(fov, fov * aspect) / 2) * 1.04;
    const e = deg(elevation), a = deg(azimuth);
    camera.aspect = aspect;
    camera.position.set(distance * Math.cos(e) * Math.sin(a), distance * Math.sin(e), distance * Math.cos(e) * Math.cos(a));
    camera.lookAt(0, 0, 0);
    camera.updateProjectionMatrix();
}

function toBlob(canvas, quality) {
    return new Promise((resolve, reject) => canvas.toBlob(b => b ? resolve(b) : reject(new Error('Encoding failed.')), 'image/webp', quality / 100));
}

function dispose(object) {
    object.traverse(o => {
        o.geometry?.dispose?.();
        const mats = Array.isArray(o.material) ? o.material : o.material ? [o.material] : [];
        for (const m of mats) {
            for (const v of Object.values(m)) if (v?.isTexture) v.dispose();
            m.dispose();
        }
    });
}

function concat(parts) {
    const total = parts.reduce((n, p) => n + p.length, 0);
    const out = new Uint8Array(total);
    let at = 0;
    for (const p of parts) { out.set(p, at); at += p.length; }
    return out;
}

/** Renders rings × azimuths views. Returns { lengths, width, height, data } with all WebP files concatenated. */
export async function renderViews(glbRef, textures, request) {
    const model = await loadModel(glbRef, textures, request.neutralMaterials);
    const { scene, camera, radius } = stage(model, request.orientation);
    const { canvas, renderer } = sharedRenderer(request.size, request.size);
    const parts = [];
    try {
        for (const elevation of request.elevations) {
            for (let i = 0; i < request.azimuths; i++) {
                place(camera, radius, elevation, i * 360 / request.azimuths);
                renderer.render(scene, camera);
                const blob = await toBlob(canvas, request.quality);
                parts.push(new Uint8Array(await blob.arrayBuffer()));
            }
        }
    } finally {
        dispose(scene);
    }
    return { lengths: parts.map(p => p.length), width: request.size, height: request.size, data: DotNet.createJSStreamReference(concat(parts)) };
}

/**
 * Plays the first clip and renders it from one three-quarter view at request.fps for at most request.maxSeconds.
 * The framing covers the whole motion (bounds over sampled poses). Returns the frames like renderViews.
 */
export async function renderAnimation(glbRef, textures, request) {
    const model = await loadModel(glbRef, textures, request.neutralMaterials);
    const clip = model.animations[0];
    if (!clip) throw new Error('The file has no animation clip.');
    const sticks = addSticks(model);
    const mixer = new THREE.AnimationMixer(model);
    mixer.clipAction(clip).play();
    const duration = Math.min(clip.duration, request.maxSeconds);
    const count = Math.max(1, Math.round(duration * request.fps));
    const times = Array.from({ length: count }, (_, i) => i / request.fps);
    let root = model;
    const pose = t => {
        mixer.setTime(t);
        root.updateMatrixWorld(true);
        sticks?.update();
    };
    const every = Math.max(1, Math.ceil(count / 8));
    const { scene, camera, radius } = stage(model, request.orientation, centered => {
        root = centered;
        const box = new THREE.Box3();
        times.forEach((t, i) => {
            if (i % every !== 0 && i !== count - 1) return;
            pose(t);
            box.union(new THREE.Box3().setFromObject(centered, true));
        });
        return box;
    });
    const { canvas, renderer } = sharedRenderer(request.size, request.size);
    place(camera, radius, 15, 30);
    const parts = [];
    try {
        for (const t of times) {
            pose(t);
            renderer.render(scene, camera);
            const blob = await toBlob(canvas, request.quality);
            parts.push(new Uint8Array(await blob.arrayBuffer()));
        }
    } finally {
        mixer.stopAllAction();
        dispose(scene);
    }
    return { lengths: parts.map(p => p.length), width: request.size, height: request.size, data: DotNet.createJSStreamReference(concat(parts)) };
}

/** Up-axis candidates 1–6, in the same order as OrientationProbe.Candidates in .NET. */
const CANDIDATES = [
    { label: '1', rotX: 0, rotY: 0, rotZ: 0 },    // +Y up
    { label: '2', rotX: 180, rotY: 0, rotZ: 0 },  // -Y up
    { label: '3', rotX: 270, rotY: 0, rotZ: 0 },  // +Z up
    { label: '4', rotX: 90, rotY: 0, rotZ: 0 },   // -Z up
    { label: '5', rotX: 0, rotY: 0, rotZ: 90 },   // +X up
    { label: '6', rotX: 0, rotY: 0, rotZ: 270 },  // -X up
];

/** A 3×2 contact sheet of the six candidate up-axes from the same three-quarter view, labeled 1–6. */
export async function renderProbe(glbRef, textures, request) {
    const tile = request.tileSize;
    const sheet = document.createElement('canvas');
    sheet.width = tile * 3;
    sheet.height = tile * 2;
    const ctx = sheet.getContext('2d');
    const model = await loadModel(glbRef, textures, request.neutralMaterials);
    const { canvas, renderer } = sharedRenderer(tile, tile);
    try {
        for (let i = 0; i < CANDIDATES.length; i++) {
            const c = CANDIDATES[i];
            const { scene, camera, radius } = stage(model, c);
            place(camera, radius, 20, 45);
            renderer.render(scene, camera);
            const x = (i % 3) * tile, y = Math.floor(i / 3) * tile;
            ctx.drawImage(canvas, x, y);
            ctx.font = `bold ${Math.round(tile / 7)}px sans-serif`;
            ctx.textBaseline = 'top';
            ctx.lineWidth = Math.max(2, tile / 64);
            ctx.strokeStyle = 'white';
            ctx.fillStyle = '#d32f2f';
            ctx.strokeText(c.label, x + tile / 24, y + tile / 24);
            ctx.fillText(c.label, x + tile / 24, y + tile / 24);
        }
    } finally {
        dispose(model);
    }
    const blob = await toBlob(sheet, request.quality);
    const bytes = new Uint8Array(await blob.arrayBuffer());
    return { lengths: [bytes.length], width: sheet.width, height: sheet.height, data: DotNet.createJSStreamReference(bytes) };
}

/** Interactive viewer for the asset details ("open original" preview). Returns a handle with dispose(). */
// --- Viewer view modes (spec model-viewer "Geometry/Colour/Face side view mode", design D11) ---

const GRAY = new THREE.MeshStandardMaterial({ color: 0x9e9e9e, roughness: 0.85, metalness: 0 });

/** Back faces as an 8 px magenta/black checker in screen space, so flipped faces stand out from any angle. */
function checkerMaterial() {
    const m = new THREE.MeshBasicMaterial({ side: THREE.BackSide });
    m.onBeforeCompile = shader => {
        shader.fragmentShader = shader.fragmentShader.replace('#include <dithering_fragment>', `#include <dithering_fragment>
            float checker = mod(floor(gl_FragCoord.x / 8.0) + floor(gl_FragCoord.y / 8.0), 2.0);
            gl_FragColor = vec4(mix(vec3(1.0, 0.0, 1.0), vec3(0.0), checker), 1.0);`);
    };
    m.customProgramCacheKey = () => 'back-checker';
    return m;
}

/** The theme's text colour: it contrasts with the viewer's background in the light and the dark theme. */
function wireColor(container) {
    const css = getComputedStyle(container).getPropertyValue('--mud-palette-text-primary').trim();
    const color = new THREE.Color(0x202020);
    const rgb = css.match(/rgba?\(([^)]+)\)/);
    if (rgb) {
        const [r, g, b] = rgb[1].split(',').map(v => parseFloat(v));
        color.setRGB(r / 255, g / 255, b / 255, THREE.SRGBColorSpace);
    } else if (css) {
        try { color.setStyle(css); } catch { /* keep the default */ }
    }
    return color;
}

/** A mesh drawn with the same geometry (and skeleton) as `mesh`, for an overlay. */
function twin(mesh, material) {
    const copy = mesh.isSkinnedMesh ? new THREE.SkinnedMesh(mesh.geometry, material) : new THREE.Mesh(mesh.geometry, material);
    if (mesh.isSkinnedMesh) copy.bind(mesh.skeleton, mesh.bindMatrix);
    copy.userData.viewOverlay = true;
    copy.frustumCulled = mesh.frustumCulled;
    return copy;
}

/** Replaces each mesh's materials for the mode; the file's materials are kept in userData.base and reused. */
export function applyViewMode(model, mode, lineColor) {
    const geometry = mode?.geometry ?? 'Shaded', color = mode?.color ?? 'Textured', faces = mode?.faces ?? 'Both';
    const meshes = [];
    model.traverse(o => { if (o.isMesh && !o.userData.viewOverlay) meshes.push(o); });
    const clones = new Map();
    const surface = base => {
        if (color === 'Gray') return GRAY;
        const key = base.uuid;
        let m = clones.get(key);
        if (!m) {
            m = base.clone();
            if (color === 'Colors') {
                m.map = null;
                if (m.color && base.userData.baseColor) m.color.copy(base.userData.baseColor);
            }
            clones.set(key, m);
        }
        return m;
    };
    const side = faces === 'Both' ? THREE.DoubleSide : THREE.FrontSide;
    const lines = new THREE.MeshBasicMaterial({ color: lineColor, wireframe: true, polygonOffset: true, polygonOffsetFactor: -1, polygonOffsetUnits: -1 });
    const checker = faces === 'FrontWithBackChecker' && geometry !== 'Wireframe' ? checkerMaterial() : null;
    for (const mesh of meshes) {
        mesh.userData.base ??= mesh.material;
        for (const child of [...mesh.children]) {
            if (!child.userData.viewOverlay) continue;
            mesh.remove(child);
            if (child.material !== lines) child.material.dispose?.();
        }
        const bases = Array.isArray(mesh.userData.base) ? mesh.userData.base : [mesh.userData.base];
        if (geometry === 'Wireframe') {
            mesh.material = Array.isArray(mesh.userData.base) ? bases.map(() => lines) : lines;
            continue;
        }
        const made = bases.map(b => {
            const m = surface(b);
            if (m !== GRAY) { m.side = side; m.needsUpdate = true; }
            return m;
        });
        mesh.material = Array.isArray(mesh.userData.base) ? made : made[0];
        if (color === 'Gray') GRAY.side = side;
        if (geometry === 'ShadedWireframe') mesh.add(twin(mesh, lines));
        if (checker) mesh.add(twin(mesh, checker));
    }
    GRAY.needsUpdate = true;
}

export async function createViewer(container, glbRef, textures, request) {
    const model = await loadModel(glbRef, textures, request.neutralMaterials);
    const sticks = addSticks(model);
    // Clips play in a loop.
    const mixer = model.animations.length > 0 ? new THREE.AnimationMixer(model) : null;
    mixer?.clipAction(model.animations[0]).play();
    const clock = new THREE.Clock();
    const { scene, camera, radius } = stage(model, request.orientation);
    let viewMode = request.viewMode;
    applyViewMode(model, viewMode, wireColor(container));
    const renderer = new THREE.WebGLRenderer({ alpha: true, antialias: true });
    renderer.setClearColor(0x000000, 0);
    renderer.outputColorSpace = THREE.SRGBColorSpace;
    renderer.setPixelRatio(window.devicePixelRatio || 1);
    container.replaceChildren(renderer.domElement);
    const controls = new OrbitControls(camera, renderer.domElement);
    controls.enableDamping = true;
    // The axes indicator turns with the camera (design D11); null when this viewer goes away.
    const announce = q => container.dispatchEvent(new CustomEvent('viewer-camera', { bubbles: true, detail: q }));
    controls.addEventListener('change', () => announce(camera.quaternion.toArray()));
    let frame = 0, disposed = false;
    const resize = () => {
        const w = container.clientWidth || 400, h = container.clientHeight || 400;
        renderer.setSize(w, h, false);
        camera.aspect = w / h;
        camera.updateProjectionMatrix();
    };
    place(camera, radius, 20, 45, (container.clientWidth || 1) / (container.clientHeight || 1));
    resize();
    announce(camera.quaternion.toArray());
    const observer = new ResizeObserver(resize);
    observer.observe(container);
    const loop = () => {
        if (disposed) return;
        controls.update();
        if (mixer) {
            mixer.update(clock.getDelta());
            sticks?.update();
        }
        renderer.render(scene, camera);
        frame = requestAnimationFrame(loop);
    };
    loop();
    return {
        setOrientation(o) {
            const centered = scene.children[0];
            const oriented = centered.children[0];
            oriented.rotation.set(deg(o.rotX ?? 0), deg(o.rotY ?? 0), deg(o.rotZ ?? 0), 'ZYX');
            // Re-center: the rotated model's bounds differ from the authored ones.
            centered.position.set(0, 0, 0);
            centered.updateMatrixWorld(true);
            const sphere = new THREE.Box3().setFromObject(centered, true).getBoundingSphere(new THREE.Sphere());
            centered.position.copy(sphere.center).negate();
            centered.updateMatrixWorld(true);
        },
        /** Spec "View modes": geometry Shaded|ShadedWireframe|Wireframe, color Textured|Colors|Gray, faces Both|Front|FrontWithBackChecker. */
        setViewMode(mode) {
            viewMode = mode;
            applyViewMode(model, mode, wireColor(container));
        },
        /**
         * Shows another base-colour texture (an atlas variant, design D12) on the named materials, or on every textured
         * material when none are named; the current view mode is applied again over the changed materials.
         */
        async setTexture(materials, stream, mime) {
            const tex = await streamTexture(stream, mime, 'map');
            const names = new Set(materials ?? []);
            const replaced = new Set();
            model.traverse(o => {
                if (!o.isMesh) return;
                const base = o.userData.base ?? o.material;
                for (const m of Array.isArray(base) ? base : [base]) {
                    if (!m || (names.size > 0 ? !names.has(m.name) : !m.map)) continue;
                    if (m.map && m.map !== tex) replaced.add(m.map);
                    m.map = tex;
                    if (m.color) m.color.set(0xffffff);
                    m.needsUpdate = true;
                }
            });
            for (const old of replaced) old.dispose();
            applyViewMode(model, viewMode, wireColor(container));
        },
        /** The camera's rotation, for the axes indicator (design D11). */
        cameraQuaternion() {
            return camera.quaternion.toArray();
        },
        onCameraChange(callback) {
            controls.addEventListener('change', () => callback(camera.quaternion.toArray()));
        },
        dispose() {
            announce(null);
            disposed = true;
            cancelAnimationFrame(frame);
            mixer?.stopAllAction();
            observer.disconnect();
            controls.dispose();
            dispose(scene);
            renderer.dispose();
            container.replaceChildren();
        },
    };
}
