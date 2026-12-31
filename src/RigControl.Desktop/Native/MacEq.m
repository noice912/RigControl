// The Mac version's equaliser. It takes in the sound that apps send to the current output (a Core Audio process tap,
// macOS 14.2 and later), changes it and plays it on the same output. No driver and no recording: nothing is kept.
//
// It is native code because the audio callback must never wait for .NET's memory clean-up.
//
// The tap first only listens (the Mac's own sound goes on). The Mac's own sound is silenced only after real sound has
// arrived, because without the permission macOS hands out silence, and the Mac would then be mute. The tap and the
// joined device are private to this process: macOS removes them when it ends, however it ends.
#import <CoreAudio/CoreAudio.h>
#import <CoreAudio/CATapDescription.h>
#import <CoreAudio/AudioHardwareTapping.h>
#import <Foundation/Foundation.h>
#include <math.h>
#include <stdatomic.h>
#include <unistd.h>

#define BANDS 10
#define CHANNELS 8
#define API __attribute__((visibility("default")))

enum { OFF = 0, WAITING = 1, ON = 2, FAILED = 3 };

typedef struct { double b0, b1, b2, a1, a2; } Biquad;
typedef struct { Biquad band[BANDS]; double level; } Curve;
typedef struct { double z1, z2; } Memory;

static const double kHz[BANDS] = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };

static void MakeCurve(Curve *c, const double *gains, double rate) {
    for (int i = 0; i < BANDS; i++) {
        // Peaking filter, one octave wide (Q 1.41).
        double g = fmax(-12, fmin(12, isfinite(gains[i]) ? gains[i] : 0));
        if (g == 0 || kHz[i] >= rate * 0.49) { c->band[i] = (Biquad){ 1, 0, 0, 0, 0 }; continue; }
        double a = pow(10, g / 40), w = 2 * M_PI * kHz[i] / rate, alpha = sin(w) / (2 * 1.41), a0 = 1 + alpha / a;
        c->band[i] = (Biquad){ (1 + alpha * a) / a0, -2 * cos(w) / a0, (1 - alpha * a) / a0, -2 * cos(w) / a0, (1 - alpha / a) / a0 };
    }
    // Turned down by the highest point of the curve, so raised bands cannot distort.
    double most = 1;
    for (double f = 20; f < rate * 0.49 && f < 20000; f *= 1.03) {
        double w = 2 * M_PI * f / rate, c1 = cos(w), s1 = sin(w), c2 = cos(2 * w), s2 = sin(2 * w), p = 1;
        for (int i = 0; i < BANDS; i++) {
            Biquad q = c->band[i];
            double nr = q.b0 + q.b1 * c1 + q.b2 * c2, ni = q.b1 * s1 + q.b2 * s2, dr = 1 + q.a1 * c1 + q.a2 * c2, di = q.a1 * s1 + q.a2 * s2;
            p *= (nr * nr + ni * ni) / (dr * dr + di * di);
        }
        most = fmax(most, sqrt(p));
    }
    c->level = 1 / most;
}

static inline float Step(const Curve *c, Memory *m, double x) {
    x *= c->level;
    for (int i = 0; i < BANDS; i++) {
        const Biquad *q = &c->band[i];
        double y = q->b0 * x + m[i].z1;
        m[i].z1 = q->b1 * x - q->a1 * y + m[i].z2;
        m[i].z2 = q->b2 * x - q->a2 * y;
        x = y;
    }
    return (float)fmax(-1, fmin(1, x));
}

// ---- shared with the audio callback; everything else belongs to the queue ----
static Curve gCurve;                       // the callback's own copy
static _Atomic(Curve *) gNext;             // a new curve on its way to the callback
static _Atomic(Curve *) gUsed;             // handed back, to be freed outside the callback
static Memory gMemory[CHANNELS][BANDS];
static double gFade;
static atomic_int gState, gError;
static atomic_bool gHeard;

static dispatch_queue_t gQueue;
static double gGains[BANDS], gRate;
static AudioObjectID gTap, gJoined, gOutput;
static AudioDeviceIOProcID gProc;
static bool gWanted, gSilencing, gListening;
static int gRound;

static AudioObjectPropertyAddress At(AudioObjectPropertySelector s, AudioObjectPropertyScope scope) {
    return (AudioObjectPropertyAddress){ s, scope, kAudioObjectPropertyElementMain };
}

