package com.knikt.apltv;

import java.io.BufferedInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.zip.ZipEntry;
import java.util.zip.ZipInputStream;

/** Optional ARM64 headphone pack (tools/object-pack): Omniphony and harletty-bridge, GPL-3.0-or-later,
    downloaded from Aura TV's own release. Only the app supplies the address, names, hashes and the
    private destination. After a new build: tools/make-object-pack.py pins. */
final class ObjectAudioPack {
    private ObjectAudioPack() {}
    /** Not the files this app was made for: trying the network again will not help. */
    static final class InvalidPack extends IOException { InvalidPack(String why) { super(why); } }
    static final String ENGINE = "liborender.so";
    static final String BRIDGE = "libharletty_dolby_bridge.so";
    static final String JNI = "libauraobjects.so";
    private static final String VERSION = "objects-arm64-v1";
    static final String URL =
        "https://github.com/sunil2linus/Aura-TV/releases/download/aura-objects-android-v1/aura-objects-android-arm64-v1.zip";
    static final int DOWNLOAD_BYTES = 7798947;
    // LICENSES.txt: the licence texts travel with the binaries
    private static final String[] FILES = { ENGINE, BRIDGE, JNI, "LICENSES.txt" };
    private static final int[] SIZES = { 14068176, 1880328, 7968, 474091 };
    private static final String[] HASHES = {
        "B8411533085F1003C46658B721CF54782DB1ACFE1B97A83DDCCAC278781E6D34",
        "9692BFE1F07F25ADA7E459FFCDA0DC710FE33248BEC3E69289038BAE6ED98FD5",
        "E04497491C7E85C7DF266F2F3EFEEF04A6E88D122AA028468BA9D2665E7A286A",
        "FF964522FF6331061A96C951D1A9DD5030E259C22F4F1A86B252BDA14CD1125C"
    };

    /** The release itself, then GitHub's own file servers it redirects to. Nothing else. */
    static boolean allowedUrl(String address, boolean redirect) { return allowedUrl(address, redirect, URL); }
    private static boolean allowedUrl(String address, boolean redirect, String start) {
        try {
            java.net.URI u = new java.net.URI(address);
            if (!"https".equalsIgnoreCase(u.getScheme()) || u.getHost() == null
                    || u.getUserInfo() != null || (u.getPort() != -1 && u.getPort() != 443)) return false;
            if (!redirect) return start.equals(address);
            String host = u.getHost().toLowerCase(java.util.Locale.ROOT);
            return "objects.githubusercontent.com".equals(host) || "release-assets.githubusercontent.com".equals(host)
                || ("github.com".equals(host) && u.getPath() != null && u.getPath().startsWith("/sunil2linus/Aura-TV/releases/"));
        } catch (java.net.URISyntaxException e) { return false; }
    }

    /** What install() reads is checked byte by byte, so the download needs no check of its own. */
    static File download(File root) throws IOException {
        try (InputStream in = open(URL)) { return install(root, in); }
    }

    /** One of Aura TV's own release files (this pack, StudioRoom). Closing the stream ends the connection. */
    static InputStream open(String start) throws IOException {
        String address = start;
        for (int hop = 0; hop < 6; hop++) {
            if (!allowedUrl(address, hop > 0, start)) throw new IOException("Untrusted pack address");
            java.net.HttpURLConnection c = (java.net.HttpURLConnection) new java.net.URL(address).openConnection();
            boolean opened = false;
            try {
                c.setInstanceFollowRedirects(false);
                c.setConnectTimeout(15000);
                c.setReadTimeout(30000);
                c.setRequestProperty("User-Agent", "AuraTV-Android");
                int code = c.getResponseCode();
                if (code >= 301 && code <= 308 && c.getHeaderField("Location") != null) {
                    address = new java.net.URL(new java.net.URL(address), c.getHeaderField("Location")).toString();
                    continue;
                }
                if (code != 200) throw new java.net.ConnectException("HTTP " + code);
                InputStream in = new java.io.FilterInputStream(c.getInputStream()) {
                    @Override public void close() throws IOException { try { super.close(); } finally { c.disconnect(); } }
                };
                opened = true;
                return in;
            } finally { if (!opened) c.disconnect(); }
        }
        throw new IOException("Too many redirects");
    }

