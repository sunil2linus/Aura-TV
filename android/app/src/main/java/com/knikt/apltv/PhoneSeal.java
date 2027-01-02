package com.knikt.apltv;

import java.security.GeneralSecurityException;
import java.util.Arrays;
import java.util.Base64;

import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/** Opens the phone setup form: AES-256-GCM as nonce (12) + ciphertext + tag (16), in Base64, made by
    tools/ios-pairing/seal-gcm.js with the key that only the QR code carried. */
final class PhoneSeal {
    private PhoneSeal() {}

    /** The form, or null when it is not one sealed with this key. */
    static byte[] open(String sealed, byte[] key) {
        if (sealed == null || key == null || key.length != 32) return null;
        try {
            byte[] all = Base64.getDecoder().decode(sealed);
            if (all.length < 12 + 16) return null;
            Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
            c.init(Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"), new GCMParameterSpec(128, Arrays.copyOf(all, 12)));
            return c.doFinal(all, 12, all.length - 12);
        } catch (GeneralSecurityException | IllegalArgumentException e) {
            return null;
        }
    }
}
