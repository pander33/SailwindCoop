using System.Collections.Generic;
using SailwindCoop.ModApi;

internal static partial class Program
{
    private static void RunModDataCallbackAuditTests()
    {
        Test("Mod data reservation is independent of queued state and lifecycle notifications", () =>
        {
            var budget = new InboundDataCallbackBudget(2, 8);
            var callbacks = new Queue<string>();
            for (int i = 0; i < 600; i++) callbacks.Enqueue("state");
            Assert(budget.TryReserve(1), "State backlog consumed data quota");
            callbacks.Enqueue("data");
            var reordered = callbacks.ToArray();
            callbacks.Clear();
            callbacks.Enqueue("session-started");
            foreach (string callback in reordered) callbacks.Enqueue(callback);
            Assert(budget.TryReserve(0), "Startup reorder consumed available data quota");
            Assert(!budget.CanReserve(0), "Startup reorder reset an active data reservation");
            callbacks.Clear();
            budget.Reset();
            Assert(budget.TryReserve(8), "Drain did not release data count and byte quota");
        });
        Test("Mod data pre-copy check matches count and byte reservation", () =>
        {
            var budget = new InboundDataCallbackBudget(3, 8);
            Assert(budget.CanReserve(5) && budget.TryReserve(5), "First callback rejected");
            Assert(!budget.CanReserve(4) && !budget.TryReserve(4), "Byte cap was not applied before copy");
            Assert(budget.CanReserve(3) && budget.TryReserve(3), "Rejected callback depleted the remaining budget");
            Assert(budget.CanReserve(0) && budget.TryReserve(0), "Empty callback was refused with a count slot available");
            Assert(!budget.CanReserve(0) && !budget.TryReserve(0), "Count cap was not applied to empty payloads");
            budget.Reset();
            Assert(budget.CanReserve(8) && budget.TryReserve(8), "Reset did not release all reservations");
        });
    }
}
