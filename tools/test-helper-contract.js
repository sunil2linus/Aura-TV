// The guide and the ratings answer the same on every device. The made-up files in tools/helper-contract go through the
// helper of Samsung and LG (service.js) here, through the Windows one in windows/HelperServiceTests.cs, and Android's own
// time and name functions run on a PC when there is a JDK. Everything is compared with expected.json.
//   node tools/test-helper-contract.js [--write]
const assert = require('node:assert/strict'), fs = require('node:fs'), http = require('node:http'), os = require('node:os'), path = require('node:path');
const zlib = require('node:zlib'), {spawnSync} = require('node:child_process');
const DIR = path.join(__dirname, 'helper-contract'), EXPECTED = path.join(DIR, 'expected.json');
const ask = require('./helper-contract/requests.json');
const guide = fs.readFileSync(path.join(DIR, 'guide.xml'));

const real = Date.now;
function java(got) {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'aura-contract-'));
    try {
        const src = fs.readFileSync(path.join(__dirname, '../android/app/src/main/java/com/knikt/apltv/Helper.java'), 'utf8');
        const cut = (from, to) => { const a = src.indexOf(from), b = src.indexOf(to, a); assert(a > 0 && b > a, 'Helper.java has changed: ' + from); return src.slice(a, b); };
        fs.writeFileSync(path.join(dir, 'Contract.java'), 'import java.util.*;import java.util.regex.*;import java.text.Normalizer;import java.nio.charset.StandardCharsets;\nclass Contract {\n' +
            cut('    private static boolean digits(', '    /* Reads a guide block by block') + cut('    static String compact(', '    private String matchXmltv(') +
            'public static void main(String[] a) throws Exception {java.io.PrintStream o=new java.io.PrintStream(System.out,true,"UTF-8");Scanner s=new Scanner(System.in,"UTF-8");while(s.hasNextLine()){String l=s.nextLine();' +
            'o.println(l.startsWith("t")?String.valueOf(xmltvTime(l.substring(1))):compact(l.substring(1)));}}}\n');
        let r = spawnSync('javac', ['-encoding', 'UTF-8', 'Contract.java'], {cwd: dir, encoding: 'utf8'});
        if (r.error) return console.log('SKIP: no JDK for Android\'s functions');
        assert.equal(r.status, 0, r.stderr);
        r = spawnSync('java', ['-cp', dir, 'Contract'], {input: ask.times.map(t => 't' + t).concat(ask.names.map(n => 'n' + n)).join('\n') + '\n', encoding: 'utf8'});
        const lines = r.stdout.replace(/\r/g, '').split('\n');
        assert.deepEqual(lines.slice(0, ask.times.length).map(Number), got.times, 'Android reads these times otherwise');
        assert.deepEqual(lines.slice(ask.times.length, ask.times.length + ask.names.length), got.names, 'Android reduces these names otherwise');
    } finally { fs.rmSync(dir, {recursive: true, force: true}); }
}
(async () => {
    const provider = http.createServer((q, r) => r.end(/gz/.test(q.url) ? zlib.gzipSync(guide) : guide)).listen(0, '127.0.0.1');
    await new Promise(ok => provider.once('listening', ok));
    Date.now = () => ask.now;
    global.APLTV_NO_START = true;
    const service = require('../app/service/service.js');
    const text = fs.readFileSync(path.join(__dirname, '../app/service/service.js'), 'utf8');
    service.start();
    const post = (p, body) => new Promise((ok, no) => {
        const at = service.address ? service.address() : 8765;
        const q = http.request({host: '127.0.0.1', port: at, path: p, method: 'POST'}, r => { let t = ''; r.setEncoding('utf8').on('data', d => t += d).on('end', () => ok(JSON.parse(t))); });
        q.on('error', no); q.end(JSON.stringify(body));
    });
    await new Promise(ok => setTimeout(ok, 300));
    const url = `http://127.0.0.1:${provider.address().port}/guide`;
    const sorted = o => Object.fromEntries(Object.keys(o).sort().map(k => [k, o[k]]));
    const fn = name => eval('(' + new RegExp('function ' + name + '\\([\\s\\S]*?\\n\\}').exec(text)[0] + ')');
    const time = fn('xmltvTime'), compact = fn('compact');
    const got = {times: ask.times.map(t => time(t) || 0), names: ask.names.map(compact)};
    for (const [name, p, body] of ask.posts) {
        const a = await post(p, {...body, url}), b = await post(p, {...body, url: url + '.gz'});
        assert.deepEqual(a, b, name + ': compressed and not');
        got[name] = {...a, chans: sorted(a.chans), ...(a.names ? {names: sorted(a.names)} : {})};
    }
    if (process.argv.includes('--write')) fs.writeFileSync(EXPECTED, JSON.stringify(got, null, 1) + '\n');
    assert.deepEqual(got, JSON.parse(fs.readFileSync(EXPECTED, 'utf8')));
    Date.now = real;
    java(got);
    console.log('Helper contract passed');
    process.exit(0);
})().catch(e => { console.error(e); process.exit(1); });
