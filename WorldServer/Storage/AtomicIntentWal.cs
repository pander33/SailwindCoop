using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One instance per existing WAL writer, not a second journal, transaction lock or reservation system.
    internal sealed partial class AtomicIntentWal : IWalRecordHandler
    {
        internal const string LineageKey = "atomic-intent-lineage-v1";
        private const string RowPrefix = "aoi1-";
        private const long MaximumLeaseMs = 60000;
        private sealed class Lease
        {
            internal AtomicIntentKey Key;
            internal Guid Route, Ticket;
            internal PlayerRecord Profile;
            internal long Issued, Deadline;
        }
        private sealed class Binding
        {
            internal Guid Route;
            internal PlayerRecord Profile;
        }
        private readonly WalTransactionService _tx;
        private readonly Dictionary<Guid, Binding> _routes = new Dictionary<Guid, Binding>();
        private readonly Dictionary<Guid, Lease> _leases = new Dictionary<Guid, Lease>();
        private readonly Dictionary<ushort, IAtomicDomainReducer> _domains = new Dictionary<ushort, IAtomicDomainReducer>();
        private WorldDatabase Db => _tx.Database;
        public WalOpKind OpKind => WalOpKind.AtomicIntentV1;

        internal AtomicIntentWal(WalTransactionService tx, IAtomicDomainReducer fixtureDomain)
        {
            _tx = tx;
            RegisterBuiltInDomains(); // One catalog of compiled reducers; concrete domain files register through this single hook.
            if (fixtureDomain != null) RegisterDomain(fixtureDomain);
            if ((Db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) != 0)
                ValidateCurrentCheckpoint(Db);
        }
        private void RegisterBuiltInDomains()
        {
            RegisterDomain(new AtomicCompassShelfReducer());
            RegisterDomain(new EconomyEngine.AtomicBoundMissionDeliveryReducer());
        }

        internal bool IsRegistered(IAtomicDomainReducer reducer) => reducer != null &&
            _domains.TryGetValue(reducer.Kind, out var registered) && ReferenceEquals(reducer, registered);

        // Read-only composition lookup: resolves the exact already registered instance
        // on this writer's current actor/profile binding, never a caller's candidate.
        // Status itself still owns the health check and committed result lookup.
        internal T ResolveRegisteredBoundDomain<T>(ushort kind, Guid actor, Guid route) where T : class, IAtomicBoundRequestDomain
        {
            lock (_tx.SyncRoot)
                return HasBoundProfile(actor, route) && _domains.TryGetValue(kind, out var domain) ? domain as T : null;
        }

        private void RegisterDomain(IAtomicDomainReducer reducer)
        {
            lock (_tx.SyncRoot)
            {
                if (reducer == null || reducer.Kind == 0 || _domains.ContainsKey(reducer.Kind))
                    throw new InvalidOperationException("Invalid or late atomic reducer registration.");
                _domains.Add(reducer.Kind, reducer);
            }
        }

        // Called only during explicit fresh world creation, before the generation-zero checkpoint.
        // Missing/malformed lineage in an existing world is never silently minted.
        internal static void InitializeNewLineage(WorldDatabase db)
        {
            if (db.LastOperationId != 0 || db.IsDurableCommandWorld || db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar) ||
                db.Sidecars.Count > WorldDatabase.MaxInlineSidecarEntries - 2 || db.Sidecars.ContainsKey(LineageKey) ||
                !Guid.TryParse(db.WorldId, out var world) || world == Guid.Empty || db.WorldEpoch == 0)
                throw AtomicIntentCodec.Bad();
            db.Sidecars.Add(LineageKey, Guid.NewGuid().ToByteArray());
        }

        internal static Guid ReadLineage(WorldDatabase db) => ReadLineage(db.Sidecars);

        private static Guid ReadLineage(IReadOnlyDictionary<string, byte[]> sidecars)
        {
            if (!sidecars.TryGetValue(LineageKey, out var bytes) || bytes == null || bytes.Length != 16)
                throw AtomicIntentCodec.Bad();
            var id = new Guid(bytes);
            if (id == Guid.Empty) throw AtomicIntentCodec.Bad();
            return id;
        }

        private static string Prefix(ulong epoch, Guid lineage) =>
            RowPrefix + epoch.ToString("x16", CultureInfo.InvariantCulture) + "-" + lineage.ToString("N") + "-";
        private static string RowKey(AtomicIntentKey k) => Prefix(k.WorldEpoch, k.Lineage) + k.Actor.ToString("N");

        internal bool HasCurrentOpenIntentForCatalogPromotion()
        {
            lock (_tx.SyncRoot) return ValidateCurrentCheckpoint(Db);
        }

        private bool ValidateCurrentCheckpoint(WorldDatabase db)
        {
            var history = LineageCuts(db);
            Guid active = ReadLineage(db);
            bool hasOpen = false;
            if (!Guid.TryParse(db.WorldId, out var world) || world == Guid.Empty || db.WorldEpoch == 0) throw AtomicIntentCodec.Bad();
            string epochPrefix = RowPrefix + db.WorldEpoch.ToString("x16", CultureInfo.InvariantCulture) + "-";
            foreach (var kv in db.Sidecars)
            {
                if (kv.Key.StartsWith(ParentPrefix, StringComparison.Ordinal))
                {
                    if (!Guid.TryParseExact(kv.Key.Substring(ParentPrefix.Length), "N", out var child) ||
                        !history.ContainsKey(child) || kv.Key != ParentKey(child)) throw AtomicIntentCodec.Bad();
                    continue;
                }
                if (!kv.Key.StartsWith(RowPrefix, StringComparison.Ordinal)) continue;
                if (!kv.Key.StartsWith(epochPrefix, StringComparison.Ordinal) || kv.Key.Length != epochPrefix.Length + 65 ||
                    !Guid.TryParseExact(kv.Key.Substring(epochPrefix.Length, 32), "N", out var lineage) || !history.TryGetValue(lineage, out var cut) ||
                    !Guid.TryParseExact(kv.Key.Substring(epochPrefix.Length + 33), "N", out var actor) || actor == Guid.Empty ||
                    kv.Key != Prefix(db.WorldEpoch, lineage) + actor.ToString("N")) throw AtomicIntentCodec.Bad();
                // Admin reset legitimately removes a profile. Its durable sequence/conflict fence must
                // survive, without restoring a live lease or allowing the actor to be recreated by status.
                var row = AtomicIntentCodec.Row(kv.Value, world, db.WorldEpoch, lineage, actor, cut);
                if (row.Open != null)
                {
                    if (!_domains.TryGetValue(row.Open.Kind, out var reducer)) throw AtomicIntentCodec.Bad();
                    reducer.ValidateOpen(row.Open.Key, row.Open.Request, row.Open.Terms);
                    hasOpen |= lineage == active;
                }
                _domains.TryGetValue(row.ClosedKind, out var closedDomain);
                if (row.ClosedKind != 0 && closedDomain == null)
                    throw new InvalidDataException("Required atomic domain schema is unavailable for this checkpoint.");
                if (closedDomain is IAtomicBoundRequestDomain bound)
                {
                    if (row.ClosedRequest == null) throw AtomicIntentCodec.Bad();
                    bound.ValidateRequest(row.ClosedRequest);
                }
                else if (row.ClosedRequest != null) throw AtomicIntentCodec.Bad();
            }
            return hasOpen;
        }

        private AtomicStreamRow ReadRow(AtomicIntentKey k) => Db.Sidecars.TryGetValue(RowKey(k), out var bytes)
            ? AtomicIntentCodec.Row(bytes, k.WorldId, k.WorldEpoch, k.Lineage, k.Actor, Db.LastOperationId)
            : new AtomicStreamRow();

        // Startup projection only. Never copy a volatile lease, or an archive's
        // Open into a new restore lineage. Decoding yields detached request/facts.
        internal IReadOnlyList<AtomicIntentFrame> CopyCommittedOpensForDomain(ushort kind)
        {
            lock (_tx.SyncRoot)
            {
                if (!Available() || !Guid.TryParse(Db.WorldId, out var world)) throw AtomicIntentCodec.Bad();
                Guid lineage = ReadLineage(Db);
                string prefix = Prefix(Db.WorldEpoch, lineage);
                var result = new List<AtomicIntentFrame>();
                foreach (var kv in Db.Sidecars)
                {
                    if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (!Guid.TryParseExact(kv.Key.Substring(prefix.Length), "N", out var actor)) throw AtomicIntentCodec.Bad();
                    var row = AtomicIntentCodec.Row(kv.Value, world, Db.WorldEpoch, lineage, actor, Db.LastOperationId);
                    if (row.Open?.Kind == kind) result.Add(row.Open);
                }
                return result;
            }
        }

        private bool Available()
        {
            if (_tx.IsReadOnly || _tx.Wal == null || !(_tx.Wal.CanWriteDurableFeature(DurableWorldFeatures.AtomicIntentV1)) ||
                _tx.Wal.RecoveryFailure != WalRecoveryFailure.None) return false;
            _tx.Wal.EnsureCheckpointable();  // same health/pending-apply fence as a snapshot; never call inside apply
            return _tx.Wal.LastOperationId == Db.LastOperationId;
        }
        // Only the authenticated host Playing/scope transition binds a route. It is not a request command.
        internal bool BindAuthenticatedRoute(Guid actor, Guid route)
        {
            lock (_tx.SyncRoot)
            {
                if (!Available() || actor == Guid.Empty || route == Guid.Empty || !Db.Players.TryGetValue(actor, out var profile)) return false;
                if (_routes.TryGetValue(actor, out var previous) && previous.Route == route && ReferenceEquals(previous.Profile, profile)) return true;
                _leases.Remove(actor);
                _routes[actor] = new Binding { Route = route, Profile = profile };
                return true;
            }
        }
        private bool HasBoundProfile(Guid actor, Guid route) =>
            actor != Guid.Empty && route != Guid.Empty && _routes.TryGetValue(actor, out var binding) &&
            binding.Route == route && Db.Players.TryGetValue(actor, out var profile) && ReferenceEquals(binding.Profile, profile);

        private AtomicIntentReply Admit(Guid actor, AtomicIntentKey k, Guid route, bool head = false)
        {
            if (!Available()) return Error(AtomicIntentStatus.Unavailable);
            if (k.Actor != actor || !HasBoundProfile(actor, route) ||
                (head ? (k.Sequence != 0 || k.IntentId == Guid.Empty) : !k.Valid)) return Error(AtomicIntentStatus.Refused);
            if (!Guid.TryParse(Db.WorldId, out var world) || k.WorldId != world || k.WorldEpoch != Db.WorldEpoch ||
                k.Lineage != ReadLineage(Db)) return Error(AtomicIntentStatus.WrongLineage);
            return null;
        }
        private static AtomicIntentReply Error(AtomicIntentStatus status) => new AtomicIntentReply { Status = status };
        private AtomicIntentReply Base(AtomicIntentKey k, AtomicStreamRow row, AtomicIntentStatus status) =>
            new AtomicIntentReply { Status = status, Key = k, Cut = Db.LastOperationId, LastClosed = row.LastClosed };

        private bool HasLease(AtomicIntentKey k, Guid route, long now, out Lease lease) =>
            _leases.TryGetValue(k.Actor, out lease) && lease.Key.Equals(k) && lease.Route == route &&
            Db.Players.TryGetValue(k.Actor, out var profile) && ReferenceEquals(profile, lease.Profile) && now >= lease.Issued && now < lease.Deadline;
        internal void RevokeRoute(Guid actor, Guid route)
        {
            lock (_tx.SyncRoot)
            {
                if (_routes.TryGetValue(actor, out var binding) && binding.Route == route) _routes.Remove(actor);
                if (_leases.TryGetValue(actor, out var lease) && lease.Route == route) _leases.Remove(actor);
            }
        }

        private AtomicIntentReply Inspect(AtomicIntentKey k, AtomicStreamRow row, Guid route, long now, bool readOnlyStatus = false)
        {
            if (k.Sequence < row.LastClosed) return Base(k, row, AtomicIntentStatus.Archived);
            if (k.Sequence == row.LastClosed)
            {
                // The sequence cannot be used again. The losing slot may retire its exact K on a
                // read, without learning which other K occupied it or how that operation ended.
                if (k.IntentId != row.LastId)
                    return Base(k, row, readOnlyStatus ? AtomicIntentStatus.Archived : AtomicIntentStatus.Conflict);
                var closed = Base(k, row, row.ClosedAs == AtomicFrame.Applied ? AtomicIntentStatus.Applied : AtomicIntentStatus.NoEffect);
                closed.Kind = row.ClosedKind; closed.OperationId = row.ClosedOperation; closed.Reason = row.Reason;
                closed.Result = row.Result;
                return closed;
            }
            if (row.LastClosed == ulong.MaxValue || k.Sequence != row.LastClosed + 1)
                return Base(k, row, AtomicIntentStatus.Conflict);
            if (row.Open == null) return Base(k, row, AtomicIntentStatus.NotOpenAtCut);
            if (!k.Equals(row.Open.Key)) return Base(k, row, AtomicIntentStatus.Conflict);
            var pending = Base(k, row, HasLease(k, route, now, out _) ? AtomicIntentStatus.Pending : AtomicIntentStatus.PendingNoLiveTicket);
            pending.Kind = row.Open.Kind; pending.Request = row.Open.Request; pending.Terms = row.Open.Terms;
            pending.OperationId = row.OpenOperation;
            return pending;
        }

        // actor and route must be supplied by the already authenticated current peer, never deserialized identity.
        internal AtomicIntentReply GetStatus(Guid actor, AtomicIntentKey k, Guid route, long now) =>
            ReadAdmitted(actor, k, route, now, readOnlyStatus: true);

        // A registered adapter supplies its own kind/namespace and canonical parameters. Never reveal
        // a different mod's pending offer, result or identity. Cut/LastClosed are only this actor's watermarks.
        internal AtomicIntentReply GetBoundStatus(Guid actor, AtomicIntentKey k, Guid route, long now,
            ushort kind, byte[] request, bool readOnlyStatus)
        {
            lock (_tx.SyncRoot)
            {
                var error = Admit(actor, k, route);
                if (error != null) return error;
                if (!(_domains.TryGetValue(kind, out var domain) && domain is IAtomicBoundRequestDomain) ||
                    !AtomicIntentCodec.Fits(request, AtomicIntentCodec.MaxRequest) || request.Length == 0)
                    return Error(AtomicIntentStatus.Refused);
                var row = ReadRow(k);
                var seen = Inspect(k, row, route, now, readOnlyStatus);
                if (seen.Status == AtomicIntentStatus.Pending || seen.Status == AtomicIntentStatus.PendingNoLiveTicket)
                    return seen.Kind == kind && AtomicIntentCodec.Same(request, row.Open.Request) ? seen : Base(k, row, AtomicIntentStatus.Conflict);
                if (seen.Status == AtomicIntentStatus.Applied || seen.Status == AtomicIntentStatus.NoEffect)
                {
                    if (row.ClosedKind == 0) return Base(k, row, AtomicIntentStatus.Archived); // cancelled before binding
                    return seen.Kind == kind && AtomicIntentCodec.Same(request, row.ClosedRequest) ? seen : Base(k, row, AtomicIntentStatus.Conflict);
                }
                return seen;
            }
        }

        // Domain planners must see the command's actual conflict, not a recovery-only observation.
        internal AtomicIntentReply GetCommandPreflight(Guid actor, AtomicIntentKey k, Guid route, long now) =>
            ReadAdmitted(actor, k, route, now, readOnlyStatus: false);

        private AtomicIntentReply ReadAdmitted(Guid actor, AtomicIntentKey k, Guid route, long now, bool readOnlyStatus)
        {
            lock (_tx.SyncRoot) return Admit(actor, k, route) ?? Inspect(k, ReadRow(k), route, now, readOnlyStatus);
        }
        internal AtomicIntentReply GetHead(Guid actor, AtomicIntentKey query, Guid route)
        {
            lock (_tx.SyncRoot)
            {
                var error = Admit(actor, query, route, true);
                if (error != null) return error;
                var row = ReadRow(query);
                var head = Base(query, row, AtomicIntentStatus.Head);
                if (row.Open != null)
                {
                    head.Key = row.Open.Key; head.Kind = row.Open.Kind; head.Request = row.Open.Request;
                    head.Terms = row.Open.Terms; head.OperationId = row.OpenOperation;
                }
                return head;
            }
        }

        // The engine prepares a bounded detached candidate outside this writer; never run third-party planning here.
        internal AtomicIntentReply Prepare(Guid actor, AtomicIntentKey k, Guid route, long now, long utcMs, long leaseMs,
            ushort kind, byte[] request, ulong observedCut, byte[] terms)
        {
            lock (_tx.SyncRoot)
            {
                var error = Admit(actor, k, route);
                if (error != null) return error;
                var row = ReadRow(k);
                var status = Inspect(k, row, route, now);
                if (route == Guid.Empty || now < 0 || utcMs <= 0 || leaseMs <= 0 || leaseMs > MaximumLeaseMs ||
                    now > long.MaxValue - leaseMs || !AtomicIntentCodec.Fits(request, AtomicIntentCodec.MaxRequest))
                    return Base(k, row, AtomicIntentStatus.Refused);
                // Bounded recovery: one authenticated next attempt may retire only this actor's
                // exact preceding, non-executable Open. Status/head remain read-only. Do not bind
                // the new key on the retirement cut; it needs a freshly witnessed quote candidate.
                if (status.Status == AtomicIntentStatus.Conflict && row.Open != null && row.Open.Key.Sequence < ulong.MaxValue &&
                    k.Sequence == row.Open.Key.Sequence + 1 && k.IntentId != row.Open.Key.IntentId &&
                    observedCut == Db.LastOperationId && _domains.ContainsKey(kind) && request.Length != 0 &&
                    TryRetirementReason(row.Open.Key, now, out var reason))
                {
                    if (!CanAppend(row.Open.Key)) return Base(k, row, AtomicIntentStatus.Unavailable);
                    Close(row.Open.Key, row, reason, utcMs);
                    return Inspect(k, ReadRow(k), route, now);
                }
                if (status.Status == AtomicIntentStatus.Pending || status.Status == AtomicIntentStatus.PendingNoLiveTicket)
                {
                    if (kind != row.Open.Kind || !AtomicIntentCodec.Same(request, row.Open.Request))
                        return Base(k, row, AtomicIntentStatus.Conflict);
                    if (!HasLease(k, route, now, out var original)) return status; // never regenerate after restart or scope change
                    status.Status = AtomicIntentStatus.Quoted; status.Ticket = original.Ticket; status.RemainingMs = original.Deadline - now;
                    return status;
                }
                if (k.Sequence == row.LastClosed && k.IntentId == row.LastId && row.ClosedRequest != null &&
                    (kind != row.ClosedKind || !AtomicIntentCodec.Same(request, row.ClosedRequest)))
                    return Base(k, row, AtomicIntentStatus.Conflict);
                if (status.Status != AtomicIntentStatus.NotOpenAtCut) return status;
                if (observedCut != Db.LastOperationId) return status; // re-read without a reservation or implicit reprice
                if (!_domains.TryGetValue(kind, out var reducer) || request.Length == 0 || !AtomicIntentCodec.Fits(terms, AtomicIntentCodec.MaxTerms) || terms.Length == 0)
                    return Base(k, row, AtomicIntentStatus.Refused);
                if (!CanAppend(k)) return Base(k, row, AtomicIntentStatus.Unavailable);
                var f = new AtomicIntentFrame { Frame = AtomicFrame.Open, Key = k, Kind = kind,
                    Request = AtomicIntentCodec.Copy(request), Terms = AtomicIntentCodec.Copy(terms) };
                // Malformed caller material is a clean preflight refusal; corrupt durable bytes on
                // replay remain fatal. Only this bounded pure grammar check is handled here.
                try { reducer.ValidateOpen(k, f.Request, f.Terms); }
                catch (InvalidDataException) { return Base(k, row, AtomicIntentStatus.Refused); }
                var lease = new Lease { Key = k, Route = route, Ticket = Guid.NewGuid(), Profile = Db.Players[actor], Issued = now, Deadline = now + leaseMs };
                Append(f, Array.Empty<byte>(), utcMs);
                _leases[k.Actor] = lease;
                var quoted = Inspect(k, ReadRow(k), route, now);
                quoted.Status = AtomicIntentStatus.Quoted; quoted.Ticket = lease.Ticket; quoted.RemainingMs = leaseMs;
                return quoted;
            }
        }

        private bool TryRetirementReason(AtomicIntentKey exactOpen, long now, out AtomicNoEffect reason)
        {
            reason = AtomicNoEffect.Requote;
            if (!_leases.TryGetValue(exactOpen.Actor, out var lease)) return true; // restarted or explicitly revoked
            if (!lease.Key.Equals(exactOpen) || now < lease.Issued) return false;
            if (!Db.Players.TryGetValue(exactOpen.Actor, out var current) || !ReferenceEquals(lease.Profile, current)) return true;
            // A different route asking is not proof of revocation of this ticket.
            if (now < lease.Deadline) return false;
            reason = AtomicNoEffect.Expired;
            return true;
        }

        internal AtomicIntentReply Confirm(Guid actor, AtomicIntentKey k, Guid route, Guid ticket, byte[] echoedTerms,
            long now, long utcMs, ulong observedCut, AtomicCommitPlan plan)
        {
            lock (_tx.SyncRoot)
            {
                var error = Admit(actor, k, route);
                if (error != null) return error;
                var row = ReadRow(k);
                var status = Inspect(k, row, route, now);
                if (status.Status != AtomicIntentStatus.Pending && status.Status != AtomicIntentStatus.PendingNoLiveTicket) return status;
                if (now < 0 || utcMs <= 0 || route == Guid.Empty || ticket == Guid.Empty ||
                    !_leases.TryGetValue(actor, out var lease) || !lease.Key.Equals(k) || lease.Route != route ||
                    lease.Ticket != ticket || !ReferenceEquals(lease.Profile, Db.Players[actor]) || now < lease.Issued ||
                    !AtomicIntentCodec.Same(echoedTerms, row.Open.Terms))
                    return Base(k, row, AtomicIntentStatus.Refused);
                if (!CanAppend(k)) return Base(k, row, AtomicIntentStatus.Unavailable);
                if (now >= lease.Deadline) return Close(k, row, AtomicNoEffect.Expired, utcMs);
                // The caller supplies data, never a planner. A changed cut is not proof of material drift:
                // keep the exact live quote and let the trusted engine revalidate on a fresh cut.
                if (observedCut != Db.LastOperationId) return status;
                if (plan == null) return Close(k, row, AtomicNoEffect.Requote, utcMs);
                if (!AtomicIntentCodec.Fits(plan.Facts, AtomicIntentCodec.MaxFacts) ||
                    !AtomicIntentCodec.Fits(plan.Result, AtomicIntentCodec.MaxResult)) return Base(k, row, AtomicIntentStatus.Refused);
                Append(new AtomicIntentFrame { Key = k, Frame = AtomicFrame.Applied, Kind = row.Open.Kind,
                    Facts = AtomicIntentCodec.Copy(plan.Facts) }, AtomicIntentCodec.Copy(plan.Result), utcMs);
                _leases.Remove(actor);
                return Inspect(k, ReadRow(k), route, now);
            }
        }

        internal AtomicIntentReply CancelOrGetResult(Guid actor, AtomicIntentKey k, Guid route, long utcMs)
        {
            lock (_tx.SyncRoot)
            {
                var error = Admit(actor, k, route);
                if (error != null) return error;
                var row = ReadRow(k);
                var status = Inspect(k, row, Guid.Empty, 0);
                if (status.Status != AtomicIntentStatus.PendingNoLiveTicket && status.Status != AtomicIntentStatus.NotOpenAtCut) return status;
                if (utcMs <= 0) return Base(k, row, AtomicIntentStatus.Refused);
                if (!CanAppend(k)) return Base(k, row, AtomicIntentStatus.Unavailable);
                return Close(k, row, AtomicNoEffect.Cancelled, utcMs);
            }
        }
        private AtomicIntentReply Close(AtomicIntentKey k, AtomicStreamRow row, AtomicNoEffect why, long utcMs)
        {
            Append(new AtomicIntentFrame { Key = k, Kind = row.Open?.Kind ?? 0, Frame = AtomicFrame.NoEffect, Reason = why },
                Array.Empty<byte>(), utcMs);
            _leases.Remove(k.Actor);
            return Inspect(k, ReadRow(k), Guid.Empty, 0);
        }

        // Private A11's new producer opts into an exact packed-checkpoint footprint.
        // Do not impose it on the existing inline command/replay grammar.
        internal bool HasCapacityForIntentAndEffects(AtomicIntentKey k, int effectSidecars) =>
            System.Threading.Monitor.IsEntered(_tx.SyncRoot) && effectSidecars >= 0 && effectSidecars <= CheckpointWriter.MaxSidecarEntries &&
            CheckpointWriter.HasSidecarRoom(Db, effectSidecars + (Db.Sidecars.ContainsKey(RowKey(k)) ? 0 : 1));

        private bool CanAppend(AtomicIntentKey k) => Db.LastOperationId != ulong.MaxValue && Db.DomainRevision != uint.MaxValue &&
            (Db.Sidecars.Count < WorldDatabase.MaxInlineSidecarEntries || Db.Sidecars.ContainsKey(RowKey(k)));

        // Preflight semantic validation before I/O, then apply those same bytes after fsync on the existing writer.
        private void Append(AtomicIntentFrame f, byte[] result, long utcMs)
        {
            var rec = new WalRecord { OperationId = checked(Db.LastOperationId + 1), OpKind = (ushort)OpKind,
                PlayerId = f.Key.Actor, ClientRequestGuid = f.Key.IntentId, UtcMs = utcMs, Facts = AtomicIntentCodec.Frame(f), Receipt = result };
            Reduce(rec, apply: false);
            _tx.Wal.AppendAndApply(rec, id => { Reduce(rec, apply: true); _tx.AdvanceOpLocked(id); });
        }

        public void ApplyReplay(WalRecord rec)
        {
            lock (_tx.SyncRoot) Reduce(rec, apply: true);
        }
        private void Reduce(WalRecord rec, bool apply)
        {
            if ((Db.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 || rec == null ||
                rec.OpKind != (ushort)OpKind || rec.OperationId != checked(Db.LastOperationId + 1) || rec.UtcMs <= 0 ||
                !AtomicIntentCodec.Fits(rec.Receipt, AtomicIntentCodec.MaxResult)) throw AtomicIntentCodec.Bad();
            var f = AtomicIntentCodec.Frame(rec.Facts); var k = f.Key;
            if (!CanAppend(k) || rec.PlayerId != k.Actor || rec.ClientRequestGuid != k.IntentId || k.Lineage != ReadLineage(Db) ||
                !Guid.TryParse(Db.WorldId, out var world) || world != k.WorldId || Db.WorldEpoch != k.WorldEpoch ||
                !Db.Players.ContainsKey(k.Actor)) throw AtomicIntentCodec.Bad();
            var row = ReadRow(k);
            if (row.LastClosed == ulong.MaxValue || k.Sequence != row.LastClosed + 1 ||
                f.Frame != AtomicFrame.Applied && rec.Receipt.Length != 0) throw AtomicIntentCodec.Bad();
            if (f.Frame == AtomicFrame.Open)
            {
                if (row.Open != null || !_domains.TryGetValue(f.Kind, out var reducer)) throw AtomicIntentCodec.Bad();
                reducer.ValidateOpen(k, f.Request, f.Terms);
                row.Open = f; row.OpenOperation = rec.OperationId;
            }
            else
            {
                if (row.Open == null)
                {
                    if (f.Frame != AtomicFrame.NoEffect || f.Kind != 0 || f.Reason != AtomicNoEffect.Cancelled)
                        throw AtomicIntentCodec.Bad();
                }
                else if (!k.Equals(row.Open.Key) || f.Kind != row.Open.Kind) throw AtomicIntentCodec.Bad();
                if (f.Frame == AtomicFrame.Applied)
                {
                    if (!_domains.TryGetValue(f.Kind, out var handler)) throw AtomicIntentCodec.Bad();
                    handler.Validate(Db, k, rec.OperationId, rec.UtcMs, row.Open.Request, row.Open.Terms, f.Facts, rec.Receipt);
                    if (apply) handler.Apply(Db, k, rec.OperationId, rec.UtcMs, row.Open.Request, row.Open.Terms, f.Facts, rec.Receipt);
                }
                row.LastClosed = k.Sequence; row.LastId = k.IntentId; row.ClosedOperation = rec.OperationId;
                row.ClosedKind = f.Kind; row.ClosedAs = f.Frame; row.Reason = f.Reason;
                row.ClosedRequest = row.Open != null && _domains[f.Kind] is IAtomicBoundRequestDomain ? row.Open.Request : null;
                row.Result = rec.Receipt; row.Open = null; row.OpenOperation = 0;
            }
            if (apply) Db.Sidecars[RowKey(k)] = AtomicIntentCodec.Row(row);
        }
    }
}
