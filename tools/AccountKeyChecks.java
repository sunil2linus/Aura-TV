package com.knikt.apltv;

import static com.knikt.apltv.AccountKey.State.*;

/** The move of the debrid keys to encrypted storage, stopped at every step, with made-up keys. */
public final class AccountKeyChecks {
    private static final class Stopped extends RuntimeException {}

    /** What is on "disk". Each write can fail, or the app can stop just before or just after it. */
    private static final class Disk implements AccountKey.Secure, AccountKey.Legacy {
        String sealed = "", plain = "";
        boolean out, locked, lost, refuseSecure, refuseLegacy, refuseMark;
        int stopAt = -1, steps;

        boolean step(boolean refuse, Runnable write) {
            if (steps++ == stopAt) throw new Stopped();
            if (refuse) return false;
            write.run();
            if (steps++ == stopAt) throw new Stopped();
            return true;
        }
        @Override public AccountKey.Read get() {
            return sealed.isEmpty() ? new AccountKey.Read(NONE, "") : locked ? new AccountKey.Read(LOCKED, "")
                    : lost ? new AccountKey.Read(LOST, "") : new AccountKey.Read(OK, sealed);
        }
        @Override public boolean set(String v) { return step(refuseSecure, () -> { sealed = v; lost = false; }); }
        @Override public String key() { return plain; }
        @Override public boolean removeKey() { return step(refuseLegacy, () -> plain = ""); }
        @Override public boolean loggedOut() { return out; }
        @Override public boolean setLoggedOut(boolean on) { return step(refuseMark, () -> out = on); }
    }

    private static long now = 1000;
    private static AccountKey start(Disk d) { return new AccountKey(d, d, () -> now); }
    private static int passed;
    private static void check(boolean ok, String what) { if (!ok) throw new AssertionError(what); passed++; }
    private static void reads(Disk d, AccountKey.State s, String v, String what) {
        AccountKey.Read r = start(d).read();
        check(r.state == s && r.value.equals(v), what + ": " + r.state + " " + r.value);
    }

