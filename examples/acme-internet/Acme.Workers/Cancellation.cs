using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ConductorSharp.Engine;
using ConductorSharp.Engine.Builders.Metadata;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Acme.Workers;

/// <summary>
/// The order execution drilldown: an order's items, the phases each one ran and the tasks completed in them.
/// It is served by the service ordering engine's own HTTP API, not through the gateway.
/// </summary>
public class OrderExecution(IHttpClientFactory httpClients, IConfiguration configuration)
{
    public async Task<JsonObject> Drilldown(string orderId, CancellationToken cancellationToken)
    {
        var engine = configuration["ServiceOrderingEngine:HttpUrl"]!.TrimEnd('/');
        var url = $"{engine}/order-execution/{orderId}/drilldown?includePhaseTasks=true";
        return (await httpClients.CreateClient().GetFromJsonAsync<JsonObject>(url, cancellationToken))!;
    }
}

/// <summary>
/// Undoes what a cancelled item did. A cancel does not run the rollbacks; the engine runs the item's cancellation
/// workflow instead, once the phase it stopped has ended. Its input does not say which phases ran, so read them from
/// the order execution.
/// </summary>
public class UndoCancelledItem : IRequest<UndoCancelledItem.Result>
{
    public string OrderId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string ItemAction { get; set; } = "";

    public class Result
    {
        public string ServiceId { get; set; } = "";
        public List<string> PhasesRun { get; set; } = [];
        public int Removed { get; set; }
    }

    [OriginalName("acme_undo_cancelled_item")]
    public class Handler(OrderExecution execution, ServiceResources resources, ILogger<Handler> log)
        : TaskRequestHandler<UndoCancelledItem, Result>
    {
        public override async Task<Result> Handle(UndoCancelledItem request, CancellationToken cancellationToken)
        {
            var drilldown = await execution.Drilldown(request.OrderId, cancellationToken);
            var item = drilldown["items"]!.AsArray().First(i => (string?)i!["serviceOrderItemId"] == request.ItemId)!;
            var serviceId = (string?)item["service"]?["id"] ?? "";

            // A phase ran if it left notExecuted or has a start time. The phase the cancel stopped reports cancelled.
            var ran = (item["executionPhases"]?.AsArray() ?? [])
                .Where(p => (string?)p!["state"] != "notExecuted" || p["startedAt"] is not null)
                .ToList();
            var result = new Result
            {
                ServiceId = serviceId,
                PhasesRun = ran.Select(p => $"{p!["name"]} {p["state"]}: "
                    + string.Join(", ", (p["completedTaskNames"]?.AsArray() ?? []).Select(t => (string?)t))).ToList(),
            };

            // The example maps this workflow for Add only. Preparation and the feasibility check reserve nothing here,
            // so only a fulfillment that ran can have left something behind.
            if (request.ItemAction.Equals("add", StringComparison.OrdinalIgnoreCase)
                && serviceId != ""
                && ran.Any(p => (string?)p!["name"] == "Fulfillment"))
                result.Removed = await resources.Release(serviceId, deactivate: true, cancellationToken);

            log.LogInformation("Cancelled item {ItemId} of order {OrderId}: ran {Phases}; {Removed} resource(s) removed",
                request.ItemId, request.OrderId, ran.Count == 0 ? "no phase" : string.Join("; ", result.PhasesRun), result.Removed);
            return result;
        }
    }
}