    static File location(File root) { return new File(root, VERSION); }

    private static void check(InputStream in, FileOutputStream out, int i) throws IOException {
        MessageDigest sha;
        try { sha = MessageDigest.getInstance("SHA-256"); }
        catch (NoSuchAlgorithmException e) { throw new AssertionError(e); }
        int remaining = SIZES[i];
        byte[] buf = new byte[65536];
        while (remaining > 0) {
            int n = in.read(buf, 0, Math.min(remaining, buf.length));
            if (n <= 0) throw new IOException("Incomplete object pack");
            sha.update(buf, 0, n);
            if (out != null) out.write(buf, 0, n);
            remaining -= n;
        }
        if (in.read() != -1) throw new InvalidPack("Unexpected object pack size");
        StringBuilder hash = new StringBuilder();
        for (byte b : sha.digest()) {
            hash.append(Character.forDigit((b >> 4) & 15, 16)).append(Character.forDigit(b & 15, 16));
        }
        if (!HASHES[i].equalsIgnoreCase(hash.toString())) throw new InvalidPack("Unrecognized object pack");
    }

    static void verify(File directory) throws IOException {
        for (int i = 0; i < FILES.length; i++) {
            File f = new File(directory, FILES[i]);
            if (!f.isFile() || f.length() != SIZES[i] || !f.equals(f.getCanonicalFile()))
                throw new InvalidPack("Invalid object library");
            try (FileInputStream in = new FileInputStream(f)) { check(in, null, i); }
        }
    }

    private static void clear(File dir) throws IOException {
        if (!dir.exists()) return;
        if (!dir.equals(dir.getCanonicalFile())) throw new IOException("Invalid pack directory");
        for (String name : FILES) {
            File f = new File(dir, name);
            if (f.exists() && !f.delete()) throw new IOException("Cannot clear object library");
        }
        if (!dir.delete()) throw new IOException("Cannot clear pack directory");
    }

    // A ZIP with a fixed order. No archive-supplied path is ever used on disk.
    static synchronized File install(File root, InputStream source) throws IOException {
        File target = location(root);
        File staging = new File(root, VERSION + ".pending");
        clear(staging);
        if (!staging.mkdir()) throw new IOException("Cannot stage object pack");
        try {
            try (ZipInputStream zip = new ZipInputStream(new BufferedInputStream(source))) {
                for (int i = 0; i < FILES.length; i++) {
                    ZipEntry entry = zip.getNextEntry();
                    if (entry == null || !FILES[i].equals(entry.getName()) ||
                            entry.getSize() != SIZES[i])
                        throw new InvalidPack("Unexpected object library");
                    File file = new File(staging, FILES[i]);
                    try (FileOutputStream out = new FileOutputStream(file)) {
                        if (!file.setReadOnly()) throw new IOException("Cannot protect object library");
                        check(zip, out, i);
                        out.getFD().sync();
                    }
                }
                if (zip.getNextEntry() != null) throw new InvalidPack("Unexpected pack entry");
            }
            // Never replace a working or already-loaded set of libraries.
            if (target.exists()) {
                try { verify(target); return target; }
                catch (IOException invalid) { clear(target); }
            }
            if (!staging.renameTo(target)) throw new IOException("Cannot publish object pack");
            return target;
        } finally {
            clear(staging);
        }
    }

    /** False when loading these libraries closed the app last time: then only a new install tries again. */
    static boolean load(File root, File directory, boolean again) throws IOException {
        verify(directory);
        File mark = new File(root, VERSION + ".loading");
        if (mark.exists() && !again) return false;
        try (FileOutputStream out = new FileOutputStream(mark)) { out.getFD().sync(); }
        try {
            System.load(new File(directory, ENGINE).getAbsolutePath());
            System.load(new File(directory, JNI).getAbsolutePath());
        } finally {
            //noinspection ResultOfMethodCallIgnored
            mark.delete();
        }
        return true;
    }
}
