// The Android HDR shader, taken from the Java source, on a real GL ES context (WebGL 1): HLG and PQ against
// tools/hdr-reference.csv, neutral grays, gradients and the scene meter.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {chromium} = require('playwright');

const tools = path.join(__dirname, '..');
const java = name => fs.readFileSync(path.join(tools, '../android/app/src/main/java/com/knikt/apltv', name + '.java'), 'utf8');
const block = (source, name) => source.match(new RegExp(name + ' = """\\n([\\s\\S]*?)"""'))[1];
const close = (a, b, by, label) => assert.ok(Math.abs(a - b) <= by, `${label}: ${a} instead of ${b}`);

(async () => {
    const browser = await chromium.launch({channel: process.env.QA_BROWSER || undefined});
    try {
        const page = await browser.newPage();
        await page.evaluate(({vertex, fragment, meterFragment}) => {
            const gl = document.createElement('canvas').getContext('webgl', {antialias: false, premultipliedAlpha: false});
            if (!gl.getExtension('OES_texture_float')) throw new Error('no float textures');
            gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
            gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
            function program(source) {
                const p = gl.createProgram();
                for (const [type, text] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, source]]) {
                    const s = gl.createShader(type);
                    gl.shaderSource(s, text); gl.compileShader(s);
                    if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s));
                    gl.attachShader(p, s);
                }
                gl.linkProgram(p);
                if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(p));
                return p;
            }
            const programs = {standard: program(fragment), cinema: program('#define CINEMA_PLUS 1\n' + fragment), meter: program(meterFragment)};
            function texture(w, h, data, type) {
                const t = gl.createTexture();
                gl.bindTexture(gl.TEXTURE_2D, t);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, w, h, 0, gl.RGBA, type, data);
                for (const k of [gl.TEXTURE_MIN_FILTER, gl.TEXTURE_MAG_FILTER]) gl.texParameteri(gl.TEXTURE_2D, k, gl.NEAREST);
                for (const k of [gl.TEXTURE_WRAP_S, gl.TEXTURE_WRAP_T]) gl.texParameteri(gl.TEXTURE_2D, k, gl.CLAMP_TO_EDGE);
                return t;
            }
            window.draw = (name, w, h, pixels, frame, ints, floats, out) => {
                const p = programs[name], [ow, oh] = out || [w, h];
                const source = texture(w, h, new Float32Array(pixels), gl.FLOAT);
                const other = texture(1, 1, new Uint8Array([128, 0, 0, 255]), gl.UNSIGNED_BYTE);
                const fb = gl.createFramebuffer(), target = texture(ow, oh, null, gl.UNSIGNED_BYTE);
                gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
                gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, target, 0);
                gl.viewport(0, 0, ow, oh);
                gl.useProgram(p);
                const at = gl.getAttribLocation(p, 'aPosition');
                gl.enableVertexAttribArray(at); gl.vertexAttribPointer(at, 2, gl.FLOAT, false, 0, 0);
                gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, source);
                gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, other);
                gl.uniform1i(gl.getUniformLocation(p, frame), 0);
                for (const n of ['uScene', 'uHistory']) gl.uniform1i(gl.getUniformLocation(p, n), 1);
                for (const [n, v] of Object.entries(ints)) gl.uniform1i(gl.getUniformLocation(p, n), v);
                for (const [n, v] of Object.entries(floats)) gl.uniform1f(gl.getUniformLocation(p, n), v);
                gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
                const px = new Uint8Array(ow * oh * 4);
                gl.readPixels(0, 0, ow, oh, gl.RGBA, gl.UNSIGNED_BYTE, px);
                if (gl.getError()) throw new Error('GL error');
                return Array.from(px);
            };
        }, {vertex: block(java('RgbToneMap'), 'VERTEX'), fragment: block(java('RgbToneMap'), 'FRAGMENT'), meterFragment: block(java('SceneMeter'), 'FRAGMENT')});

        const rgba = list => list.flatMap(c => [...c, 1]);
        const convert = (kind, colors, signal, white, peak, mode = 0, set = {}) => page.evaluate(a => draw(...a), [kind, colors.length, 1, rgba(colors), 'uPicture',
            {uHlg: signal === 'hlg' ? 1 : 0, uMode: mode, uIsSdrSource: 0, uTier: 0, uSplit: 0, uBypass: 0, uCrossDetail: 0},
            {uPeak: peak, uWhite: white, uAdaptive: 0, uShadows: 0, uMid: 0, uGamma: 1, uDitherSteps: 0, ...set}]);

        const rows = fs.readFileSync(path.join(tools, 'hdr-reference.csv'), 'utf8').trim().split('\n').slice(1).map(l => l.split(','));
        const groups = new Map();
        for (const r of rows) {
            const key = [r[0], r[5], r[6]].join();
            groups.set(key, [...(groups.get(key) || []), r]);
        }
        for (const list of groups.values()) for (const kind of ['standard', 'cinema']) {
            const [signal, , , , , white, peak] = list[0];
            const out = await convert(kind, list.map(r => r.slice(2, 5).map(v => v / 255)), signal, +white, +peak);
            list.forEach((r, i) => r.slice(7).forEach((v, c) => close(out[i * 4 + c] / 255, +v, .006, `${kind} ${signal} ${r[1]} white ${white} peak ${peak}`)));
        }

        // Every 10-bit gray: neutral, rising without a step at the HLG breakpoint, black at 0, white only at the peak.
        const grays = Array.from({length: 1024}, (_, i) => [i / 1023, i / 1023, i / 1023]);
        for (const [signal, peak] of [['hlg', 1000], ['pq', 1000], ['pq', 4000], ['pq', 10000]]) for (const mode of [0, 1, 2, 4]) {
            const out = await convert('standard', grays, signal, .75, peak, mode), label = `${signal} ${peak} mode ${mode}`;
            assert.deepEqual([out[0], out[1023 * 4]], [0, 255], label + ': black and white');
            for (let i = 0; i < 1024; i++) {
                const [r, g, b] = out.slice(i * 4);
                assert.ok(Math.max(r, g, b) - Math.min(r, g, b) <= 1, label + ': gray stays gray at ' + i);
                if (i) assert.ok(r >= out[i * 4 - 4] && r - out[i * 4 - 4] <= 3, label + ': smooth at ' + i);
            }
        }
        // The old curve is the one for 10,000 cd/m2, with every trim in use too.
        const trims = {uShadows: 1.7, uMid: .4, uGamma: 20 / 22};
        const pq = await convert('standard', grays, 'pq', .75, 10000, 0, trims), hlg = await convert('standard', grays, 'hlg', .75, 1000, 0, trims);
        for (const out of [pq, hlg]) for (let i = 1; i < 1024; i++) assert.ok(out[i * 4] >= out[i * 4 - 4], 'trims keep order at ' + i);

        // The scene meter sees the same brightness in HLG as in PQ for the same light.
        const A = .17883277, B = 1 - 4 * A, C = .5 - A * Math.log(4 * A);
        const hlgOf = nits => { const e = (nits / 1000) ** (1 / 1.2); return e <= 1 / 12 ? Math.sqrt(3 * e) : A * Math.log(12 * e - B) + C; };
        const pqOf = nits => { const p = (nits / 10000) ** (2610 / 16384); return ((3424 / 4096 + 2413 / 128 * p) / (1 + 2392 / 128 * p)) ** (2523 / 32); };
        const measure = async (signal, scene) => (await page.evaluate(a => draw(...a), ['meter', 16, 8, rgba(scene.map(v => [v, v, v])), 'uFrame',
            {uHlg: signal === 'hlg' ? 1 : 0}, {uBlend: 1}, [1, 1]]))[0] / 255;
        const scenes = {dark: i => .05 + i % 16 * .4, room: i => 5 + i % 16 * 4, day: i => 100 + i % 16 * 20, snow: i => 500 + i % 8 * 40, black: () => 0};
        const levels = {};
        for (const [name, light] of Object.entries(scenes)) {
            const nits = Array.from({length: 128}, (_, i) => light(i));
            levels[name] = await measure('pq', nits.map(pqOf));
            close(await measure('hlg', nits.map(hlgOf)), levels[name], .012, 'scene ' + name);
        }
        assert.ok(levels.dark < levels.room && levels.room < levels.day && levels.day <= levels.snow, 'scenes differ ' + JSON.stringify(levels));
        console.log('PASS Android HDR shader: ' + rows.length + ' colors in two programs, 16 gradients and the scene meter');
    } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
