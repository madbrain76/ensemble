using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Ensemble;

public sealed partial class GlobalSettings
{
    private static readonly JsonSerializerOptions ProviderJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false
    };

    public partial void LoadLocalProviders()
    {
        lock (graphGate)
        {
            var root = RequireOwner();
            if (launchInferenceLimits is not null) throw new InvalidOperationException("Local providers are already loaded.");
            var saved = ReadLocalProviders(ReadDocument());
            var launchLimits = root.InferenceLimits();
            var binding = new ModelAuthentication(root, LocalProviderBinding);
            try
            {
                root.LoadModelConfiguration(LocalProviderDocument(saved));
                foreach (var provider in saved) activeLocalProviders.Add(provider.ID, provider);
                launchInferenceLimits = launchLimits;
            }
            catch
            {
                binding.Destroy();
                throw;
            }
        }
    }

    public partial ImmutableArray<LocalProviderStatus> LocalProviders()
    {
        lock (graphGate)
        {
            _ = RequireOwner();
            if (launchInferenceLimits is null) throw new InvalidOperationException("Local provider settings are unavailable.");
            return ReadLocalProviders(ReadDocument()).Select(LocalProviderState).ToImmutableArray();
        }
    }

    public partial bool LocalProviderSettingsEnabled()
    {
        lock (graphGate) return !destroyed && launchInferenceLimits is not null;
    }

    public partial LocalProviderStatus SaveLocalProvider(LocalProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (graphGate)
        {
            var root = RequireOwner();
            var startupLimits = launchInferenceLimits
                ?? throw new InvalidOperationException("Local provider settings are unavailable.");
            using var held = LockDocument();
            var document = ReadDocument();
            var saved = ReadLocalProviders(document);
            if (provider.ID == "")
            {
                provider = ValidateLocalProvider(provider with { ID = "local-" + Guid.NewGuid().ToString("N") });
                saved = saved.Add(provider);
            }
            else
            {
                provider = ValidateLocalProvider(provider);
                var previous = saved.SingleOrDefault(value => value.ID == provider.ID)
                    ?? throw new ArgumentException("The local provider is no longer configured.");
                var names = provider.Models.Select(model => model.Name).ToHashSet(StringComparer.Ordinal);
                if (previous.Models.Any(model => !names.Contains(model.Name)))
                    throw new ArgumentException("Keep existing model names so saved Agents can still resolve their selections.");
                saved = saved.Replace(previous, provider);
            }

            // Check the next launch against the external configuration and the
            // complete saved set before writing either an add or an edit.
            var definitions = ModelConfigurationDocument.Read(LocalProviderDocument(saved));
            var limits = startupLimits.ToBuilder();
            foreach (var endpoint in definitions.SelectMany(vendor => vendor.Endpoints))
            {
                if (endpoint.InferenceConcurrency is not int limit) continue;
                string origin = ModelEndpoint.ParseAddress(endpoint.Address).GetLeftPart(UriPartial.Authority);
                if (limits.TryGetValue(origin, out int existing) && existing != limit)
                    throw new ArgumentException("Providers on the same HTTP origin must use the same concurrency limit.");
                limits[origin] = limit;
            }
            document[LocalProvidersField] = JsonSerializer.SerializeToNode(saved, ProviderJson);
            // Existing routes may still have admitted work and saved Agents. New
            // providers can publish immediately with the same commit as the save.
            string newOrigin = ModelEndpoint.ParseAddress(provider.Address).GetLeftPart(UriPartial.Authority);
            bool changedLimit = provider.InferenceConcurrency is int requested
                && root.InferenceLimits().TryGetValue(newOrigin, out int running) && running != requested;
            if (!activeLocalProviders.ContainsKey(provider.ID) && !changedLimit)
            {
                root.InstallModelConfiguration(LocalProviderDocument([provider]), () => WriteDocument(document));
                activeLocalProviders.Add(provider.ID, provider);
            }
            else
            {
                WriteDocument(document);
            }
            return LocalProviderState(provider);
        }
    }

    private partial LocalProviderStatus LocalProviderState(LocalProvider provider)
    {
        bool active = activeLocalProviders.TryGetValue(provider.ID, out var running)
            && running == (provider with { Models = running.Models })
            && running.Models.SequenceEqual(provider.Models);
        return new LocalProviderStatus(provider, RestartRequired: !active);
    }

    private static partial ImmutableArray<LocalProvider> ReadLocalProviders(JsonObject document)
    {
        if (!document.TryGetPropertyValue(LocalProvidersField, out var node)) return [];
        if (node is not JsonArray || node.Deserialize<ImmutableArray<LocalProvider>>(ProviderJson) is not { IsDefault: false } providers)
            throw new InvalidDataException("Invalid local provider settings.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return providers.Select(provider =>
        {
            if (provider is null || !seen.Add(provider.ID)) throw new InvalidDataException("Invalid local provider ID.");
            return ValidateLocalProvider(provider);
        }).ToImmutableArray();
    }

    private static partial LocalProvider ValidateLocalProvider(LocalProvider provider)
    {
        ModelVendor.ValidateID(provider.ID);
        if (!provider.ID.StartsWith("local-", StringComparison.Ordinal))
            throw new ArgumentException("Invalid local provider ID.");
        ModelVendor.ValidateLabel(provider.Label);
        if (provider.Address is not { Length: <= 2048 }) throw new ArgumentException("Enter an HTTP(S) base URL.");
        var address = ModelEndpoint.ParseAddress(provider.Address);
        if (provider.Surface is not ("chat_completions" or "responses"))
            throw new ArgumentException("Choose Chat Completions or Responses.");
        string mac = Configuration.ValidateWakeSettings(provider.WakeOnLanMac ?? "",
            provider.WakeTimeoutSeconds ?? Configuration.DefaultWakeTimeoutSeconds);
        if (provider.WakeTimeoutSeconds is not null && mac.Length == 0)
            throw new ArgumentException("A wake timeout requires a Wake-on-LAN MAC address.");
        if (provider.InferenceConcurrency is <= 0) throw new ArgumentException("Concurrency must be a positive whole number.");
        if (provider.Models.IsDefaultOrEmpty || provider.Models.Length > 256)
            throw new ArgumentException("Enter at least one model name, up to 256 per provider.");
        var modelNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in provider.Models)
        {
            ModelVendor.ValidateLabel(model?.Name!);
            if (!modelNames.Add(model!.Name)) throw new ArgumentException("Each model name must be unique within a provider.");
        }
        return provider with { Address = address.AbsoluteUri, WakeOnLanMac = mac };
    }

    private static partial byte[] LocalProviderDocument(IEnumerable<LocalProvider> providers)
    {
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            vendors = providers.Select(provider => new
            {
                id = provider.ID, label = provider.Label,
                endpoints = new[] { new
                {
                    id = LocalProviderEndpoint, address = provider.Address, surface = provider.Surface,
                    authentication = LocalProviderBinding,
                    wake_on_lan = provider.WakeOnLanMac.Length == 0 ? null : provider.WakeOnLanMac,
                    wake_timeout_seconds = provider.WakeTimeoutSeconds, inference_concurrency = provider.InferenceConcurrency,
                    models = provider.Models.Select(model => new
                    {
                        id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(model.Name))),
                        name = model.Name, label = model.Name, features = new { stream = model.Stream }
                    })
                } }
            })
        }, ProviderJson);
    }
}
