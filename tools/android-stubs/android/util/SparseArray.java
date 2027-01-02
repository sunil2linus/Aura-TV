package android.util;

import java.util.HashMap;

/* The real one throws "Stub!" outside Android. media3's ChannelMixingAudioProcessor keeps its matrices in it
   (tools/SurroundProcessorChecks.java). Only used by tools/run-android-checks.py, never by the app. */
public class SparseArray<E> {
    private final HashMap<Integer, E> all = new HashMap<>();
    public void put(int key, E value) { all.put(key, value); }
    public E get(int key) { return all.get(key); }
}
