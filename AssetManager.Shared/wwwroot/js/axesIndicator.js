// Axes indicator next to the orientation buttons (spec model-viewer "Axes indicator while editing orientation",
// design D11): the model's X, Y and Z axes in red, green and blue, turned by the same rotation as the model, seen from
// the viewpoint of the preview above it: the render shown (azimuth and elevation of the turntable's view) or the live
// viewer's camera while that is shown.
import * as THREE from '../lib/three/three.module.js';

export const COLORS = { x: 0xe53935, y: 0x43a047, z: 0x1e88e5 };
const deg = d => d * Math.PI / 180;

function label(text, color) {
    const c = document.createElement('canvas');
    c.width = c.height = 64;
    const g = c.getContext('2d');
    g.font = 'bold 48px sans-serif';
    g.textAlign = 'center';
    g.textBaseline = 'middle';
    g.fillStyle = '#' + color.toString(16).padStart(6, '0');
    g.fillText(text, 32, 34);
    const sprite = new THREE.Sprite(new THREE.SpriteMaterial({ map: new THREE.CanvasTexture(c), depthTest: false }));
    sprite.scale.setScalar(0.45);
    return sprite;
}

/**
 * @param state { rotation: {rotX, rotY, rotZ}, elevations: number[], elevation, azimuth } — the primary render's viewpoint
 *        until the turntable or the live viewer says otherwise.
 */
export function create(canvas, state) {
    const renderer = new THREE.WebGLRenderer({ canvas, alpha: true, antialias: true });
    renderer.setPixelRatio(window.devicePixelRatio || 1);
    renderer.setSize(canvas.clientWidth || 48, canvas.clientHeight || 48, false);
    renderer.setClearColor(0x000000, 0);
    const scene = new THREE.Scene();
    const camera = new THREE.PerspectiveCamera(30, 1, 0.1, 20);
    const axes = new THREE.Group();
    for (const [name, dir] of [['x', [1, 0, 0]], ['y', [0, 1, 0]], ['z', [0, 0, 1]]]) {
        const v = new THREE.Vector3(...dir);
        axes.add(new THREE.ArrowHelper(v, new THREE.Vector3(), 1, COLORS[name], 0.28, 0.16));
        const l = label(name.toUpperCase(), COLORS[name]);
        l.position.copy(v.multiplyScalar(1.3));
        axes.add(l);
    }
    scene.add(axes);

    let render = { elevation: state.elevation ?? 20, azimuth: state.azimuth ?? 45 };
    let live = null; // the live viewer's camera quaternion
    const draw = () => {
        const r = state.rotation ?? {};
        axes.rotation.set(deg(r.rotX ?? 0), deg(r.rotY ?? 0), deg(r.rotZ ?? 0), 'ZYX'); // as the viewer orients the model
        const distance = 5.2;
        if (live) {
            camera.quaternion.fromArray(live);
            camera.position.set(0, 0, distance).applyQuaternion(camera.quaternion);
        } else {
            const e = deg(render.elevation), a = deg(render.azimuth);
            camera.position.set(distance * Math.cos(e) * Math.sin(a), distance * Math.sin(e), distance * Math.cos(e) * Math.cos(a));
            camera.lookAt(0, 0, 0);
        }
        renderer.render(scene, camera);
        canvas.dataset.view = live ? 'live' : `${render.elevation},${render.azimuth}`;
        canvas.dataset.rotation = `${r.rotX ?? 0},${r.rotY ?? 0},${r.rotZ ?? 0}`;
    };

    // Only events from the same panel (the details drawer) steer this indicator.
    const scope = canvas.closest('.mud-drawer') ?? document;
    const onTurntable = e => {
        const { ring, azimuth, rings, azimuths } = e.detail;
        const elevations = state.elevations ?? [];
        render = {
            elevation: rings === elevations.length ? elevations[ring] : (state.elevation ?? 20),
            azimuth: azimuth * 360 / azimuths,
        };
        draw();
    };
    const onCamera = e => {
        live = e.detail;
        draw();
    };
    scope.addEventListener('turntable-view', onTurntable);
    scope.addEventListener('viewer-camera', onCamera);
    draw();

    return {
        setRotation(rotation) {
            state.rotation = rotation;
            draw();
        },
        dispose() {
            scope.removeEventListener('turntable-view', onTurntable);
            scope.removeEventListener('viewer-camera', onCamera);
            renderer.dispose();
        },
    };
}
