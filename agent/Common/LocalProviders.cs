using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Ensemble;

public sealed record LocalProviderModel(string Name, bool Stream);

public sealed record LocalProvider(string ID, string Label, string Address, string Surface,
    string WakeOnLanMac, int? WakeTimeoutSeconds, int? InferenceConcurrency,
    ImmutableArray<LocalProviderModel> Models);

public sealed record LocalProviderStatus(LocalProvider Provider, bool RestartRequired);

public sealed partial class GlobalSettings
{
    private const string LocalProvidersField = "local_providers";
    internal const string LocalProviderBinding = "gui-local-none";
    private const string LocalProviderEndpoint = "local";
    private ImmutableDictionary<string, int>? launchInferenceLimits;
    private readonly Dictionary<string, LocalProvider> activeLocalProviders = new(StringComparer.Ordinal);

    public partial void LoadLocalProviders();
    public partial bool LocalProviderSettingsEnabled();
    public partial ImmutableArray<LocalProviderStatus> LocalProviders();
    public partial LocalProviderStatus SaveLocalProvider(LocalProvider provider);
    private static partial ImmutableArray<LocalProvider> ReadLocalProviders(JsonObject document);
    private static partial LocalProvider ValidateLocalProvider(LocalProvider provider);
    private static partial byte[] LocalProviderDocument(IEnumerable<LocalProvider> providers);
    private partial LocalProviderStatus LocalProviderState(LocalProvider provider);
}
