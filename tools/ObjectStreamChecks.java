package com.knikt.apltv;

/** Host JVM checks: damaged Atmos sound keeps its time and falls back once, and quiet scenes keep the controls. */
public final class ObjectStreamChecks {
    private static int passed = 0;
    private static void check(boolean ok, String label) {
        if (!ok) throw new AssertionError("FAIL: " + label);
        passed++;
    }

    /* 16 units of different sizes, dated 40 samples apart. A major sync opens the packet. */
    private static byte[] trueHd(int packet, int rate) {
        byte[] d = new byte[4096];
        int at = 0;
        for (int i = 0; i < 16; i++) {
            int n = 40 + (i * 7 % 5) * 2, time = (packet * 16 + i) * 40;
            d[at] = (byte) (0xA0 | (n / 2) >> 8); d[at + 1] = (byte) (n / 2);
            d[at + 2] = (byte) (time >> 8); d[at + 3] = (byte) time;
            for (int k = 4; k < n; k++) d[at + k] = (byte) (k * 31 + i);
            if (i == 0) {
                d[at + 4] = (byte) 0xF8; d[at + 5] = 0x72; d[at + 6] = 0x6F; d[at + 7] = (byte) 0xBA;
                d[at + 8] = (byte) (rate << 4);
            }
            at += n;
        }
        return java.util.Arrays.copyOf(d, at);
    }
    private static int unitAt(byte[] d, int unit) {
        int at = 0;
        for (int i = 0; i < unit; i++) at += ((d[at] & 15) << 8 | d[at + 1] & 255) * 2;
        return at;
    }
    private static byte[] eac3(int size) {
        byte[] d = new byte[size];
        d[0] = 0x0B; d[1] = 0x77; d[2] = (byte) ((size / 2 - 1) >> 8); d[3] = (byte) (size / 2 - 1);
        d[4] = 0x3F; d[5] = (byte) (16 << 3);
        return d;
    }
    private static ObjectStream.Units split(ObjectStream s, byte[] d) { return s.split(i -> d[i] & 255, d.length); }
    private static ObjectStream.Units good(ObjectStream s, boolean thd) { return split(s, thd ? trueHd(3, 0) : eac3(1536)); }

