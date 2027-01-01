// Native JNI bridge for Aura TV Android/Shield TV object-based Atmos headphone rendering.
// Compiled only for optional local arm64-v8a Shield builds (never shipped with GPL binaries
// in public release APKs). Never accepts a library path from media metadata.
#include <jni.h>
#include <math.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "orender.h"

#define JNI_FN(name) Java_com_knikt_apltv_ObjectAudioRenderer_##name
#define SAMPLE_RATE 48000.0
#define BASS_FREQ_HZ 90.0
#define BASS_Q 0.7071067811865476
#define MAX_SAMPLES 65536

typedef struct {
    double b0, b1, b2, a1, a2;
    double pre_gain;
    double z1[2];
    double z2[2];
    int gain_db;
} BassShelf;

typedef struct {
    OrenderRenderer *renderer;
    float samples[MAX_SAMPLES];
    int thd;
    _Atomic int target_bass_db;
    BassShelf bass;
} Session;

static void bass_configure(BassShelf *s, int gain_db) {
    if (gain_db < 0) gain_db = 0;
    if (gain_db > 6) gain_db = 6;
    if (s->gain_db == gain_db) return;
    s->gain_db = gain_db;
    if (gain_db == 0) {
        s->b0 = 1.0; s->b1 = 0.0; s->b2 = 0.0;
        s->a1 = 0.0; s->a2 = 0.0;
        s->pre_gain = 1.0;
        s->z1[0] = s->z1[1] = 0.0;
        s->z2[0] = s->z2[1] = 0.0;
        return;
    }
    // RBJ Audio EQ Cookbook low-shelf at 90 Hz (Q = 0.707) with matching -gain dB headroom trim
    // to mirror Windows' lavfi=[volume=-GdB,bass=f=90:t=q:w=0.707:g=G].
    const double A = pow(10.0, (double)gain_db / 40.0);
    const double w0 = 2.0 * M_PI * BASS_FREQ_HZ / SAMPLE_RATE;
    const double cos_w0 = cos(w0);
    const double sin_w0 = sin(w0);
    const double alpha = sin_w0 / (2.0 * BASS_Q);
    const double two_sqrt_a_alpha = 2.0 * sqrt(A) * alpha;

    const double b0 = A * ((A + 1.0) - (A - 1.0) * cos_w0 + two_sqrt_a_alpha);
    const double b1 = 2.0 * A * ((A - 1.0) - (A + 1.0) * cos_w0);
    const double b2 = A * ((A + 1.0) - (A - 1.0) * cos_w0 - two_sqrt_a_alpha);
    const double a0 = (A + 1.0) + (A - 1.0) * cos_w0 + two_sqrt_a_alpha;
    const double a1 = -2.0 * ((A - 1.0) + (A + 1.0) * cos_w0);
    const double a2 = (A + 1.0) + (A - 1.0) * cos_w0 - two_sqrt_a_alpha;

    s->b0 = b0 / a0;
    s->b1 = b1 / a0;
    s->b2 = b2 / a0;
    s->a1 = a1 / a0;
    s->a2 = a2 / a0;
    s->pre_gain = pow(10.0, -(double)gain_db / 20.0);
}

static inline float bass_step(BassShelf *s, int ch, float x) {
    if (s->gain_db <= 0) return x;
    double in = (double)x * s->pre_gain;
    double y = s->b0 * in + s->z1[ch];
    s->z1[ch] = s->b1 * in - s->a1 * y + s->z2[ch];
    s->z2[ch] = s->b2 * in - s->a2 * y;
    return (float)y;
}

JNIEXPORT jlong JNICALL JNI_FN(nativeOpen)(
        JNIEnv *env, jclass cls, jstring config, jstring bridge, jboolean thd, jint bassDb) {
    (void)cls;
    if (!config || !bridge) return 0;
    const char *yaml = (*env)->GetStringUTFChars(env, config, NULL);
    const char *lib = (*env)->GetStringUTFChars(env, bridge, NULL);
    Session *s = (Session *)calloc(1, sizeof *s);
    if (s && yaml && lib) {
        s->thd = thd ? 1 : 0;
        int clamped = bassDb < 0 ? 0 : (bassDb > 6 ? 6 : bassDb);
        atomic_store(&s->target_bass_db, clamped);
        s->bass.gain_db = -1;
        bass_configure(&s->bass, clamped);

        OrenderConfig cfg;
        memset(&cfg, 0, sizeof cfg);
        cfg.sample_rate = 48000;
        cfg.config_yaml_path = yaml;
        cfg.bridge_path = lib;
        cfg.codec = thd ? "truehd" : "eac3";
        cfg.osc_enabled = 0; // Follow render.osc / osc_bind / osc_rx_port in binaural-stage.yaml

        orender_overlay_set_enabled(0);
        s->renderer = orender_create(&cfg);
        if (!s->renderer || orender_set_option(s->renderer, "decode_thread", "off")) {
            if (s->renderer) orender_destroy(s->renderer);
            free(s);
            s = NULL;
        }
    } else {
        free(s);
        s = NULL;
    }
    if (yaml) (*env)->ReleaseStringUTFChars(env, config, yaml);
    if (lib) (*env)->ReleaseStringUTFChars(env, bridge, lib);
    return (jlong)(intptr_t)s;
}

