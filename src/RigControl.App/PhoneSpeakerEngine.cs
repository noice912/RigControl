using NAudio.CoreAudioApi;
using RigControl.Capture.PhoneSpeaker;
using Windows.Devices.Enumeration;
using Windows.Foundation.Metadata;
using Windows.Media.Audio;

namespace RigControl.App;

/// <summary>
/// The phone speaker through Windows' own feature for it (AudioPlaybackConnection, Windows 10 version 2004 and newer):
/// Windows' Bluetooth plays a paired phone's sound on the default output. The sound never passes through RigControl.
/// Only devices Windows already lists as paired sound sources are offered; nothing is searched for or paired here.
/// Checked on Windows 11 both as a normal and as an elevated program.
/// </summary>
internal sealed class WindowsPhoneSpeakerEngine : IPhoneSpeakerEngine
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);
    private const int CacheMs = 3000;

    private readonly Func<string?> _defaultOutputName;
    private readonly object _gate = new();
    private IReadOnlyList<SpeakerPhone>? _phones;
    private long _phonesAt;
    private string? _output;
    private long? _outputAt;

    /// <param name="defaultOutputName">Reads the name of Windows' default sound output; left out, Windows is asked.</param>
    public WindowsPhoneSpeakerEngine(Func<string?>? defaultOutputName = null)
    {
        _defaultOutputName = defaultOutputName ?? WindowsDefaultOutputName;
        try
        {
            Unavailable = ApiInformation.IsTypePresent("Windows.Media.Audio.AudioPlaybackConnection")
                ? null
                : "Playing a phone's sound needs Windows 10 version 2004 or newer.";
        }
        catch
        {
            Unavailable = "Playing a phone's sound needs Windows 10 version 2004 or newer.";
        }
    }

    public string? Unavailable { get; }

    /// <summary>Asked about once a second while switched on, so the answer is kept for a few seconds.</summary>
    public IReadOnlyList<SpeakerPhone> Phones()
    {
        lock (_gate)
        {
            if (_phones is not null && Environment.TickCount64 - _phonesAt < CacheMs) return _phones;
        }
        var find = DeviceInformation.FindAllAsync(AudioPlaybackConnection.GetDeviceSelector()).AsTask();
        if (!find.Wait(ListTimeout)) throw new TimeoutException("Windows did not answer in time.");
        var phones = find.Result
            .Where(d => d.IsEnabled)
            .Select(d => new SpeakerPhone(d.Id, string.IsNullOrWhiteSpace(d.Name) ? "Phone" : d.Name.Trim()))
            .ToList();
        lock (_gate)
        {
            _phones = phones;
            _phonesAt = Environment.TickCount64;
        }
        return phones;
    }

    public string? DefaultOutputName()
    {
        lock (_gate)
        {
            if (_outputAt is { } at && Environment.TickCount64 - at < CacheMs) return _output;
        }
        string? name;
        try { name = _defaultOutputName(); }
        catch { name = null; }
        lock (_gate)
        {
            _output = name;
            _outputAt = Environment.TickCount64;
        }
        return name;
    }

    private static string? WindowsDefaultOutputName()
    {
        using var devices = new MMDeviceEnumerator();
        if (!devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) return null;
        using var output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return output.FriendlyName;
    }

    public IPhoneSpeakerSession Start(SpeakerPhone phone)
    {
        var connection = AudioPlaybackConnection.TryCreateFromId(phone.Id)
            ?? throw new InvalidOperationException("Windows no longer offers this phone as a sound source");
        try
        {
            if (!connection.StartAsync().AsTask().Wait(StartTimeout)) throw new TimeoutException("Windows did not answer in time");
        }
        catch
        {
            try { connection.Dispose(); } catch { /* already unusable */ }
            throw;
        }
        return new Session(connection);
    }

    private sealed class Session : IPhoneSpeakerSession
    {
        private readonly AudioPlaybackConnection _connection;
        private Task<AudioPlaybackConnectionOpenResult>? _opening;
        private int _disposed;

        public Session(AudioPlaybackConnection connection) => _connection = connection;

        public bool Connected
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                try { return _connection.State == AudioPlaybackConnectionState.Opened; }
                catch { return false; }
            }
        }

        /// <summary>One try at a time: a try that outlived its wait is waited for again, never started twice.</summary>
        public string? Connect()
        {
            if (Volatile.Read(ref _disposed) != 0) return "It was switched off.";
            var opening = _opening is { IsCompleted: false } pending ? pending : _opening = _connection.OpenAsync().AsTask();
            if (!opening.Wait(OpenTimeout)) return "The phone did not answer in time.";
            _opening = null;
            var result = opening.Result;
            return result.Status switch
            {
                AudioPlaybackConnectionOpenResultStatus.Success => null,
                AudioPlaybackConnectionOpenResultStatus.RequestTimedOut => "The phone did not answer.",
                AudioPlaybackConnectionOpenResultStatus.DeniedBySystem => "Windows refused the connection.",
                _ => result.ExtendedError?.Message is { Length: > 0 } text ? text.Trim() : "Windows could not open the connection.",
            };
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _connection.Dispose(); }
            catch { /* closing a link that is already gone */ }
        }
    }
}
