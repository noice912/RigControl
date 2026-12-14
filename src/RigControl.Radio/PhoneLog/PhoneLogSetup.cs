using System.Runtime.Versioning;
using RigControl.Core.Logging;
using RigControl.Radio.Speech;

namespace RigControl.Radio.PhoneLog;

/// <summary>Puts the phone text log together from its real parts for the Windows app.</summary>
public static class PhoneLogSetup
{
    /// <param name="dataDirectory">RigControl's data folder (the speech models are kept in its "radio" folder, shared with the in-game radio).</param>
    /// <param name="startHelper">Starts the speech helper WITHOUT administrator rights for (pipe name, use the processor, language); false when it couldn't.</param>
    [SupportedOSPlatform("windows")]
    public static PhoneLogModule ForWindows(string dataDirectory, ILog log, Func<string, bool, string, bool> startHelper)
    {
        var radio = Path.Combine(dataDirectory, "radio");
        var http = new Lazy<HttpClient>(() => new HttpClient { Timeout = TimeSpan.FromMinutes(30) });
        return new PhoneLogModule(
            new WasapiPhoneSound(),
            (language, preferGpu) => new SpeechHelperClient((pipe, cpu) => startHelper(pipe, cpu, language), log,
                cpuMarker: Path.Combine(radio, "phone-log-on-processor"), preferGpu: preferGpu, name: "Phone text log")
            {
                // A piece is up to 28 s of sound, and on the processor the helper works at low priority.
                ReplyTimeout = TimeSpan.FromSeconds(90),
            },
            (progress, ct) => PhoneLogModels.PrepareAsync(
                new SpeechModel(http.Value, radio, SpeechModelSpec.BaseQ5),
                // The larger model is only for a graphics card Windows can reach through Vulkan.
                HasVulkan() ? new SpeechModel(http.Value, radio, SpeechModelSpec.SmallQ5) : null,
                progress, log, ct),
            folder: PhoneLogWriter.DefaultFolder());
    }

    /// <summary>Whether Windows has a Vulkan loader (a file check only; the helper is what loads it).</summary>
    private static bool HasVulkan() => File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"));
}