JNIEXPORT void JNICALL JNI_FN(nativeSetBass)(JNIEnv *env, jclass cls, jlong ptr, jint bassDb) {
    (void)env;
    (void)cls;
    Session *s = (Session *)(intptr_t)ptr;
    if (!s) return;
    int clamped = bassDb < 0 ? 0 : (bassDb > 6 ? 6 : bassDb);
    atomic_store(&s->target_bass_db, clamped);
}

JNIEXPORT void JNICALL JNI_FN(nativeClose)(JNIEnv *env, jclass cls, jlong ptr) {
    (void)env;
    (void)cls;
    Session *s = (Session *)(intptr_t)ptr;
    if (s) {
        if (s->renderer) orender_destroy(s->renderer);
        free(s);
    }
}

JNIEXPORT jint JNICALL JNI_FN(nativeProcess)(
        JNIEnv *env, jclass cls, jlong ptr, jobject src, jint offset, jint size,
        jlong pts, jobject dst, jboolean reset, jlongArray info) {
    (void)cls;
    Session *s = (Session *)(intptr_t)ptr;
    if (!s || !src || !dst || !info) return -1;
    uint8_t *in = (uint8_t *)(*env)->GetDirectBufferAddress(env, src);
    int16_t *out = (int16_t *)(*env)->GetDirectBufferAddress(env, dst);
    int64_t src_cap = (*env)->GetDirectBufferCapacity(env, src);
    int64_t dst_cap = (*env)->GetDirectBufferCapacity(env, dst);
    if (!in || !out || size <= 0 || offset < 0 || (int64_t)size + offset > src_cap) return -1;

    if (reset) {
        orender_reset(s->renderer);
        s->bass.z1[0] = s->bass.z1[1] = 0.0;
        s->bass.z2[0] = s->bass.z2[1] = 0.0;
    }
    int want_bass = atomic_load(&s->target_bass_db);
    if (want_bass != s->bass.gain_db) bass_configure(&s->bass, want_bass);

    in += offset;
    int total = 0;
    int peak = 0;
    int obj_count = 0;
    int has_objs = 0;
    int64_t origin = pts;
    int64_t latency = 0;

    // Media3 groups TrueHD access units into one buffer. Feed each complete AU once.
    while (size > 0) {
        int len = size;
        if (s->thd) {
            if (size < 4) return -2;
            len = (((in[0] & 15) << 8) | in[1]) * 2;
            if (len < 4 || len > size) return -3;
        }
        uintptr_t frames = 0;
        uint32_t channels = 0;
        int64_t rendered = 0;
        int rc = orender_process(
            s->renderer, in, (size_t)len, pts + (int64_t)total * 1000000LL / 48000,
            s->samples, MAX_SAMPLES, &frames, &channels, &rendered);
        if (rc || (frames && channels != 2) || ((int64_t)total + (int64_t)frames) * 4 > dst_cap)
            return -4;

        if (frames) {
            if (!total) {
                int64_t pkt_pts = origin;
                if (orender_output_packet_pts(s->renderer, &pkt_pts) == 1) origin = pkt_pts;
            }
            int ho = orender_has_objects(s->renderer);
            if (ho > has_objs) has_objs = ho;
            int n = orender_object_count(s->renderer);
            if (n > obj_count) obj_count = n;
            latency = (int64_t)orender_output_latency_samples(s->renderer);

            for (size_t f = 0; f < frames; f++) {
                // Equal -6.02 dB base headroom on both ears prevents clipping on wide reflections.
                float l = bass_step(&s->bass, 0, 0.5f * s->samples[f * 2]);
                float r = bass_step(&s->bass, 1, 0.5f * s->samples[f * 2 + 1]);
                if (!isfinite(l) || !isfinite(r)) return -6;
                int sl = (int)lrintf(fmaxf(-1.0f, fminf(1.0f, l)) * 32767.0f);
                int sr = (int)lrintf(fmaxf(-1.0f, fminf(1.0f, r)) * 32767.0f);
                out[(total + (int)f) * 2] = (int16_t)sl;
                out[(total + (int)f) * 2 + 1] = (int16_t)sr;
                int al = sl < 0 ? -sl : sl;
                int ar = sr < 0 ? -sr : sr;
                if (al > peak) peak = al;
                if (ar > peak) peak = ar;
            }
            total += (int)frames;
        }
        in += len;
        size -= len;
    }

    jlong data[5] = { origin, latency, obj_count, has_objs, peak };
    (*env)->SetLongArrayRegion(env, info, 0, 5, data);
    return total;
}
