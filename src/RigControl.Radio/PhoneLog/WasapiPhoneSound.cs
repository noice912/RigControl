using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using RigControl.Radio.Audio;

namespace RigControl.Radio.PhoneLog;

/// <summary>
/// Listens to what Windows' default sound output plays (WASAPI loopback: a copy of the sound, nothing is routed through
/// RigControl) and passes it on as 16 kHz mono only while the phone's own stream is audible. Windows shows a phone that
/// plays through this PC as a sound session named after its Bluetooth sound link ("... A2DP SNK"); that session's level
/// is the gate. Without such a session nothing is ever passed on. Other PC sound playing at the same moment as the
/// phone is part of the copy: Windows only offers the mix.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WasapiPhoneSound : IPhoneSound
{
    /// <summary>The part of the session name Windows gives a Bluetooth sound source playing on this PC.</summary>
    private const string PhoneSessionMark = "A2DP SNK";

    internal static bool IsPhoneSession(string? displayName) =>
        displayName is not null && displayName.Contains(PhoneSessionMark, StringComparison.OrdinalIgnoreCase);

    public IDisposable Open(PhoneSoundHandler onSound, Action<PhoneSoundState> onState) => new Listener(onSound, onState);

    private sealed class Listener : IDisposable
    {
        private const int CheckMs = 1000;                               // default output and the phone's session
        private const int LevelMs = 100;                                // how often the phone's level is read
        private const float AudibleAbove = 0.0005f;
        private const int OpenForMs = 1500;                             // stays open this long after the phone was last audible
        private const int HeldSamples = RadioAudio.SampleRate / 2;      // kept from just before the phone became audible

        private readonly PhoneSoundHandler _onSound;
        private readonly Action<PhoneSoundState> _onState;
        private readonly MMDeviceEnumerator _devices = new();
        private readonly object _gate = new();
        private readonly Timer _check;
        private readonly Timer _level;
        private readonly List<float> _held = new(HeldSamples * 2);
        private MMDevice? _device;
        private WasapiLoopbackCapture? _capture;
        private WasapiLoopbackCapture? _stopped;                        // set by Windows' own thread, without the gate
        private List<AudioSessionControl> _phone = new();
        private PhoneSoundState _state = new(null, false, null);
        private long _phoneHeardAt = long.MinValue / 2;
        private bool _closed;

        public Listener(PhoneSoundHandler onSound, Action<PhoneSoundState> onState)
        {
            _onSound = onSound;
            _onState = onState;
            _check = new Timer(_ => Check(), null, 0, CheckMs);
            _level = new Timer(_ => ReadLevel(), null, LevelMs, LevelMs);
        }

        /// <summary>Follows Windows' default output and looks for the phone's session on it.</summary>
        private void Check()
        {
            PhoneSoundState state;
            if (!Monitor.TryEnter(_gate)) return;
            try
            {
                if (_closed) return;
                string? problem = null;
                try
                {
                    MMDevice? now = null;
                    try { now = _devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
                    catch (Exception) { /* no output at all right now */ }
                    // Windows stopped the capture by itself (the output was unplugged or switched off): open afresh.
                    if (_capture is not null && ReferenceEquals(Volatile.Read(ref _stopped), _capture)) CloseCapture();
                    if (now is null)
                    {
                        CloseCapture();
                        problem = "This PC has no sound output right now. Waiting for one.";
                    }
                    else if (_device is not null && _capture is not null && now.ID == _device.ID)
                    {
                        now.Dispose();
                    }
                    else
                    {
                        CloseCapture();
                        _device = now;
                        StartCapture(now);
                    }
                    FindPhone();
                }
                catch (Exception ex)
                {
                    CloseCapture();
                    problem = "The PC's sound could not be listened to: " + ex.Message;
                }
                string? name = null;
                try { name = _device?.FriendlyName; } catch (Exception) { /* the output just went away */ }
                state = new PhoneSoundState(name, _phone.Count > 0, problem);
                if (state == _state) return;
                _state = state;
            }
            finally { Monitor.Exit(_gate); }
            _onState(state);
        }

        private void StartCapture(MMDevice device)
        {
            var capture = new WasapiLoopbackCapture(device);
            try
            {
                var format = capture.WaveFormat;
                var resampler = new MonoResampler(format.SampleRate, format.Channels);
                var block = Array.Empty<float>();
                var scratch = Array.Empty<float>();
                capture.DataAvailable += (_, e) =>
                {
                    var samples = ToFloats(e.Buffer, e.BytesRecorded, format, ref scratch);
                    if (samples == 0) return;
                    // At most two 16 kHz samples per frame in (the slowest output the resampler takes is 8 kHz).
                    var most = samples / format.Channels * 2 + 2;
                    if (block.Length < most) block = new float[most];
                    var made = resampler.Process(scratch.AsSpan(0, samples), block);
                    if (made > 0) Deliver(block.AsSpan(0, made));
                };
                // Only noted here, never the gate: closing the capture waits for this very thread to finish.
                capture.RecordingStopped += (_, _) => Volatile.Write(ref _stopped, capture);
                capture.StartRecording();
                _capture = capture;
            }
            catch
            {
                capture.Dispose();
                throw;
            }
        }

        /// <summary>The phone's sessions on the output being listened to. Call with the gate held.</summary>
        private void FindPhone()
        {
            var found = new List<AudioSessionControl>();
            if (_device is not null && _capture is not null)
            {
                var manager = _device.AudioSessionManager;
                manager.RefreshSessions();
                var sessions = manager.Sessions;
                for (var i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    string? name = null;
                    try { name = session.DisplayName; } catch (Exception) { /* the session just ended */ }
                    if (IsPhoneSession(name)) found.Add(session);
                    else session.Dispose();
                }
            }
            foreach (var old in _phone) old.Dispose();
            _phone = found;
        }

        private void ReadLevel()
        {
            if (!Monitor.TryEnter(_gate)) return;
            try
            {
                if (_closed) return;
                foreach (var session in _phone)
                {
                    try
                    {
                        if (session.AudioMeterInformation.MasterPeakValue <= AudibleAbove) continue;
                        Volatile.Write(ref _phoneHeardAt, Environment.TickCount64);
                        break;
                    }
                    catch (Exception) { /* the session ended: the next check drops it */ }
                }
            }
            finally { Monitor.Exit(_gate); }
        }

        /// <summary>
        /// Passes sound on while the phone is audible; while it is silent only the last half second is kept, to go out
        /// in front of the phone's next sound. Runs on the capture's own thread only.
        /// </summary>
        private void Deliver(ReadOnlySpan<float> block)
        {
            if (Environment.TickCount64 - Volatile.Read(ref _phoneHeardAt) <= OpenForMs)
            {
                if (_held.Count > 0)
                {
                    _held.AddRange(block);
                    _onSound(CollectionsMarshal.AsSpan(_held));
                    _held.Clear();
                }
                else _onSound(block);
            }
            else
            {
                _held.AddRange(block);
                if (_held.Count > HeldSamples) _held.RemoveRange(0, _held.Count - HeldSamples);
            }
        }

        private static int ToFloats(byte[] buffer, int bytes, WaveFormat format, ref float[] scratch)
        {
            var bits = format.BitsPerSample;
            if (bits is not (16 or 24 or 32)) return 0;
            var count = bytes / (bits / 8);
            if (scratch.Length < count) scratch = new float[count];
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                          || (format is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            if (bits == 32 && isFloat)
            {
                Buffer.BlockCopy(buffer, 0, scratch, 0, count * 4);
            }
            else if (bits == 32)
            {
                for (var i = 0; i < count; i++) scratch[i] = BitConverter.ToInt32(buffer, i * 4) / 2147483648f;
            }
            else if (bits == 16)
            {
                for (var i = 0; i < count; i++) scratch[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            }
            else
            {
                for (var i = 0; i < count; i++)
                    scratch[i] = ((buffer[i * 3] << 8 | buffer[i * 3 + 1] << 16 | buffer[i * 3 + 2] << 24) >> 8) / 8388608f;
            }
            return count;
        }

        /// <summary>Call with the gate held.</summary>
        private void CloseCapture()
        {
            var capture = _capture;
            _capture = null;
            if (capture is not null)
            {
                try { capture.StopRecording(); } catch (Exception) { /* closing anyway */ }
                try { capture.Dispose(); } catch (Exception) { /* closing anyway */ }
            }
            foreach (var session in _phone)
            {
                try { session.Dispose(); } catch (Exception) { /* closing anyway */ }
            }
            _phone = new List<AudioSessionControl>();
            try { _device?.Dispose(); } catch (Exception) { /* closing anyway */ }
            _device = null;
        }

        public void Dispose()
        {
            _check.Dispose();
            _level.Dispose();
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                CloseCapture();
            }
            _devices.Dispose();
        }
    }
}
