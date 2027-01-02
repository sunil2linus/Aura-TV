package com.knikt.apltv;

/**
 * One debrid account's API key: in the Keystore-encrypted store, moved there once from the plain preference that
 * versions before 1.5.0.195 used. No Android classes, so that every interruption can be tested on a PC
 * (tools/AccountKeyChecks.java).
 *
 * Rules: a key that cannot be read is not a logout. The old copy goes only after the new one was read back. A new key
 * is never written in plain text. A logout is written down first, so that an interrupted one is finished on the next
 * read and an old copy never comes back.
 */
final class AccountKey {
    enum State {
        /** No key: never set, or logged out. */
        NONE,
        OK,
        /** There is a key, and the Keystore does not answer right now. The value is the earlier copy, if there is one. */
        LOCKED,
        /** There was a key, and it can no longer be decrypted (the Keystore lost its own key). */
        LOST
    }

    static final class Read {
        final State state;
        final String value;
        Read(State state, String value) { this.state = state; this.value = value == null ? "" : value; }
    }

    /** The encrypted store. */
    interface Secure {
        Read get();
        /** "" removes it. True only once it is on disk; the previous value stays otherwise. */
        boolean set(String value);
    }

    /** The preference file of earlier versions. Each write is true only once it is on disk. */
    interface Legacy {
        String key();
        boolean removeKey();
        boolean loggedOut();
        boolean setLoggedOut(boolean on);
    }

    private static final long LOCKED_RETRY_MS = 3000;
    private final Secure secure;
    private final Legacy legacy;
    private final java.util.function.LongSupplier clock;
    private Read known;                 // the answer so far: a read is asked for on every provider request
    private long knownAt;

    AccountKey(Secure secure, Legacy legacy, java.util.function.LongSupplier clock) {
        this.secure = secure;
        this.legacy = legacy;
        this.clock = clock;
    }

    synchronized Read read() {
        if (known != null && (known.state != State.LOCKED || clock.getAsLong() - knownAt < LOCKED_RETRY_MS)) return known;
        known = load();
        knownAt = clock.getAsLong();
        return known;
    }

    private Read load() {
        if (legacy.loggedOut()) {
            finishLogout();
            return new Read(State.NONE, "");
        }
        Read now = secure.get();
        if (now.state == State.OK) {
            if (!legacy.key().isEmpty()) legacy.removeKey();       // the newer one wins; tried again at the next start
            return now;
        }
        String old = legacy.key();
        if (old.isEmpty()) return now;
        // Whether a newer key is in there is unknown: nothing is overwritten, the old one serves until the next try
        if (now.state == State.LOCKED) return new Read(State.LOCKED, old);
        if (saved(old)) legacy.removeKey();
        return new Read(State.OK, old);
    }

    private boolean saved(String value) {
        if (!secure.set(value)) return false;
        Read back = secure.get();
        return back.state == State.OK && back.value.equals(value);
    }

    private boolean finishLogout() {
        boolean gone = secure.set("") && secure.get().state == State.NONE;
        if (!legacy.key().isEmpty()) gone &= legacy.removeKey();
        return gone && legacy.setLoggedOut(false);
    }

    /** "" logs out. False: nothing changed, and the account that was there still is. */
    synchronized boolean write(String value) {
        String v = value == null ? "" : value.trim();
        if (v.isEmpty()) {
            if (!legacy.loggedOut() && !legacy.setLoggedOut(true)) return false;
            finishLogout();                                        // what is left is removed by the next read
            known = new Read(State.NONE, "");
            return true;
        }
        // An unfinished logout first: its mark would take the new key along
        if (legacy.loggedOut() && !finishLogout()) return false;
        Read before = secure.get();
        if (!saved(v)) {
            if (before.state == State.OK) secure.set(before.value);
            known = null;
            return false;
        }
        if (!legacy.key().isEmpty()) legacy.removeKey();
        known = new Read(State.OK, v);
        return true;
    }
}
