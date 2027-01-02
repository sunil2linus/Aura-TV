package com.knikt.apltv;

import java.util.ArrayDeque;
import java.util.Iterator;

/** What the code values of a stretch of frames mean. Immutable: one reference reaches the draw loop. */
final class HdrSignal {
    enum Kind { SDR, PQ, HLG }

    /** HLG is relative. 1,000 cd/m2 with a system gamma of 1.2 is the reference display of BT.2100. */
    static final float HLG_PEAK = 1000f;

    final Kind kind;
    final SdrPlan.Domain domain;
    /** The level in cd/m2 that becomes peak white, and where it came from. */
    final float peak;
    final String peakSource;

    private HdrSignal(Kind kind, SdrPlan.Domain domain, float peak, String peakSource) {
        this.kind = kind;
        this.domain = domain;
        this.peak = peak;
        this.peakSource = peakSource;
    }

    static HdrSignal sdr(SdrPlan.Domain domain) {
        return new HdrSignal(Kind.SDR, domain, 0f, "");
    }

    static HdrSignal hlg() {
        return new HdrSignal(Kind.HLG, SdrPlan.Domain.BT709, HLG_PEAK, "reference");
    }

    static HdrSignal pq(HdrMetadata film, boolean useFilm) {
        return new HdrSignal(Kind.PQ, SdrPlan.Domain.BT709, useFilm ? film.peak() : HdrMetadata.FULL_RANGE,
                useFilm ? film.peakSource() : "default");
    }

    boolean same(HdrSignal o) {
        return o != null && kind == o.kind && peak == o.peak && peakSource.equals(o.peakSource)
                && domain.gamma == o.domain.gamma && domain.r == o.domain.r && domain.b == o.domain.b;
    }

    @Override public String toString() {
        return kind + (kind == Kind.SDR ? "" : " peak=" + (int) peak + " (" + peakSource + ")");
    }

    /** Frames of the format before are still in the graph when the decoder reports a new one. Each keeps its own meaning. */
    static final class Timeline {
        private static final class Mark {
            final long from;
            final HdrSignal signal;
            Mark(long from, HdrSignal signal) { this.from = from; this.signal = signal; }
        }
        private final ArrayDeque<Mark> marks = new ArrayDeque<>();

        /** The first frame with this meaning. Returns false if nothing changes. */
        synchronized boolean begin(long fromUs, HdrSignal signal) {
            if (signal.same(last())) return false;
            marks.addLast(new Mark(fromUs, signal));
            return true;
        }

        synchronized HdrSignal last() {
            return marks.isEmpty() ? null : marks.peekLast().signal;
        }

        /** Seek: what was on its way is gone. */
        synchronized void flush() {
            while (marks.size() > 1) marks.removeFirst();
        }

        synchronized HdrSignal at(long timeUs) {
            while (marks.size() > 1) {
                Iterator<Mark> i = marks.iterator();
                i.next();
                if (i.next().from > timeUs) break;
                marks.removeFirst();
            }
            return marks.isEmpty() ? null : marks.peekFirst().signal;
        }
    }
}
