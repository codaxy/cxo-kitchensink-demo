using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace Acme.Cli;

/// <summary>
/// The order execution drilldown: one call returns the order, its items, the phases each item ran and the tasks
/// completed in them. It is served by the service ordering engine's own HTTP API, not through the gateway.
/// </summary>
public class Execution(IHttpClientFactory httpClients, IConfiguration configuration)
{
    public async Task<JsonObject> Drilldown(string orderId, CancellationToken ct)
    {
        var engine = configuration["ServiceOrderingEngine:HttpUrl"]!.TrimEnd('/');
        var url = $"{engine}/order-execution/{orderId}/drilldown?includePhaseTasks=true";
        return (await httpClients.CreateClient().GetFromJsonAsync<JsonObject>(url, ct))!;
    }

    public static JsonNode? Item(JsonObject drilldown, string itemId) =>
        drilldown["items"]?.AsArray().FirstOrDefault(i => (string?)i!["serviceOrderItemId"] == itemId);

    /// <summary>The phases an item started: past notExecuted, or with a start time.</summary>
    public static List<JsonNode> PhasesRun(JsonObject drilldown, string itemId) =>
        (Item(drilldown, itemId)?["executionPhases"]?.AsArray() ?? [])
            .Where(p => (string?)p!["state"] != "notExecuted" || p["startedAt"] is not null)
            .Select(p => p!).ToList();

    public static JsonNode? Phase(JsonObject drilldown, string itemId, string phase) =>
        PhasesRun(drilldown, itemId).FirstOrDefault(p => (string?)p["name"] == phase);

    public static string[] CompletedTasks(JsonNode? phase) =>
        (phase?["completedTaskNames"]?.AsArray() ?? []).Select(t => (string?)t ?? "").ToArray();

    public static string[] RunningTasks(JsonNode? phase) =>
        (phase?["inProgressTasks"]?.AsArray() ?? []).Select(t => (string?)t ?? "").ToArray();

    public static string Describe(JsonNode phase) =>
        $"{phase["name"]} {phase["state"]}"
        + (CompletedTasks(phase) is { Length: > 0 } done ? $", completed: {string.Join(", ", done)}" : "")
        + (RunningTasks(phase) is { Length: > 0 } running ? $", running: {string.Join(", ", running)}" : "");

    public static void Print(JsonObject drilldown)
    {
        Console.WriteLine($"  Order execution, attempt {drilldown["attempt"]}: {drilldown["state"]}");
        foreach (var item in drilldown["items"]?.AsArray() ?? [])
        {
            var id = (string)item!["serviceOrderItemId"]!;
            var phases = PhasesRun(drilldown, id);
            Console.WriteLine($"    item {id} {item["state"]}: " + (phases.Count == 0 ? "no phase started" : string.Join("; ", phases.Select(Describe))));
        }
    }
}
