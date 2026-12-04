namespace Ensemble;

public sealed partial class Ensemble
{
    public partial void LoadModelConfiguration(ReadOnlyMemory<byte> utf8) => InstallModelConfiguration(utf8, null);

    internal partial void InstallModelConfiguration(ReadOnlyMemory<byte> utf8, Action? persist)
    {
        var definitions = ModelConfigurationDocument.Read(utf8);
        lock (ModelGraphGate)
        {
            ObjectDisposedException.ThrowIf(destroyed, this);
            var created = new List<ModelVendor>();
            var newLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ModelVendorDefinition definition in definitions)
                {
                    var vendor = new ModelVendor(this, definition.ID, definition.Label);
                    created.Add(vendor);
                    foreach (ModelEndpointDefinition endpointDefinition in definition.Endpoints)
                    {
                        // Borrow the actual root-owned binding. The document cannot
                        // create credentials, read their files, or discover replacements.
                        ModelAuthentication binding = modelAuthentications.FirstOrDefault(
                            item => item.ID == endpointDefinition.Authentication)
                            ?? throw new InvalidDataException("Configured authentication binding is unavailable.");
                        var endpoint = new ModelEndpoint(vendor, endpointDefinition.ID,
                            endpointDefinition.Address, endpointDefinition.Surface, binding,
                            endpointDefinition.WakeOnLanMac, endpointDefinition.WakeTimeoutSeconds);
                        if (endpointDefinition.InferenceConcurrency is int limit)
                        {
                            string origin = endpoint.Address.GetLeftPart(UriPartial.Authority);
                            if (inferenceLimits.TryGetValue(origin, out var existing))
                            {
                                if (existing.Limit != limit)
                                    throw new InvalidDataException("Conflicting inference concurrency limits for one HTTP origin.");
                            }
                            else if (!newLimits.TryAdd(origin, limit) && newLimits[origin] != limit)
                            {
                                throw new InvalidDataException("Conflicting inference concurrency limits for one HTTP origin.");
                            }
                        }
                        foreach (ModelDefinition model in endpointDefinition.Models)
                        {
                            _ = new Model(endpoint, model.ID, model.Name, model.Label,
                                model.Features, model.ServingContextTokens, model.RequestPolicy);
                        }
                    }
                }
                persist?.Invoke();
                // This is host policy for the life of the process. A route can be
                // removed while an admitted request still owns an origin's slot.
                foreach (var (origin, limit) in newLimits)
                    inferenceLimits.Add(origin, (limit, new SemaphoreSlim(limit, limit)));
            }
            catch
            {
                // No observer can acquire the graph gate until publication or
                // rollback completes. Vendors own only this newly built subtree;
                // endpoint destruction detaches but never destroys borrowed bindings.
                foreach (ModelVendor vendor in created) vendor.Destroy();
                throw;
            }
        }
    }
}
