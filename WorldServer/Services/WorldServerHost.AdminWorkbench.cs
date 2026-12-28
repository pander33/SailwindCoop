using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    internal sealed class AdminWorkbenchPrepared
    {
        public AdminWorkbenchReply Reply;
        public object State;
        public AdminWorkbenchPrepared() { }
        public AdminWorkbenchPrepared(AdminWorkbenchReply reply, object state = null)
        {
            Reply = reply;
            State = state;
        }
    }

    internal sealed class AdminWorkbenchRegistry
    {
        internal sealed class Entry
        {
            public string ActionId;
            public AdminWorkbenchRole MinRole;
            public bool LabOnly, WaitForNativeAck, ReceiptOnly;
            public long NativeAckLifetimeMs=AdminWorkbenchController.PreviewLifetimeMs;
            public Func<WorldClientSession, AdminWorkbenchRequest, AdminWorkbenchReply> Query, Status;
            public Func<WorldClientSession, AdminWorkbenchRequest, AdminWorkbenchPrepared> Prepare;
            public Func<WorldClientSession, AdminWorkbenchRequest, object, AdminWorkbenchReply> Apply;
        }

        internal readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        internal void AddRead(string actionId, Func<WorldClientSession, AdminWorkbenchRequest, AdminWorkbenchReply> query,
            AdminWorkbenchRole minRole = AdminWorkbenchRole.Observer, bool labOnly = false)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            Add(new Entry { ActionId = actionId, Query = query, MinRole = minRole, LabOnly = labOnly });
        }

        internal void AddWrite(string actionId, bool labOnly,
            Func<WorldClientSession, AdminWorkbenchRequest, AdminWorkbenchPrepared> prepare,
            Func<WorldClientSession, AdminWorkbenchRequest, object, AdminWorkbenchReply> apply,
            Func<WorldClientSession, AdminWorkbenchRequest, AdminWorkbenchReply> status = null,
            AdminWorkbenchRole minRole = AdminWorkbenchRole.Operator, bool waitForNativeAck = false, bool receiptOnly = false,
            long nativeAckLifetimeMs = AdminWorkbenchController.PreviewLifetimeMs)
        {
            if (prepare == null || apply == null) throw new ArgumentNullException("Admin write requires prepare and apply.");
            if (minRole < AdminWorkbenchRole.Operator && !(labOnly && minRole == AdminWorkbenchRole.Tester))
                throw new ArgumentException("Admin write requires an operator or LAB tester.");
            if(nativeAckLifetimeMs<=0||nativeAckLifetimeMs>120_000||!waitForNativeAck&&nativeAckLifetimeMs!=AdminWorkbenchController.PreviewLifetimeMs)
                throw new ArgumentOutOfRangeException(nameof(nativeAckLifetimeMs));
            Add(new Entry { ActionId = actionId, LabOnly = labOnly, MinRole = minRole,
                Prepare = prepare, Apply = apply, Status = status, WaitForNativeAck = waitForNativeAck, ReceiptOnly = receiptOnly, NativeAckLifetimeMs=nativeAckLifetimeMs });
        }

        private void Add(Entry entry)
        {
            if (entry.MinRole == AdminWorkbenchRole.None || !Enum.IsDefined(typeof(AdminWorkbenchRole), entry.MinRole) ||
                string.IsNullOrEmpty(entry.ActionId) || entry.ActionId.Length > AdminWorkbenchWire.MaxActionIdBytes ||
                Entries.Count >= AdminWorkbenchWire.MaxActions)
                throw new ArgumentException("Invalid admin action registration.");
            foreach (char c in entry.ActionId)
                if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '.')
                    throw new ArgumentException("Admin action IDs use lowercase ASCII.");
            Entries.Add(entry.ActionId, entry); // Duplicate IDs are programming errors, not an override.
        }
    }

    public sealed partial class WorldServerHost
    {
        partial void RegisterAdminObserve(AdminWorkbenchRegistry registry);
        partial void RegisterAdminCatalog(AdminWorkbenchRegistry registry);
        partial void RegisterAdminPlayersVessels(AdminWorkbenchRegistry registry);
        partial void RegisterAdminEnvironment(AdminWorkbenchRegistry registry);
        partial void RegisterAdminQuarantine(AdminWorkbenchRegistry registry);
        partial void RegisterAdminBodyFlight(AdminWorkbenchRegistry registry);
        partial void RegisterAdminInspector(AdminWorkbenchRegistry registry);
        partial void RegisterAdminObjectEdit(AdminWorkbenchRegistry registry);
        partial void RegisterAdminPlayerSupport(AdminWorkbenchRegistry registry);
        partial void RegisterAdminV2Environment(AdminWorkbenchRegistry registry);
        partial void RegisterAdminLabPresets(AdminWorkbenchRegistry registry);
    }
}