    public static void main(String[] args) {
        // An upgrade, stopped at every step: the account is there each time, and no plain copy stays in the end
        for (int i = 0; i < 12; i++) {
            Disk d = new Disk(); d.plain = "old"; d.stopAt = i;
            try { check(start(d).read().value.equals("old"), "upgrade"); } catch (Stopped e) { passed++; }
            check(d.plain.equals("old") || d.sealed.equals("old"), "a copy survives a stop at step " + i);
            d.stopAt = -1;
            reads(d, OK, "old", "after a stop at step " + i);
            check(d.plain.isEmpty() && d.sealed.equals("old"), "finished after a stop at step " + i);
        }
        // A key changed, stopped at every step: the old or the new one, never none, never an older plain copy afterwards
        for (int i = 0; i < 12; i++) for (boolean legacyLeft : new boolean[] { false, true }) {
            Disk d = new Disk(); d.sealed = "old"; if (legacyLeft) { d.plain = "older"; d.refuseLegacy = true; }
            AccountKey a = start(d); a.read(); d.refuseLegacy = false; d.steps = 0; d.stopAt = i;
            boolean done = false;
            try { done = a.write("new"); } catch (Stopped e) { passed++; }
            d.stopAt = -1;
            String v = start(d).read().value;
            check(v.equals("new") || (!done && v.equals("old")), "changed key after a stop at step " + i + ": " + v);
            check(d.plain.isEmpty(), "no plain copy after a changed key");
        }
        // A logout, stopped at every step: once it is written down, nothing brings the key back
        for (int i = 0; i < 12; i++) {
            Disk d = new Disk(); d.sealed = "old"; d.plain = "older"; d.stopAt = i;
            boolean done = false;
            try { done = start(d).write(""); } catch (Stopped e) { passed++; }
            boolean noted = d.out || done;
            d.stopAt = -1;
            AccountKey a = start(d);
            if (noted || a.read().state == NONE) {
                check(a.read().state == NONE && d.sealed.isEmpty() && d.plain.isEmpty() && !d.out, "logged out after a stop at step " + i);
                check(start(d).write("next"), "another account can sign in");
                reads(d, OK, "next", "the account after a logout");
            } else check(a.read().value.equals("old"), "a logout that never started leaves the account");
        }

        Disk d = new Disk();
        reads(d, NONE, "", "never set");
        check(start(d).write("  first \n") && d.sealed.equals("first") && d.plain.isEmpty(), "a first key");

        // A newer encrypted key beats a plain one left behind
        d = new Disk(); d.sealed = "newer"; d.plain = "older";
        reads(d, OK, "newer", "the newer key wins"); check(d.plain.isEmpty(), "and the older copy goes");

        // The store refuses: the plain copy keeps working and stays
        d = new Disk(); d.plain = "old"; d.refuseSecure = true;
        reads(d, OK, "old", "no Keystore"); check(d.plain.equals("old"), "the plain copy stays while it is the only one");
        check(!start(d).write("new") && d.plain.equals("old") && d.sealed.isEmpty(), "a new key is never written in plain text");
        reads(d, OK, "old", "the account after a failed change");

        // The plain copy cannot be removed: tried again at the next start
        d = new Disk(); d.plain = "old"; d.refuseLegacy = true;
        reads(d, OK, "old", "removal refused"); d.refuseLegacy = false;
        reads(d, OK, "old", "next start"); check(d.plain.isEmpty(), "removed at the next start");

        // Locked for a while, then readable again: never a logout, and not asked on every request
        d = new Disk(); d.sealed = "key"; d.locked = true;
        AccountKey a = start(d);
        check(a.read().state == LOCKED && d.sealed.equals("key"), "locked is not logged out");
        d.locked = false;
        check(a.read().state == LOCKED, "asked again after a pause");
        now += 5000;
        check(a.read().state == OK && a.read().value.equals("key"), "readable again");
        d.locked = true; now += 5000;
        check(a.read().state == OK, "a key already read stays for this run");
        d = new Disk(); d.sealed = "newer"; d.plain = "older"; d.locked = true; a = start(d);
        check(a.read().state == LOCKED && a.read().value.equals("older") && d.sealed.equals("newer") && d.plain.equals("older"), "locked: nothing is overwritten");
        d.locked = false; now += 5000;
        check(a.read().value.equals("newer"), "the newer key once it is readable");

        // The Keystore lost its key
        d = new Disk(); d.sealed = "x"; d.lost = true;
        reads(d, LOST, "", "lost"); check(d.sealed.equals("x"), "a lost key is not removed by reading");
        check(start(d).write("again"), "signing in again works"); reads(d, OK, "again", "after signing in again");
        d = new Disk(); d.sealed = "x"; d.lost = true; d.plain = "old";
        reads(d, OK, "old", "lost, with a plain copy"); check(d.sealed.equals("old") && d.plain.isEmpty(), "sealed again");

        // Logging out
        d = new Disk(); d.sealed = "k"; d.refuseSecure = true;
        check(start(d).write("") && d.out, "a logout holds although the removal failed");
        reads(d, NONE, "", "still logged out");
        check(!start(d).write("new"), "no new key over an unfinished logout");
        d.refuseSecure = false;
        reads(d, NONE, "", "finished"); check(d.sealed.isEmpty() && !d.out, "nothing left");
        d = new Disk(); d.sealed = "k"; d.refuseMark = true;
        check(!start(d).write(""), "a logout that cannot be written down says so"); reads(d, OK, "k", "and changes nothing");
        d = new Disk(); d.locked = true; d.sealed = "k";
        check(start(d).write(""), "a logout works while locked"); reads(d, NONE, "", "logged out while locked");

        // Two accounts do not touch each other
        Disk rd = new Disk(), tb = new Disk(); rd.plain = "rd"; tb.plain = "tb";
        AccountKey r = start(rd), t = start(tb);
        check(r.write("") && t.read().value.equals("tb") && t.write("tb2") && r.read().state == NONE, "each service on its own");
        System.out.println("Account key checks passed (" + passed + ")");
    }
}