    public static void main(String[] args) {
        ObjectStream s = new ObjectStream(true);
        ObjectStream.Units u = split(s, trueHd(0, 0));
        check(!u.damaged && !u.unsupported && u.frames == 640 && u.count == 1, "a whole TrueHD packet goes in one piece");
        byte[] d = trueHd(0, 0);
        int fifth = unitAt(d, 5), sixth = unitAt(d, 6);
        d[fifth] = 0; d[fifth + 1] = 0;
        u = split(s, d);
        check(u.damaged && u.count == 2 && u.parts[0] == 0 && u.parts[1] <= fifth && u.parts[2] == sixth
            && u.parts[2] + u.parts[3] == d.length, "a damaged length costs its unit, not the packet");
        byte[] cut = java.util.Arrays.copyOf(trueHd(0, 0), sixth + 5);
        u = split(s, cut);
        check(u.damaged && u.count == 1 && u.parts[1] <= sixth && u.frames <= 240, "a cut packet keeps its whole units");
        u = split(s, new byte[500]);
        check(u.damaged && u.count == 0, "zeros hold no unit");
        u = split(s, new byte[1]);
        check(u.damaged && u.count == 0, "one byte ends too");
        check(split(s, trueHd(0, 1)).unsupported, "96 kHz TrueHD is not for this renderer");
        java.util.Random random = new java.util.Random(7);
        for (int i = 0; i < 20000; i++) {         // any bytes: always ends, never outside the packet
            byte[] any = i % 2 == 0 ? trueHd(i % 50, 0) : eac3(256);
            for (int k = 0; k < 1 + i % 9; k++) any[random.nextInt(any.length)] = (byte) random.nextInt();
            any = java.util.Arrays.copyOf(any, 1 + random.nextInt(any.length));
            u = split(new ObjectStream(i % 2 == 0), any);
            int end = 0;
            for (int p = 0; p < u.count; p++) {
                check(u.parts[p * 2] >= end && u.parts[p * 2 + 1] > 0, "parts in order");
                end = u.parts[p * 2] + u.parts[p * 2 + 1];
            }
            check(end <= any.length, "parts inside the packet");
        }

        // DD+: nothing comes back for a damaged frame. Its time is filled once, before the next one.
        s = new ObjectStream(false);
        check(s.returned(good(s, false), false, 1536).silence == 0, "starts");
        check(split(s, eac3(1536)).frames == 1536 && !split(s, eac3(1536)).damaged, "a DD+ frame");
        ObjectStream.Step step = s.returned(split(s, new byte[1536]), false, 0);
        check(step != null && step.silence == 0, "one damaged frame plays on");
        step = s.returned(good(s, false), false, 1536);
        check(step.silence == 1536 && step.early == 0, "32 ms of silence keep the sound in time");
        check(s.returned(good(s, false), false, 1536).silence == 0, "filled exactly once");
        check(s.damagedInARow() == 0, "good sound starts the count again");
        for (int i = 0; i < 2; i++) check(s.returned(good(s, false), true, 0) != null, "refused frame " + i);
        check(s.returned(good(s, false), true, 0) == null && ObjectStream.DAMAGED.equals(s.failure()), "the third in a row ends it");

        // TrueHD: the renderer returns the lost time itself
        s = new ObjectStream(true);
        s.returned(good(s, true), false, 640);
        check(s.returned(split(s, new byte[700]), false, 0) != null, "one damaged packet plays on");
        step = s.returned(good(s, true), false, 1280);
        check(step.silence == 0 && step.early == 640, "time the renderer repaired is not added again");
        u = split(s, d);
        step = s.returned(u, false, 200);
        check(step.silence == 0, "the good part of a packet is played where it belongs");
        step = s.returned(good(s, true), false, 900);
        check(step.silence == 180 && step.early == 260, "only what the renderer left out is filled");
        check(s.returned(good(s, true), false, 600).silence == 0 && s.returned(good(s, true), false, 640).silence == 0,
            "a splice the renderer shortened stays short");
        for (int i = 0; i < 8; i++) check(s.returned(good(s, true), false, 0) != null, "waiting for the next major sync " + i);
        step = s.returned(good(s, true), false, 640);
        check(step.silence == 8 * 640, "a wait the renderer did not fill");
        int packets = 0;
        while (s.returned(good(s, true), false, 0) != null) packets++;
        check(packets == 18 && ObjectStream.DAMAGED.equals(s.failure()), "250 ms without sound end it");

        s = new ObjectStream(true);
        s.returned(good(s, true), false, 640);
        s.returned(good(s, true), false, 0);
        s.reset();
        check(s.returned(good(s, true), false, 640).silence == 0, "nothing is owed across a seek");
        s = new ObjectStream(true);
        packets = 0;
        while (s.returned(good(s, true), false, 0) != null && packets < 1000) packets++;
        check(packets == 74 && ObjectStream.NO_OUTPUT.equals(s.failure()), "a decoder that never speaks ends after a second");
        s = new ObjectStream(true);
        u = split(s, trueHd(0, 2));
        check(s.returned(u, false, 640) == null && ObjectStream.UNSUPPORTED.equals(s.failure()), "unsupported sound needs no retries");
        s = new ObjectStream(false);
        s.returned(good(s, false), false, 1536);
        packets = 0;
        while (s.returned(good(s, false), packets % 2 == 0, packets % 2 == 0 ? 0 : 1536) != null && packets < 1000) packets++;
        check(packets < 80, "every second frame damaged does not crackle on for the whole film");
        s = new ObjectStream(false);
        for (int i = 0; i < 20000; i++)
            check(s.returned(good(s, false), i % 400 == 9, i % 400 == 9 ? 0 : 1536) != null, "rare damage never ends it");

        ObjectStream.Evidence e = new ObjectStream.Evidence();
        check(!e.confirmed() && e.count() == -1, "unknown");
        e.frame(0); check(!e.confirmed() && e.count() == 0, "zero is not evidence");
        e.frame(11); check(e.confirmed() && e.count() == 11, "objects confirm");
        e.frame(0); check(e.confirmed() && e.count() == 0, "a quiet scene keeps the controls and reports zero");
        e.seek(); check(e.confirmed() && e.count() == -1, "a seek keeps the track's evidence");
        e.frame(9); check(e.confirmed() && e.count() == 9, "objects again");
        check(!new ObjectStream.Evidence().confirmed(), "another track starts without evidence");
        System.out.println(passed + " Atmos stream checks passed");
    }
}
