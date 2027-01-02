"""The phone setup page of app/service/service.js, changed to encrypt what it sends with the QR code's key."""


def protect_form(text, name, script):
    """script: the page script that defines window.sealSubmission (tools/ios-pairing)."""
    if text.count("x.send(JSON.stringify(b))") != 1 or "<script>var K=" not in text or "</script" in script.lower():
        raise SystemExit(name + ": unexpected phone form. Refusing to publish an unprotected form.")
    text = text.replace("<script>var K=", "<script>" + script + "</script><script>var K=")
    return text.replace("x.send(JSON.stringify(b))", "try{x.send(window.sealSubmission(b))}"
                        "catch(e){$('go').disabled=false;$('msg').textContent='Scan the QR code again or enter details on the device.'}")