static OSStatus OnAudio(AudioObjectID dev, const AudioTimeStamp *now, const AudioBufferList *in, const AudioTimeStamp *inTime,
                        AudioBufferList *out, const AudioTimeStamp *outTime, void *silencing) {
    for (UInt32 b = 0; b < out->mNumberBuffers; b++) memset(out->mBuffers[b].mData, 0, out->mBuffers[b].mDataByteSize);
    if (in->mNumberBuffers == 0) return 0;
    const AudioBuffer *tap = &in->mBuffers[in->mNumberBuffers - 1]; // the tap comes after the device's own inputs
    const float *x = tap->mData;
    UInt32 tc = tap->mNumberChannels;
    if (!x || tc == 0) return 0;
    UInt32 frames = tap->mDataByteSize / (tc * sizeof(float));

    if (!silencing) {
        if (!atomic_load(&gHeard)) for (UInt32 i = 0; i < frames * tc; i++) if (x[i] != 0) { atomic_store(&gHeard, true); break; }
        return 0;
    }
    if (atomic_load(&gUsed) == NULL) {
        Curve *next = atomic_exchange(&gNext, NULL);
        if (next) { gCurve = *next; atomic_store(&gUsed, next); }
    }
    double fade = gFade;
    UInt32 done = 0;
    for (UInt32 b = 0; b < out->mNumberBuffers; b++) {
        float *y = out->mBuffers[b].mData;
        UInt32 oc = out->mBuffers[b].mNumberChannels;
        if (!y || oc == 0) continue;
        UInt32 n = out->mBuffers[b].mDataByteSize / (oc * sizeof(float));
        if (n > frames) n = frames;
        for (UInt32 c = 0; c < oc && done < tc && done < CHANNELS; c++, done++) {
            double f = fade;
            for (UInt32 i = 0; i < n; i++) {
                y[i * oc + c] = Step(&gCurve, gMemory[done], x[i * tc + done]) * (float)f;
                if (f < 1) f = fmin(1, f + 0.0005);
            }
            gFade = f;
        }
    }
    return 0;
}

static void Drop(void) {
    if (gProc) { AudioDeviceStop(gJoined, gProc); AudioDeviceDestroyIOProcID(gJoined, gProc); gProc = NULL; }
    if (gJoined) { AudioHardwareDestroyAggregateDevice(gJoined); gJoined = 0; }
    if (gTap) { if (@available(macOS 14.2, *)) AudioHardwareDestroyProcessTap(gTap); gTap = 0; }
}

static void Hand(void) {
    free(atomic_exchange(&gUsed, NULL));
    Curve *c = malloc(sizeof *c);
    MakeCurve(c, gGains, gRate > 0 ? gRate : 48000);
    free(atomic_exchange(&gNext, c));
}

static void Fail(OSStatus e) { Drop(); atomic_store(&gError, e ? e : -1); atomic_store(&gState, FAILED); }

static void Build(void);
static void Again(double seconds) {
    int round = ++gRound;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(seconds * NSEC_PER_SEC)), gQueue, ^{ if (round == gRound && gWanted) Build(); });
}

static OSStatus Changed(AudioObjectID o, UInt32 n, const AudioObjectPropertyAddress *a, void *u) {
    dispatch_async(gQueue, ^{ if (gWanted) Again(0.4); });
    return 0;
}

static void Follow(AudioObjectID device) {
    AudioObjectPropertyAddress rate = At(kAudioDevicePropertyNominalSampleRate, kAudioObjectPropertyScopeGlobal);
    if (gOutput == device) return;
    if (gOutput) AudioObjectRemovePropertyListener(gOutput, &rate, Changed, NULL);
    gOutput = device;
    if (gOutput) AudioObjectAddPropertyListener(gOutput, &rate, Changed, NULL);
}

static void Check(int round) {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 200 * NSEC_PER_MSEC), gQueue, ^{
        if (round != gRound || !gWanted || gSilencing) return;
        if (!atomic_load(&gHeard)) return Check(round);
        gSilencing = true; // proven: macOS really passes the sound on
        Build();
    });
}

