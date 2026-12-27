package com.knikt.apltv;

import java.util.*;
import java.lang.reflect.*;

/** Offline regression for late UHD indexes and duplicate releases. No real sources or keys. */
public final class ScraperChecks {
    public static void main(String[] args) throws Exception {
        Class<?> hit = Class.forName("com.knikt.apltv.Scraper$Hit");
        Constructor<?> make = hit.getDeclaredConstructor(String.class, String.class, long.class, int.class, String.class);
        Method merge = Scraper.class.getDeclaredMethod("mergeHits", Map.class, List.class, boolean.class);
        Method enough = Scraper.class.getDeclaredMethod("enoughForEarlyExit", Map.class);
        make.setAccessible(true);
        merge.setAccessible(true);
        enough.setAccessible(true);
        Map<String,Object> hits = new HashMap<>();
        String[] names = {"1080p", "1080p", "1080p", "1080p", "2160p CAM", "2160p", "1080p"};
        for (int i = 0; i < names.length; i++) {
            String key = String.format("%040x", Math.min(i+1,6));
            Object h = make.newInstance(key, "Sample " + names[i], 4000000000L, i+1, "test");
            merge.invoke(null, hits, Collections.singletonList(h), false);
            if ((boolean)enough.invoke(null, hits) != (i >= 5)) throw new AssertionError("candidate " + i);
        }
        if (hits.size() != 6) throw new AssertionError("duplicate");
        if (!Scraper.isAcceptableMovieHit("1917.2019.1080p.mkv", "1917", 2019)) throw new AssertionError("1917");
        if (!Scraper.isAcceptableMovieHit("2012.2009.1080p.mkv", "2012", 2009)) throw new AssertionError("2012");
        if (Scraper.isAcceptableMovieHit("2012.2015.1080p.mkv", "2012", 2009)) throw new AssertionError("wrong release year");
        if (!Scraper.isAcceptableMovieHit("Amelie.2001.1080p.French.mkv", "Amélie", 2001)) throw new AssertionError("accent");
        // Short-title movie boundary & exact-year checks (e.g. Hindi "King" 2026, Telugu "Alcohol" 2026)
        if (Scraper.isAcceptableMovieHit("The.King.of.Kings.2025.1080p.WEB-DL.x264", "King", 2026)) throw new AssertionError("king of kings");
        if (Scraper.isAcceptableMovieHit("King.Ivory.2026.1080p.WEB-DL.x264", "King", 2026)) throw new AssertionError("king ivory");
        if (Scraper.isAcceptableMovieHit("The.King.2026.1080p.WEB-DL.x264", "King", 2026)) throw new AssertionError("the king");
        if (Scraper.isAcceptableMovieHit("King.2025.1080p.WEB-DL.x264", "King", 2026)) throw new AssertionError("king 2025");
        if (Scraper.isAcceptableMovieHit("King.1080p.WEB-DL.x264", "King", 2026)) throw new AssertionError("king undated");
        if (!Scraper.isAcceptableMovieHit("King.2026.1080p.Hindi.WEB-DL.x264", "King", 2026)) throw new AssertionError("king hindi 2026");
        if (!Scraper.isAcceptableMovieHit("King.Hindi.2026.1080p.WEB-DL.x264", "King", 2026)) throw new AssertionError("king hindi prefix 2026");
        if (Scraper.isAcceptableMovieHit("Love.and.Alcohol.2026.1080p.WEB-DL.x264", "Alcohol", 2026)) throw new AssertionError("love and alcohol");
        if (!Scraper.isAcceptableMovieHit("Alcohol.2026.1080p.Telugu.WEB-DL.x264", "Alcohol", 2026)) throw new AssertionError("alcohol telugu 2026");
        System.out.println("Late UHD, CAM, duplicate, and short-title movie boundary checks passed");
    }
}
