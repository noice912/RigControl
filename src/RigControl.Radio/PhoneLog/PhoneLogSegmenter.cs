using RigControl.Radio.Audio;

namespace RigControl.Radio.PhoneLog;

/// <summary>
/// Cuts a stream of 16 kHz mono sound into pieces to turn into words: a piece ends at a pause (0.8 s of quiet) or,
/// when there is no pause, after 28 s at the quietest moment of its last 4 s (the speech helper takes at most 30 s).
/// Quiet stretches are not kept. Not safe to call from two threads at once.
/// </summary>
internal sealed class PhoneLogSegmenter
{
    private const int Rate = RadioAudio.SampleRate;
    private const int Frame = 480;                 // 30 ms
    private const float Floor = 0.00002f;          // RMS; what the PC plays is exactly 0 when nothing plays
    private const int PauseFrames = 27;            // 0.8 s
    private const int PauseMs = 800;
    private const int MaxSamples = 28 * Rate;
    private const int PreRoll = Rate * 3 / 10;     // 0.3 s kept from before the first loud frame
    private const int MinLoudFrames = 10;          // 0.3 s that wasn't quiet, or it was only a click

    private readonly Action<float[]> _emit;
    private readonly Func<long> _clockMs;
    private readonly List<float> _piece = new(MaxSamples + Rate);
    private readonly List<float> _pending = new(Frame * 2);
    private readonly Queue<float> _before = new(PreRoll + Frame);
    private readonly List<float> _frameLevels = new();
    private float _reference;                      // the loudest recent 30 ms, fading over about a minute
    private int _quietFrames;
    private int _loudFrames;
    private long _lastSound;

    public PhoneLogSegmenter(Action<float[]> emit, Func<long>? clockMs = null)
    {
        _emit = emit;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _lastSound = _clockMs();
    }

    /// <summary>Quiet is measured against the recent loudness, because a low PC volume makes everything quiet.</summary>
    private float QuietBelow => Math.Max(Floor, _reference * 0.04f);

    public void Add(ReadOnlySpan<float> samples)
    {
        _lastSound = _clockMs();
        foreach (var s in samples) _pending.Add(s);
        var at = 0;
        while (_pending.Count - at >= Frame)
        {
            double sum = 0;
            for (var i = 0; i < Frame; i++) { var s = _pending[at + i]; sum += s * s; }
            var level = (float)Math.Sqrt(sum / Frame);
            _reference = Math.Max(level, _reference * 0.9996f);
            var loud = level >= QuietBelow;

            if (_piece.Count == 0 && !loud)
            {
                for (var i = 0; i < Frame; i++) _before.Enqueue(_pending[at + i]);
                while (_before.Count > PreRoll) _before.Dequeue();
            }
            else
            {
                if (_piece.Count == 0) { _piece.AddRange(_before); _before.Clear(); _frameLevels.Clear(); }
                for (var i = 0; i < Frame; i++) _piece.Add(_pending[at + i]);
                _frameLevels.Add(level);
                if (loud) { _loudFrames++; _quietFrames = 0; } else _quietFrames++;
                if (_quietFrames >= PauseFrames) Finish();
                else if (_piece.Count >= MaxSamples) CutAtQuietest();
            }
            at += Frame;
        }
        _pending.RemoveRange(0, at);
    }

    /// <summary>Called on a timer: when the PC plays nothing, no sound arrives at all, so the pause is seen here.</summary>
    public void Tick()
    {
        if (_piece.Count > 0 && _clockMs() - _lastSound > PauseMs) Finish();
    }

    private void Finish()
    {
        if (_loudFrames >= MinLoudFrames) _emit(_piece.ToArray());
        _piece.Clear();
        _frameLevels.Clear();
        _quietFrames = 0;
        _loudFrames = 0;
    }

    private void CutAtQuietest()
    {
        var frames = _frameLevels.Count;
        var from = Math.Max(0, frames - 133); // the last 4 s
        var best = from;
        for (var i = from; i < frames; i++) if (_frameLevels[i] < _frameLevels[best]) best = i;
        var keepFrom = Math.Min(_piece.Count, _piece.Count - (frames - best) * Frame);
        if (keepFrom < Rate * 10) { keepFrom = _piece.Count; best = frames; } // nothing sensible found: cut here
        _emit(_piece.GetRange(0, keepFrom).ToArray());
        var rest = _piece.GetRange(keepFrom, _piece.Count - keepFrom);
        var restLevels = _frameLevels.GetRange(best, frames - best);
        _piece.Clear();
        _piece.AddRange(rest);
        _frameLevels.Clear();
        _frameLevels.AddRange(restLevels);
        _loudFrames = restLevels.Count(l => l >= QuietBelow);
        _quietFrames = 0;
    }
}
