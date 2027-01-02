package com.knikt.apltv;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyPermanentlyInvalidatedException;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import java.nio.charset.StandardCharsets;
import java.security.Key;
import java.security.KeyStore;

import javax.crypto.AEADBadTagException;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/** Small secrets, encrypted with a key that stays in Android's Keystore. Same alias, file and format as the
    secureGet / secureSet that MainActivity had before 1.5.0.195. Holds no Activity: playback and workers use it too. */
final class SecureStore {
    private static final String ALIAS = "aura_secure_v1", FILE = "aura_secure";
    private SecureStore() {}

    private static SharedPreferences prefs(Context ctx) {
        Context app = ctx.getApplicationContext();
        return (app != null ? app : ctx).getSharedPreferences(FILE, Context.MODE_PRIVATE);
    }

    private static KeyStore keystore() throws Exception {
        KeyStore ks = KeyStore.getInstance("AndroidKeyStore");
        ks.load(null);
        return ks;
    }

    private static SecretKey create() throws Exception {
        KeyGenerator kg = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
        kg.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setKeySize(256)
            .build());
        return kg.generateKey();
    }

    static synchronized AccountKey.Read read(Context ctx, String name) {
        String raw = prefs(ctx).getString(name, "");
        if (raw == null || raw.isEmpty()) return new AccountKey.Read(AccountKey.State.NONE, "");
        try {
            byte[] blob = Base64.decode(raw, Base64.NO_WRAP);
            if (blob.length < 12 + 16) return lost(name, "damaged");
            KeyStore ks = keystore();
            // Reading never makes a key: a new one could not open this, and would hide that the old one is gone
            if (!ks.containsAlias(ALIAS)) return lost(name, "no Keystore key");
            Key key = ks.getKey(ALIAS, null);
            if (!(key instanceof SecretKey)) return lost(name, "no Keystore key");
            Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
            c.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(128, blob, 0, 12));
            return new AccountKey.Read(AccountKey.State.OK, new String(c.doFinal(blob, 12, blob.length - 12), StandardCharsets.UTF_8));
        } catch (KeyPermanentlyInvalidatedException | AEADBadTagException | IllegalArgumentException e) {
            return lost(name, e.getClass().getSimpleName());
        } catch (Exception e) {
            VodTrace.log("SECURE", name + " cannot be read now: " + e.getClass().getSimpleName());
            return new AccountKey.Read(AccountKey.State.LOCKED, "");
        }
    }

    private static AccountKey.Read lost(String name, String why) {
        VodTrace.log("SECURE", name + " can no longer be read: " + why);
        return new AccountKey.Read(AccountKey.State.LOST, "");
    }

    static synchronized boolean write(Context ctx, String name, String value) {
        SharedPreferences sp = prefs(ctx);
        String before = sp.getString(name, null);
        try {
            if (value == null || value.isEmpty()) return put(sp, name, null, before);
            byte[] iv, ct;
            try {
                Cipher c = encryptor(false);
                iv = c.getIV();
                ct = c.doFinal(value.getBytes(StandardCharsets.UTF_8));
            } catch (KeyPermanentlyInvalidatedException e) {
                Cipher c = encryptor(true);            // nothing sealed with the old key opens any more
                iv = c.getIV();
                ct = c.doFinal(value.getBytes(StandardCharsets.UTF_8));
            }
            byte[] blob = new byte[iv.length + ct.length];
            System.arraycopy(iv, 0, blob, 0, iv.length);
            System.arraycopy(ct, 0, blob, iv.length, ct.length);
            return put(sp, name, Base64.encodeToString(blob, Base64.NO_WRAP), before);
        } catch (Exception e) {
            VodTrace.log("SECURE", name + " not saved: " + e.getClass().getSimpleName());
            return false;
        }
    }

    private static Cipher encryptor(boolean replace) throws Exception {
        KeyStore ks = keystore();
        if (replace) ks.deleteEntry(ALIAS);
        Key key = ks.containsAlias(ALIAS) ? ks.getKey(ALIAS, null) : create();
        if (key == null) { ks.deleteEntry(ALIAS); key = create(); }
        Cipher c = Cipher.getInstance("AES/GCM/NoPadding");
        c.init(Cipher.ENCRYPT_MODE, key);
        return c;
    }

    private static boolean put(SharedPreferences sp, String name, String raw, String before) {
        if (raw == null ? sp.edit().remove(name).commit() : sp.edit().putString(name, raw).commit()) return true;
        // A failed commit still changed the copy in memory: put back what the disk has
        if (before != null) sp.edit().putString(name, before).apply(); else sp.edit().remove(name).apply();
        return false;
    }
}
