// The Android SDR shaders, taken from the Java source, on a real GL ES context (WebGL 1): identity, curves, colors and
// the scene meter. Numbers come from the shared references in tools/, which Windows must meet too.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {chromium} = require('playwright');

const tools = path.join(__dirname, '..');
const java = name => fs.readFileSync(path.join(tools, '../android/app/src/main/java/com/knikt/apltv', name + '.java'), 'utf8');
const block = (source, name) => source.match(new RegExp(name + ' = """\\n([\\s\\S]*?)"""'))[1];
const csv = name => fs.readFileSync(path.join(tools, name), 'utf8').trim().split('\n').slice(1).map(l => l.split(','));
const tone = java('RgbToneMap'), meter = java('SdrSceneMeter');
const [, RISE, FALL] = meter.match(/RISE = ([\d.]+), FALL = ([\d.]+)/).map(Number);
const close = (a, b, by, label) => assert.ok(Math.abs(a - b) <= by, `${label}: ${a} instead of ${b}`);

(async () => {
    const browser = await chromium.launch({channel: process.env.QA_BROWSER || undefined});
    try {
        const page = await browser.newPage();
        await page.evaluate(({vertex, fragment, meterFragment}) => {
            const gl = document.createElement('canvas').getContext('webgl', {antialias: false, premultipliedAlpha: false});
            const quad = gl.createBuffer();
            gl.bindBuffer(gl.ARRAY_BUFFER, quad);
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
            const programs = {standard: program(fragment), perf: program('#define PERF_709 1\n' + fragment),
                cinema: program('#define CINEMA_PLUS 1\n' + fragment), meter: program(meterFragment)};
            function texture(w, h, pixels, filter) {
                const t = gl.createTexture();
                gl.bindTexture(gl.TEXTURE_2D, t);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, w, h, 0, gl.RGBA, gl.UNSIGNED_BYTE, pixels ? new Uint8Array(pixels) : null);
                for (const k of [gl.TEXTURE_MIN_FILTER, gl.TEXTURE_MAG_FILTER]) gl.texParameteri(gl.TEXTURE_2D, k, filter || gl.LINEAR);
                for (const k of [gl.TEXTURE_WRAP_S, gl.TEXTURE_WRAP_T]) gl.texParameteri(gl.TEXTURE_2D, k, gl.CLAMP_TO_EDGE);
                return t;
            }
            function target(w, h) {
                const tex = texture(w, h), fb = gl.createFramebuffer();
                gl.bindFramebuffer(gl.FRAMEBUFFER, fb);
                gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, tex, 0);
                return {tex, fb, w, h};
            }
            function draw(p, out, textures, uniforms) {
                gl.bindFramebuffer(gl.FRAMEBUFFER, out.fb);
                gl.viewport(0, 0, out.w, out.h);
                gl.useProgram(p);
                const at = gl.getAttribLocation(p, 'aPosition');
                gl.enableVertexAttribArray(at); gl.vertexAttribPointer(at, 2, gl.FLOAT, false, 0, 0);
                Object.entries(textures).forEach(([name, tex], i) => {
                    gl.activeTexture(gl.TEXTURE0 + i); gl.bindTexture(gl.TEXTURE_2D, tex);
                    gl.uniform1i(gl.getUniformLocation(p, name), i);
                });
                for (const [name, v] of Object.entries(uniforms)) {
                    const u = gl.getUniformLocation(p, name);
                    if (Array.isArray(v)) gl['uniform' + v.length + 'fv'](u, v);
                    else if (/^u(Split|Mode|IsSdrSource|Tier|CrossDetail|Bypass)$/.test(name)) gl.uniform1i(u, v);
                    else gl.uniform1f(u, v);
                }
                gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
                const px = new Uint8Array(out.w * out.h * 4);
                gl.readPixels(0, 0, out.w, out.h, gl.RGBA, gl.UNSIGNED_BYTE, px);
                if (gl.getError()) throw new Error('GL error');
                return Array.from(px);
            }
            window.enhance = (w, h, pixels, kind, set) => {
                const level = Math.round((set.level === undefined ? .5 : set.level) * 65535);
                const scene = texture(2, 1, [level >> 8, level & 255, 0, 0, 0, 0, 0, 0]);
                return draw(programs[kind], target(w, h), {uPicture: texture(w, h, pixels), uScene: scene}, {
                    uAdaptive: set.level === undefined ? 0 : 1, uDitherSteps: set.dither || 0, uTexel: [1 / w, 1 / h],
                    uSdrParams: [set.detail || 0, set.contrast || 0, set.vibrance || 0, set.deband || 0],
                    uSdrBrightness: set.brightness || 0, uSplit: 0, uMode: 0, uIsSdrSource: 1, uCrossDetail: 0,
                    uTier: {perf: 1, standard: 2, cinema: 3}[kind], uBypass: set.bypass ? 1 : 0});
            };
            // steps: [pts, rectangles on the 16 x 8 grid]; the uniforms are those of SdrSceneMeter.update
            window.measure = (steps, RISE, FALL) => {
                let states = [target(2, 1), target(2, 1)], last = null, level;
                return steps.map(([pts, rects]) => {
                    const px = new Uint8Array(16 * 8 * 4);
                    for (const [x0, y0, x1, y1, r, g, b] of rects)
                        for (let y = y0; y < y1; y++) for (let x = x0; x < x1; x++) px.set([r, g, b, 255], (y * 16 + x) * 4);
                    if (pts === last) return level;
                    const reset = last === null || pts < last || pts - last > 1, dt = reset ? 0 : Math.min(.1, pts - last);
                    const out = draw(programs.meter, states[1], {uFrame: texture(16, 8, px, gl.NEAREST), uState: states[0].tex}, {
                        uLuma: [.2126, .7152, .0722], uDecode: 2.4, uStep: dt, uReset: reset ? 1 : 0,
                        uRise: 1 - Math.exp(-dt / RISE), uFall: 1 - Math.exp(-dt / FALL)});
                    states.reverse(); last = pts;
                    return level = (out[0] * 256 + out[1]) / 65535;
                });
            };
        }, {vertex: block(tone, 'VERTEX'), fragment: block(tone, 'FRAGMENT'), meterFragment: block(meter, 'FRAGMENT')});
        const run = (w, h, px, kind, set) => page.evaluate(a => enhance(...a), [w, h, px, kind, set]);
        const ramp = Array.from({length: 256}, (_, i) => [i, i, i, 255]).flat();

        for (const kind of ['perf', 'standard', 'cinema']) {
            assert.deepEqual(await run(256, 1, ramp, kind, {bypass: true, dither: 255}), ramp, kind + ': no effect changes no pixel');
            const neutral = await run(256, 1, ramp, kind, {});
            for (let i = 0; i < 1024; i++) close(neutral[i], ramp[i], 1, kind + ' transfer round trip');
            for (const set of [{brightness: .6}, {contrast: .5}, {brightness: 1, contrast: 1, vibrance: 1, detail: 0}, {contrast: 1, level: 0}, {contrast: 1, level: 1}]) {
                const out = await run(256, 1, ramp, kind, set), label = kind + ' ' + JSON.stringify(set);
                assert.deepEqual([out[0], out[255 * 4]], [0, 255], label + ': black and white stay');
                let flatTop = 0;
                for (let i = 0; i < 256; i++) {
                    assert.ok(out[i * 4] >= i - 1, label + ': never darker than the source at ' + i);
                    assert.ok(!i || out[i * 4] >= out[i * 4 - 4], label + ': monotonic at ' + i);
                    assert.ok(out[i * 4] === out[i * 4 + 1] && out[i * 4] === out[i * 4 + 2], label + ': gray stays gray');
                    if (out[i * 4] === 255) flatTop++;
                }
                // Full lift compresses highlights. It must not turn a stretch of them into flat white.
                assert.ok(flatTop <= 12, label + ': white plateau of ' + flatTop);
            }
        }
        for (const [gray, contrast, brightness, linear] of csv('sdr-reference.csv').map(r => r.map(Number))) {
            const code = Math.round(255 * gray ** (1 / 2.2));
            const exact = Math.abs((code / 255) ** 2.2 - gray);
            const [v] = await run(1, 1, [code, code, code, 255], 'perf', {contrast: contrast / 100, brightness: brightness / 100});
            close(v / 255, linear ** (1 / 2.2), .006 + exact, 'shared gray reference ' + [gray, contrast, brightness]);
        }
        for (const [name, ...row] of csv('sdr-color-reference.csv')) {
            const [r, g, b, contrast, brightness, vibrance, pro, ...want] = row.map(Number);
            const got = await run(1, 1, [r, g, b, 1].map(v => Math.round(v * 255)), pro ? 'cinema' : 'perf',
                {contrast: contrast / 100, brightness: brightness / 100, vibrance: vibrance / 100});
            // Near black, half an input code is several output codes after full lift.
            want.forEach((v, i) => close(got[i] / 255, v, .012, `shared color ${name} ${[contrast, brightness, vibrance, pro]}`));
        }

        const reference = JSON.parse(fs.readFileSync(path.join(tools, 'sdr-meter-reference.json'), 'utf8'));
        const measure = steps => page.evaluate(a => measure(...a), [steps, RISE, FALL]);
        for (const scene of reference.stills) close((await measure([[0, scene.scene]]))[0], scene.level, .003, scene.name);
        for (const move of reference.moves.filter(m => m.frames.length)) {
            const levels = await measure(move.frames);
            for (const [t, want] of move.checks) {
                const at = move.frames.reduce((best, f, i) => Math.abs(f[0] - t) < Math.abs(move.frames[best][0] - t) ? i : best, 0);
                close(levels[at], want, .012, `${move.name} at ${t} s`);
            }
        }
        const first = reference.stills.find(s => s.name === 'street').scene, snow = reference.stills.find(s => s.name === 'snow').scene;
        const held = await measure([[1, first], [1, snow], [9, snow], [2, first]]);
        assert.equal(held[0], held[1], 'a paused frame holds');
        close(held[2], 1, .003, 'a seek forward starts again');
        close(held[3], held[0], .003, 'a seek back starts again');
        console.log('PASS Android SDR shaders: identity, curves, ' + csv('sdr-color-reference.csv').length + ' colors and the scene meter');
    } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
