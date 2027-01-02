package com.knikt.apltv;

/** HDR10 static metadata as Android and Media3 pass it on: 25 bytes of CTA-861.3, little endian. Every field stands for
 *  itself, 0 means that the film does not say or says something impossible. */
final class HdrMetadata {
    static final HdrMetadata NONE = new HdrMetadata(0, 0, 0, null);
    /** PQ reaches 10,000 cd/m2. The curve for that never clips, whatever the film holds. */
    static final float FULL_RANGE = 10000f;
    /** Below this a smaller peak only makes the picture clip earlier. */
    static final float LOWEST_PEAK = 600f;

    /** cd/m2 */
    final int masterMax, maxCll, maxFall;
    /** R, G, B and white, x and y in steps of 0.00002, or null. */
    final int[] chromaticity;

    private HdrMetadata(int masterMax, int maxCll, int maxFall, int[] chromaticity) {
        this.masterMax = masterMax;
        this.maxCll = maxCll;
        this.maxFall = maxFall;
        this.chromaticity = chromaticity;
    }

    private static int u16(byte[] b, int at) {
        return (b[at] & 255) | (b[at + 1] & 255) << 8;
    }

    static HdrMetadata parse(byte[] b) {
        // Descriptor 0 is the only static type there is.
        if (b == null || b.length != 25 || b[0] != 0) return NONE;
        int[] xy = new int[8];
        boolean color = true;
        for (int i = 0; i < 8; i++) xy[i] = u16(b, 1 + 2 * i);
        for (int i = 0; i < 8; i += 2) color &= xy[i] > 0 && xy[i + 1] > 0 && xy[i] + xy[i + 1] <= 50000;
        // The smallest level is not read: Media3 1.5.1 stores it in whole cd/m2, decoders in steps of 0.0001.
        int master = level(u16(b, 17)), cll = level(u16(b, 21)), fall = level(u16(b, 23));
        // Media3 fills in exactly these two for a Matroska file that has no light levels.
        if (cll == 1000 && fall == 200) cll = fall = 0;
        // A frame cannot be brighter on average than its brightest point.
        if (cll > 0 && fall > cll) cll = fall = 0;
        return master == 0 && cll == 0 && fall == 0 && !color ? NONE : new HdrMetadata(master, cll, fall, color ? xy : null);
    }

    private static int level(int nits) {
        return nits > 0 && nits <= 10000 ? nits : 0;
    }

    /** "maxcll", "mastering" or "default". MaxFALL is an average and never a peak. */
    String peakSource() {
        return maxCll > 0 ? "maxcll" : masterMax > 0 ? "mastering" : "default";
    }

    float peak() {
        return maxCll > 0 ? Math.max(LOWEST_PEAK, maxCll) : masterMax > 0 ? Math.max(LOWEST_PEAK, masterMax) : FULL_RANGE;
    }

    @Override public String toString() {
        return "master=" + masterMax + " cll=" + maxCll + " fall=" + maxFall + " primaries=" + (chromaticity != null);
    }
}
