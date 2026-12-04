namespace Ensemble;

public sealed partial class Engine
{
    // An explicit delivery override takes precedence. Configured offerings use
    // their declared capability, and legacy unlisted routes learn from the
    // endpoint's response.
    private static readonly object streamGate = new();
    private static readonly Dictionary<string, (bool Streams, DateTimeOffset At)> observedStreams = new(StringComparer.Ordinal);
    private static readonly TimeSpan streamNegativeLifetime = TimeSpan.FromMinutes(10);

    internal static bool MayStream(Configuration config)
    {
        if (config.DisableStreaming)
        {
            return false;
        }
        if (config.Offering is not null)
        {
            return config.Features.Stream;
        }
        if (LookupModel(config.Vendor, config.Model, out var features))
        {
            return features.Stream;
        }
        lock (streamGate)
        {
            if (observedStreams.TryGetValue(StreamKey(config), out var record)
                && (!record.Streams && DateTimeOffset.UtcNow - record.At < streamNegativeLifetime))
            {
                return false;
            }
        }
        return true;
    }

    // Remember what a legacy unlisted route actually returned.
    internal static void RecordStream(Configuration config, bool streamed)
    {
        if (config.DisableStreaming || config.Offering is not null || LookupModel(config.Vendor, config.Model, out _))
        {
            return;
        }
        lock (streamGate)
        {
            observedStreams[StreamKey(config)] = (streamed, DateTimeOffset.UtcNow);
        }
    }

    // Surface belongs to the key because dialects use different request shapes.
    private static string StreamKey(Configuration config)
        => config.Vendor + "\0" + config.Surface + "\0" + config.BaseUrl.TrimEnd('/') + "\0"
            + config.Model;
}
