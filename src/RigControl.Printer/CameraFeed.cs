using System.Diagnostics;
using System.Net;
using RigControl.Core.Logging;

namespace RigControl.Printer;

/// <summary>One picture from the printer's camera, as a JPEG.</summary>
internal sealed record CameraPicture(byte[] Jpeg, DateTimeOffset At);

/// <summary>Turns the camera's video into pictures. The real one runs ffmpeg; tests bring their own.</summary>
internal interface IVideoDecoder
{
    /// <summary>
    /// Starts decoding. Returns the stream the H.264 video is written into; <paramref name="large"/> and
    /// <paramref name="small"/> are called with each finished picture. Disposing what is returned ends the decoding.
    /// </summary>
    IVideoDecoding Start(Action<byte[]> large, Action<byte[]> small);
}

internal interface IVideoDecoding : IAsyncDisposable
{
    Stream Input { get; }

    /// <summary>Ends when the decoder has stopped by itself.</summary>
    Task Ended { get; }
}

/// <summary>
/// Decodes with the ffmpeg that comes with RigControl: plain H.264 in on its standard input, JPEG pictures out. For
/// this PC's screen: the camera's own full size, several times a second, on its standard output. For a linked
/// phone: 1280 wide, twice a second, on its error output (which is otherwise silenced). ffmpeg gets no address, no
/// name and no access code: only the video bytes.
/// </summary>
internal sealed class FfmpegVideoDecoder : IVideoDecoder
{
    /// <summary>Pictures a second for this PC's screen.</summary>
    public const int ScreenPerSecond = 8;

    /// <summary>The width of the picture made for a phone; it travels in a few link frames (see LinkMessages.MaxPictureParts).</summary>
    public const int PhoneWidth = 1280;
    private readonly string _exe;

    public FfmpegVideoDecoder(string exe) => _exe = exe;

    internal static IReadOnlyList<string> Arguments() => new[]
    {
        "-hide_banner", "-loglevel", "quiet", "-nostats", "-nostdin",
        "-fflags", "nobuffer", "-flags", "low_delay", "-probesize", "65536", "-analyzeduration", "0",
        "-f", "h264", "-i", "pipe:0",
        // The screen's picture is not scaled: every pixel the camera has. 2 is close to the best a JPEG gets.
        "-an", "-vf", $"fps={ScreenPerSecond}", "-q:v", "2", "-f", "image2pipe", "-c:v", "mjpeg", "pipe:1",
        "-an", "-vf", $"fps=2,scale='min({PhoneWidth},iw)':-2", "-q:v", "5", "-f", "image2pipe", "-c:v", "mjpeg", "pipe:2",
    };

    public IVideoDecoding Start(Action<byte[]> large, Action<byte[]> small)
    {
        var start = new ProcessStartInfo(_exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_exe)!,
        };
        foreach (var a in Arguments()) start.ArgumentList.Add(a);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new CameraException("The video decoder could not be started.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new CameraException("The video decoder could not be started.", ex);
        }
        return new Decoding(process, large, small);
    }

    private sealed class Decoding : IVideoDecoding
    {
        private readonly Process _process;
        private readonly Task _pumps;

        public Decoding(Process process, Action<byte[]> large, Action<byte[]> small)
        {
            _process = process;
            _pumps = Task.WhenAll(Pump(process.StandardOutput.BaseStream, large), Pump(process.StandardError.BaseStream, small));
        }

        public Stream Input => _process.StandardInput.BaseStream;

        public Task Ended => _pumps;

        private static async Task Pump(Stream from, Action<byte[]> picture)
        {
            var splitter = new JpegSplitter();
            var buffer = new byte[64 * 1024];
            try
            {
                int read;
                while ((read = await from.ReadAsync(buffer).ConfigureAwait(false)) > 0) splitter.Add(buffer.AsSpan(0, read), picture);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The decoder was closed.
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { _process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* already gone */ }
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already gone
            }
            try { await _pumps.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (TimeoutException) { /* let it go */ }
            _process.Dispose();
        }
    }
}

/// <summary>
/// The printer's live view, kept only while somebody looks: the first request for a picture starts the camera and
/// the decoder, and both stop again a little after the last request. So nothing is read from the camera, and no
/// decoder runs, while no page and no phone shows it.
/// </summary>
internal sealed class CameraFeed : IAsyncDisposable
{
    /// <summary>How long after the last request the camera keeps running.</summary>
    public static readonly TimeSpan IdleStop = TimeSpan.FromSeconds(15);

    /// <summary>After a failure, how long until the next try.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(6);

    /// <summary>A picture older than this is no longer shown as the live view.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(10);

