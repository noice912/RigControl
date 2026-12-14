using RigControl.Core.Logging;
using RigControl.Radio.Speech;

namespace RigControl.Radio.PhoneLog;

/// <summary>
/// Makes sure the speech models the phone text log's helper loads are on this PC (downloaded once, checked against
/// their pinned SHA-256; the helper checks them again when it loads them).
/// </summary>
public static class PhoneLogModels
{
    /// <param name="processor">The model the helper uses on the processor: without it nothing works, so a failure is thrown.</param>
    /// <param name="graphics">The larger model for the graphics card; null when this PC has none that can run it.</param>
    /// <returns>True when the larger model is there, so the graphics card can be tried.</returns>
    public static async Task<bool> PrepareAsync(SpeechModel processor, SpeechModel? graphics, IProgress<string> progress, ILog log, CancellationToken ct)
    {
        await EnsureAsync(processor, progress, ct).ConfigureAwait(false);
        if (graphics is null) return false;
        try
        {
            await EnsureAsync(graphics, progress, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Warn("Phone text log: the larger speech model could not be fetched (" + ex.Message + "); using the processor's.");
            return false;
        }
    }

    private static async Task EnsureAsync(SpeechModel model, IProgress<string> progress, CancellationToken ct)
    {
        if (model.MatchesOnDisk()) return;
        var mb = Math.Max(1, model.Spec.Size / (1024 * 1024));
        progress.Report($"Downloading the speech model ({mb} MB)...");
        var last = -1;
        var percent = new Percent(p =>
        {
            var whole = (int)(p * 100);
            if (whole == last) return;
            last = whole;
            progress.Report($"Downloading the speech model ({whole} % of {mb} MB)...");
        });
        // A file of the right size that doesn't match is replaced (never deleted first).
        await model.DownloadAsync(percent, ct, force: model.IsDownloaded).ConfigureAwait(false);
    }

    private sealed class Percent(Action<double> to) : IProgress<double>
    {
        public void Report(double value) => to(value);
    }
}
