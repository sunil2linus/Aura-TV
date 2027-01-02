package com.knikt.apltv;

import android.content.Context;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;

/** Optional measured room for the headphone renderer: BBC R&D's listening room (Neumann KU100, CC BY-SA 4.0), cut to the
    one head position used here (tools/object-pack/trim-room.py). The full file needs over 1 GB of memory to open. */
final class StudioRoom {
    private StudioRoom() {}
    static final String URL =
        "https://github.com/sunil2linus/Aura-TV/releases/download/aura-room-android-v1/aura-bbc-studio-room-v1.sofa";
    static final int BYTES = 1620820;
    private static final String SHA256 = "801269deb721185181ad10281846c8ac2cd5c43d134b29809628064bd4cf13da";
    private static final String NAME = "bbc-studio-room-v1.sofa";

    // "" until looked at, then available, installing, ready or what went wrong
    private static volatile String state = "";
    private static volatile String path = "";

    static String status() { return state; }
    /** The checked file, or "" when it is not installed. */
    static String path() { return path; }

    /** Off the UI thread, before the first video. */
    static void prepare(Context ctx) {
        try {
            File room = new File(ctx.getNoBackupFilesDir().getCanonicalFile(), NAME);
            if (!room.exists()) { state = "available"; return; }
            try (InputStream in = new FileInputStream(room)) { copy(in, null); }
            path = room.getAbsolutePath();
            state = "ready";
        } catch (IOException e) { state = "verification failed"; }
    }

    /** Settings: downloads the room, or tries again. */
    static synchronized boolean install(Context ctx) {
        if (state.isEmpty() || "installing".equals(state) || "ready".equals(state)) return false;
        state = "installing";
        new Thread(() -> {
            try {
                File root = ctx.getNoBackupFilesDir().getCanonicalFile();
                try (InputStream in = ObjectAudioPack.open(URL)) { path = save(root, in).getAbsolutePath(); }
                state = "ready";
            } catch (Exception e) {
                state = e instanceof ObjectAudioPack.InvalidPack ? "verification failed" : "download failed";
                VodTrace.log("AUDIO", "studio_room " + e.getClass().getSimpleName());
            }
            VodTrace.log("AUDIO", "studio_room " + state);
        }, "aura-studio-room").start();
        return true;
    }

    static File save(File root, InputStream in) throws IOException {
        File room = new File(root, NAME), pending = new File(root, NAME + ".pending");
        try {
            try (FileOutputStream out = new FileOutputStream(pending)) {
                copy(in, out);
                out.getFD().sync();
            }
            if (!pending.renameTo(room)) throw new IOException("Cannot keep the room file");
            return room;
        } finally {
            //noinspection ResultOfMethodCallIgnored
            pending.delete();
        }
    }

    private static void copy(InputStream in, FileOutputStream out) throws IOException {
        MessageDigest sha;
        try { sha = MessageDigest.getInstance("SHA-256"); }
        catch (NoSuchAlgorithmException e) { throw new AssertionError(e); }
        byte[] buf = new byte[65536];
        int total = 0;
        for (int n; (n = in.read(buf)) > 0; ) {
            total += n;
            if (total > BYTES) throw new ObjectAudioPack.InvalidPack("Unexpected room size");
            sha.update(buf, 0, n);
            if (out != null) out.write(buf, 0, n);
        }
        if (total != BYTES) throw new IOException("Incomplete room file");
        StringBuilder hash = new StringBuilder();
        for (byte b : sha.digest())
            hash.append(Character.forDigit((b >> 4) & 15, 16)).append(Character.forDigit(b & 15, 16));
        if (!SHA256.equalsIgnoreCase(hash.toString())) throw new ObjectAudioPack.InvalidPack("Unrecognized room file");
    }
}