static void Build(void) {
    int round = ++gRound;
    Drop();
    if (@available(macOS 14.2, *)) {
        AudioObjectID device = 0, me = 0;
        UInt32 size = sizeof device;
        AudioObjectPropertyAddress a = At(kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal);
        OSStatus e = AudioObjectGetPropertyData(kAudioObjectSystemObject, &a, 0, NULL, &size, &device);
        if (e || !device) return Fail(e);
        Follow(device);

        CFStringRef uidRef = NULL;
        size = sizeof uidRef; a = At(kAudioDevicePropertyDeviceUID, kAudioObjectPropertyScopeGlobal);
        e = AudioObjectGetPropertyData(device, &a, 0, NULL, &size, &uidRef);
        if (e || !uidRef) return Fail(e);
        NSString *uid = CFBridgingRelease(uidRef);

        // Without this process, or it would hear itself.
        pid_t pid = getpid();
        size = sizeof me; a = At(kAudioHardwarePropertyTranslatePIDToProcessObject, kAudioObjectPropertyScopeGlobal);
        e = AudioObjectGetPropertyData(kAudioObjectSystemObject, &a, sizeof pid, &pid, &size, &me);
        if (e || !me) return Fail(e);

        CATapDescription *d = [[CATapDescription alloc] initExcludingProcesses:@[ @(me) ] andDeviceUID:uid withStream:0];
        d.name = @"RigControl equaliser"; d.privateTap = YES;
        d.muteBehavior = gSilencing ? CATapMutedWhenTapped : CATapUnmuted;
        if ((e = AudioHardwareCreateProcessTap(d, &gTap))) return Fail(e);

        NSDictionary *joined = @{
            @kAudioAggregateDeviceNameKey: @"RigControl equaliser",
            @kAudioAggregateDeviceUIDKey: [@"io.github.rigcontrol.eq." stringByAppendingString:NSUUID.UUID.UUIDString],
            @kAudioAggregateDeviceIsPrivateKey: @YES,
            @kAudioAggregateDeviceMainSubDeviceKey: uid,
            // No inputs: the output's own microphone, if it has one, stays closed.
            @kAudioAggregateDeviceSubDeviceListKey: @[ @{ @kAudioSubDeviceUIDKey: uid, @kAudioSubDeviceInputChannelsKey: @0 } ],
            @kAudioAggregateDeviceTapListKey: @[ @{ @kAudioSubTapUIDKey: d.UUID.UUIDString, @kAudioSubTapDriftCompensationKey: @YES } ],
        };
        if ((e = AudioHardwareCreateAggregateDevice((__bridge CFDictionaryRef)joined, &gJoined))) return Fail(e);

        size = sizeof gRate; a = At(kAudioDevicePropertyNominalSampleRate, kAudioObjectPropertyScopeGlobal);
        if ((e = AudioObjectGetPropertyData(gJoined, &a, 0, NULL, &size, &gRate))) return Fail(e);
        // The callback is stopped, so its own things may be written here.
        Hand();
        MakeCurve(&gCurve, gGains, gRate);
        memset(gMemory, 0, sizeof gMemory); gFade = 0;
        atomic_store(&gHeard, false);

        if ((e = AudioDeviceCreateIOProcID(gJoined, OnAudio, gSilencing ? &gFade : NULL, &gProc))) return Fail(e);

        // Belt and braces: every input stream but the tap is switched off before anything starts.
        size = 0; a = At(kAudioDevicePropertyStreams, kAudioObjectPropertyScopeInput);
        if ((e = AudioObjectGetPropertyDataSize(gJoined, &a, 0, NULL, &size))) return Fail(e);
        UInt32 streams = size / sizeof(AudioStreamID);
        if (streams == 0) return Fail(-2);
        if (streams > 1) {
            UInt32 bytes = (UInt32)(offsetof(AudioHardwareIOProcStreamUsage, mStreamIsOn) + streams * sizeof(UInt32));
            AudioHardwareIOProcStreamUsage *use = calloc(1, bytes);
            use->mIOProc = (void *)gProc; use->mNumberStreams = streams; use->mStreamIsOn[streams - 1] = 1;
            a = At(kAudioDevicePropertyIOProcStreamUsage, kAudioObjectPropertyScopeInput);
            e = AudioObjectSetPropertyData(gJoined, &a, 0, NULL, bytes, use);
            free(use);
            if (e) return Fail(e);
        }
        if ((e = AudioDeviceStart(gJoined, gProc))) return Fail(e);
        atomic_store(&gError, 0);
        atomic_store(&gState, gSilencing ? ON : WAITING);
        if (!gSilencing) Check(round);
    } else Fail(-3);
}

API int rc_eq_supported(void) { if (@available(macOS 14.2, *)) return 1; return 0; }
API int rc_eq_state(void) { return atomic_load(&gState); }
API int rc_eq_error(void) { return atomic_load(&gError); }

/// Returns at once; the work happens on a queue. Called by one thread at a time.
API void rc_eq_start(const double *gains) {
    static dispatch_once_t once;
    dispatch_once(&once, ^{ gQueue = dispatch_queue_create("io.github.rigcontrol.eq", DISPATCH_QUEUE_SERIAL); });
    Curve g; memcpy(&g, gains, sizeof gGains);
    dispatch_async(gQueue, ^{
        memcpy(gGains, &g, sizeof gGains);
        if (gWanted && atomic_load(&gState) != FAILED) return Hand();
        gWanted = true; gSilencing = false;
        if (!gListening) {
            AudioObjectPropertyAddress a = At(kAudioHardwarePropertyDefaultOutputDevice, kAudioObjectPropertyScopeGlobal);
            gListening = AudioObjectAddPropertyListener(kAudioObjectSystemObject, &a, Changed, NULL) == 0;
        }
        atomic_store(&gState, WAITING);
        Build();
    });
}

/// Waits until the Mac's own sound is back.
API void rc_eq_stop(void) {
    if (!gQueue) return;
    dispatch_sync(gQueue, ^{ gWanted = false; gRound++; Drop(); Follow(0); atomic_store(&gState, OFF); });
}

/// For the tests: the same filters on a block of sound, without any device.
API void rc_eq_process(float *samples, int frames, int channels, double rate, const double *gains) {
    Curve c; Memory m[CHANNELS][BANDS] = { 0 };
    if (channels < 1 || channels > CHANNELS) return;
    MakeCurve(&c, gains, rate);
    for (int i = 0; i < frames; i++) for (int k = 0; k < channels; k++) samples[i * channels + k] = Step(&c, m[k], samples[i * channels + k]);
}
