using System;
using SailwindCoop.ModApi;

internal static partial class Program
{
    private static void RunPendingModTransactionAuditTests()
    {
        Test("Mod transaction receipt and deadline share one completion", () =>
        {
            var pending = new PendingModTransactions<string>();
            var receiptFirst = Guid.NewGuid();
            var deadlineFirst = Guid.NewGuid();
            pending.Register(receiptFirst, "receipt", 30f);
            pending.Register(deadlineFirst, "timeout", 30f);
            Assert(pending.TakeDue(29.9f).Length == 0, "Expired before the deadline");
            Assert(pending.TryTake(receiptFirst, out string value) && value == "receipt", "Missing receipt completion");
            Assert(!pending.TryTake(receiptFirst, out _), "Duplicate receipt completed twice");
            var due = pending.TakeDue(30f);
            Assert(due.Length == 1 && due[0].Key == deadlineFirst && due[0].Value == "timeout", "Deadline lost or duplicated a completion");
            Assert(!pending.TryTake(deadlineFirst, out _), "Late receipt completed after the deadline");
            Assert(pending.TakeDue(31f).Length == 0, "Repeated deadline completed twice");
        });
        Test("Session end takes pending mod transactions only once", () =>
        {
            var pending = new PendingModTransactions<int>();
            var ended = Guid.NewGuid();
            pending.Register(ended, 7, 30f);
            var due = pending.TakeDue(0f, drain: true);
            Assert(due.Length == 1 && due[0].Key == ended && due[0].Value == 7, "Teardown lost a completion");
            Assert(pending.TakeDue(0f, drain: true).Length == 0, "Teardown repeated a completion");
        });
    }
}
