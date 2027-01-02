package com.knikt.apltv;

import java.nio.charset.StandardCharsets;
import java.util.Base64;

/** Opens what the real phone page sealed (tools/test-phone-seal.py runs the page and passes its output). */
public final class PhoneSealChecks {
    private static void check(boolean ok, String what) { if (!ok) throw new AssertionError(what); }

    public static void main(String[] a) {
        byte[] key = Base64.getDecoder().decode(a[0]);
        String expected = new String(Base64.getDecoder().decode(a[1]), StandardCharsets.UTF_8);
        for (int i = 2; i < a.length; i++) {
            byte[] plain = PhoneSeal.open(a[i], key);
            check(plain != null && expected.equals(new String(plain, StandardCharsets.UTF_8)), "form " + (i - 2));
            check(PhoneSeal.open(a[i], new byte[32]) == null, "another key");
            byte[] bad = Base64.getDecoder().decode(a[i]);
            bad[bad.length - 1] ^= 1;
            check(PhoneSeal.open(Base64.getEncoder().encodeToString(bad), key) == null, "a changed form");
        }
        for (String junk : new String[] { null, "", "AAAA", "not base64!", expected }) check(PhoneSeal.open(junk, key) == null, "junk");
        check(PhoneSeal.open(a[2], null) == null && PhoneSeal.open(a[2], new byte[16]) == null, "no session key");
        System.out.println("Phone form encryption passed (" + (a.length - 2) + " languages)");
    }
}
