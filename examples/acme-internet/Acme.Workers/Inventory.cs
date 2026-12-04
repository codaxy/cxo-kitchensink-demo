using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using ApiClientCommons.Exceptions;
using TmfApiClients.ResourceCatalogManagement.v4;
using TmfApiClients.ResourceInventoryManagement.v4;
using TmfApiClients.ServiceInventoryManagement.v4;
using Inv = TmfApiClients.ResourceInventoryManagement.v4;

namespace Acme.Workers;

/// <summary>Finds resource specifications by name in the resource catalog, once per name.</summary>
public class ResourceSpecifications(IResourceCatalogManagement4ApiClient catalog)
{
    private readonly ConcurrentDictionary<string, string> _ids = new();

    public async Task<Inv.ResourceSpecificationRef> Ref(string name, CancellationToken cancellationToken)
    {
        if (!_ids.TryGetValue(name, out var id))
        {
            var found = await catalog.ListResourceSpecificationsAsync(new() { Name = name, Limit = 1 }, cancellationToken);
            id = found.Items.FirstOrDefault()?.Id
                ?? throw new InvalidOperationException($"No resource specification named {name}. Run the CLI's setup first.");
            _ids[name] = id;
        }
        return new Inv.ResourceSpecificationRef { Id = id, Name = name };
    }
}

/// <summary>
/// Removes the resources linked to a service. Used by the fulfillment rollback, by a Delete's fulfillment and by the
/// cancellation workflow. Safe to run twice and on a half-built service: it removes what it finds linked, and a
/// resource that is already gone is skipped.
/// </summary>
public class ServiceResources(IServiceInventoryManagement4ApiClient services, IResourceInventoryManagement4ApiClient resources)
{
    /// <param name="deactivate">
    /// Set an active service back to inactive, for work that is undone. Not for a Delete: after its fulfillment the
    /// engine sets the service terminated.
    /// </param>
    public async Task<int> Release(string serviceId, bool deactivate, CancellationToken cancellationToken)
    {
        var service = await services.GetServiceAsync(serviceId, cancellationToken);
        var removed = 0;
        foreach (var root in service.SupportingResource ?? [])
        {
            var parts = await resources.ListResourcesAsync(new() { RelatedResourceId = root.Id }, cancellationToken);
            foreach (var part in parts.Items)
                removed += await Delete(part.Id!, cancellationToken);
            removed += await Delete(root.Id, cancellationToken);
        }

        await services.MergePatchServiceAsync(serviceId, new Service_Update
        {
            SupportingResource = [],
            State = deactivate && service.State == ServiceStateType.Active ? ServiceStateType.Inactive : null,
        }, cancellationToken);
        return removed;
    }

    private async Task<int> Delete(string resourceId, CancellationToken cancellationToken)
    {
        try
        {
            await resources.DeleteResourceAsync(resourceId, cancellationToken);
            return 1;
        }
        catch (ErrorResponseException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return 0;
        }
    }
}

static class CharacteristicExtensions
{
    public static Inv.Characteristic Pair(string name, JsonNode value) => new() { Name = name, Value = value };

    public static JsonNode? Find(this IEnumerable<Inv.Characteristic>? characteristics, string name) =>
        characteristics?.FirstOrDefault(c => c.Name == name)?.Value;
}
