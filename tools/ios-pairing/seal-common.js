// The QR fragment stays in the browser. The screen gets nonce + ciphertext + tag.
export function protectForm(cipher) {
    const fragment = location.hash.slice(1);
    if (fragment) history.replaceState(null, '', location.pathname + location.search);
    const warning = document.createElement('p');
    warning.className = 'hint';
    warning.textContent = 'Use trusted Wi-Fi only. This local page uses HTTP. Your submission is encrypted using the scanned QR code.';
    document.getElementById('go').before(warning);
    window.sealSubmission = function (payload) {
        const key = Uint8Array.from(atob(fragment), c => c.charCodeAt(0));
        if (key.length !== 32) throw new Error('No pairing key');
        const nonce = crypto.getRandomValues(new Uint8Array(12));
        const data = new TextEncoder().encode(JSON.stringify(payload));
        const sealed = cipher(key, nonce).encrypt(data);
        const bytes = new Uint8Array(nonce.length + sealed.length);
        bytes.set(nonce);
        bytes.set(sealed, nonce.length);
        return JSON.stringify({sealed: btoa(Array.from(bytes, b => String.fromCharCode(b)).join(''))});
    };
}
