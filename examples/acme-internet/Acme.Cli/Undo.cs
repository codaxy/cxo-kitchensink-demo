using TmfApiClients.ServiceOrderingManagement.v4;
using static Acme.Names;

namespace Acme.Cli;

/// <summary>
/// Step 5, when work has to be undone. A rollback: the CPE's fulfillment records the CPE and then fails, so the engine
/// runs the rollbacks of the stages that ran. A cancellation: the order is cancelled while the CPE's fulfillment runs,
/// so the engine runs the cancellation workflow of the item that started.
/// </summary>
public class Undo(Orders orders, Execution execution, IServiceOrderingManagement4ApiClient ordering)
{
    /// <summary>The guide's order with a CPE that never answers. Its fulfillment records the CPE, then fails.</summary>
    public async Task<ServiceOrder> Rollback(State state, CancellationToken ct) =>
        await orders.Follow((await orders.Place(Orders.GuideOrder(state, serialNumber: SimulatedCpes.Unreachable), ct)).Id!, ct);

    /// <summary>
    /// The guide's order with a CPE that takes a minute to answer. Once the CPE's fulfillment has recorded the CPE and
    /// is waiting for it, cancel the order with TMF641 cancelServiceOrder and follow the cancel request to its end.
    /// </summary>
    public async Task<(ServiceOrder Order, CancelServiceOrder Cancel)> Cancel(State state, CancellationToken ct)
    {
        var placed = await orders.Place(Orders.GuideOrder(state, serialNumber: SimulatedCpes.Slow), ct);
        await WaitUntilCompleted(placed.Id!, itemId: "1", phase: "Fulfillment", task: "register", ct);

        var cancel = await ordering.CreateCancelServiceOrderAsync(new CancelServiceOrder_Create
        {
            ServiceOrder = new ServiceOrderRef { Id = placed.Id!, Href = placed.Href },
            CancellationReason = "Acme no longer needs the connection.",
        }, ct);
        Console.WriteLine($"  Cancel request {cancel.Id} {cancel.State}");
        cancel = await FollowCancel(cancel.Id!, placed.Id!, ct);
        return (await ordering.GetServiceOrderAsync(placed.Id!, ct), cancel);
    }

    /// <summary>Polls the order execution until a task in an item's phase has completed while the phase still runs.</summary>
    private async Task WaitUntilCompleted(string orderId, string itemId, string phase, string task, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);
        string? last = null;
        while (true)
        {
            var drilldown = await execution.Drilldown(orderId, ct);
            var running = Execution.Phase(drilldown, itemId, phase);
            if (running is not null)
            {
                var now = $"item {itemId} {Execution.Describe(running)}";
                if (now != last) Console.WriteLine($"  {now}");
                last = now;
                if (Execution.CompletedTasks(running).Contains(task) && (string?)running["state"] is "inProgress" or "notExecuted")
                    return;
            }
            if ((string?)Execution.Item(drilldown, itemId)?["state"] is "completed" or "failed")
                throw new InvalidOperationException(
                    $"Item {itemId} of order {orderId} ended before it could be cancelled. Is the worker application running this version of the example?");
            if (DateTimeOffset.UtcNow > deadline)
                throw new TimeoutException($"Item {itemId} of order {orderId} did not reach '{task}'. Is the worker application running?");
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>Polls the cancel request until it is done or ended with an error, printing the order as it changes.</summary>
    private async Task<CancelServiceOrder> FollowCancel(string cancelId, string orderId, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);
        string? last = null;
        while (true)
        {
            var cancel = await ordering.GetCancelServiceOrderAsync(cancelId, ct);
            var now = Orders.Describe(await ordering.GetServiceOrderAsync(orderId, ct));
            if (now != last) Console.WriteLine($"  {now}");
            last = now;

            if (cancel.State is TaskStateType.Done or TaskStateType.TerminatedWithError)
            {
                var message = cancel.ErrorMessage?.Reason ?? cancel.CompletionMessage;
                Console.WriteLine($"  Cancel request {cancel.Id} {cancel.State}" + (string.IsNullOrEmpty(message) ? "" : $": {message}"));
                return cancel;
            }
            if (DateTimeOffset.UtcNow > deadline)
                throw new TimeoutException($"Cancel request {cancelId} is still {cancel.State}. Is the worker application running?");
            await Task.Delay(1000, ct);
        }
    }
}