    private readonly IPrinterCamera _camera;
    private readonly Func<IVideoDecoder?> _decoder;
    private readonly Func<DateTimeOffset> _now;
    private readonly ILog _log;
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;     // guarded by _gate
    private Task? _run;                         // guarded by _gate
    private DateTimeOffset _wanted;             // guarded by _gate
    private DateTimeOffset _failedAt;           // guarded by _gate
    private CameraPicture? _large;              // guarded by _gate
    private CameraPicture? _small;              // guarded by _gate
    private string? _problem;                   // guarded by _gate

    public CameraFeed(IPrinterCamera camera, Func<IVideoDecoder?> decoder, Func<DateTimeOffset> now, ILog log)
    {
        _camera = camera;
        _decoder = decoder;
        _now = now;
        _log = log;
    }

    public bool Running
    {
        get { lock (_gate) return _run is { IsCompleted: false }; }
    }

    /// <summary>
    /// The newest picture, starting the camera when it is not running. Null with <paramref name="problem"/> null
    /// means "started, the first picture is on its way".
    /// </summary>
    public CameraPicture? Latest(IPAddress address, string fingerprint, string accessCode, string path, bool small, out string? problem)
    {
        lock (_gate)
        {
            var now = _now();
            _wanted = now;
            if (_run is null or { IsCompleted: true })
            {
                if (_problem is null || now - _failedAt >= RetryAfter)
                {
                    _problem = null;
                    _large = _small = null;
                    _stop = new CancellationTokenSource();
                    var stop = _stop;
                    _run = Task.Run(() => RunAsync(address, fingerprint, accessCode, path, stop.Token));
                }
            }
            problem = _problem;
            var picture = small ? _small : _large;
            return picture is not null && now - picture.At <= FreshFor ? picture : null;
        }
    }

    private async Task RunAsync(IPAddress address, string fingerprint, string accessCode, string path, CancellationToken ct)
    {
        try
        {
            var decoder = _decoder() ?? throw new CameraException("This copy of RigControl has no video decoder (ffmpeg), so the camera cannot be shown.");
            await using var decoding = decoder.Start(
                jpeg => { lock (_gate) _large = new CameraPicture(jpeg, _now()); },
                jpeg => { lock (_gate) _small = new CameraPicture(jpeg, _now()); });
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stream = _camera.StreamAsync(address, fingerprint, accessCode, path, decoding.Input, idle.Token);
            try
            {
                _log.Info("3D printer: camera view started.");
                while (true)
                {
                    var done = await Task.WhenAny(stream, decoding.Ended, Task.Delay(TimeSpan.FromSeconds(1), ct)).ConfigureAwait(false);
                    if (done == stream)
                    {
                        await stream.ConfigureAwait(false);
                        throw new CameraException("The printer's camera stopped sending.");
                    }
                    if (done == decoding.Ended)
                    {
                        idle.Cancel();
                        try { await stream.ConfigureAwait(false); } catch (Exception ex) when (ex is OperationCanceledException or CameraException or IOException or ObjectDisposedException) { /* ended with the decoder */ }
                        throw new CameraException("The video decoder stopped. The camera view starts again by itself.");
                    }
                    ct.ThrowIfCancellationRequested();
                    bool unwanted;
                    lock (_gate) unwanted = _now() - _wanted > IdleStop;
                    if (unwanted)
                    {
                        idle.Cancel();
                        try { await stream.ConfigureAwait(false); } catch (Exception ex) when (ex is OperationCanceledException or CameraException or IOException or ObjectDisposedException) { /* stopped on purpose */ }
                        _log.Info("3D printer: camera view stopped (nobody is looking).");
                        return;
                    }
                }
            }
            finally
            {
                // Whatever way the view ends (stopped from outside too), the camera is told to stop and this waits
                // until it has let go of the printer: "stopped" means its connection is closed, and nothing is still
                // writing into the decoder when that is closed next. Its own failure was already reported above.
                idle.Cancel();
                try { await stream.ConfigureAwait(false); } catch (Exception) { /* ended, one way or the other */ }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped: the printer was forgotten, or RigControl is closing.
        }
        catch (CameraException ex)
        {
            Fail(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Fail("The camera view stopped unexpectedly. It starts again by itself.");
            _log.Warn("3D printer: the camera view stopped unexpectedly.", ex);
        }
    }

    private void Fail(string message)
    {
        bool first;
        lock (_gate)
        {
            first = _problem != message;
            _problem = message;
            _failedAt = _now();
            _large = _small = null;
        }
        if (first) _log.Info("3D printer: camera view: " + message);
    }

    /// <summary>Stops the camera at once (the printer was forgotten or paired again).</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? stop;
        Task? run;
        lock (_gate)
        {
            stop = _stop;
            run = _run;
            _stop = null;
            _run = null;
            _problem = null;
            _large = _small = null;
        }
        if (stop is null) return;
        stop.Cancel();
        if (run is not null)
        {
            try { await run.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { /* let it end by itself */ }
        }
        stop.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
