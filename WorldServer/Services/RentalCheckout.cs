using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // A public view contains only projection data, not the payer, the crew's
    // account balance, the quote token or the EO fingerprint.
    internal readonly struct RentalView
    {
        internal readonly Guid Vessel;
        internal readonly ushort Boat;
        internal readonly int Scene, Port, Berth, Currency, Daily, Day, Charges;
        internal readonly uint Revision;
        internal readonly bool Active, InArrears;

        internal RentalView(RentalLease l)
        {
            Vessel = l.Vessel; Boat = l.Boat; Scene = l.Terms.Scene; Port = l.Terms.Port;
            Berth = l.Terms.Berth; Currency = l.Terms.Currency; Daily = l.Terms.Daily;
            Day = l.Day; Charges = l.Charges; Revision = l.Revision;
            Active = l.Active; InArrears = l.Change == RentalChange.Arrears;
        }
    }

    internal readonly struct RentalIntent
    {
        internal readonly Guid Request;
        internal readonly int Scene;
        internal readonly bool Return;

        internal RentalIntent(Guid request, int scene, bool returning)
        { Request = request; Scene = scene; Return = returning; }

        internal bool Matches(RentalLease lease) => lease.Terms.Scene == Scene &&
            (Return ? lease.Change == RentalChange.Return : lease.Change == RentalChange.Rent);
    }

    internal readonly struct RentalOffer
    {
        internal readonly Guid Request, Token;
        internal readonly int Day, Debit, Currency, Scene;
        internal RentalOffer(Guid request, Guid token, int day, int debit, RentalLease lease)
        { Request = request; Token = token; Day = day; Debit = debit; Currency = lease.Terms.Currency; Scene = lease.Terms.Scene; }
    }

    // Trust boundary: called only by a host-side adapter which has authenticated this
    // session, matched the authored native sign/hull, confirmed the active EO profile
    // and fenced simulation. The adapter supplies a snapshot of the actual sign fact,
    // not a caller-controlled price or a generic "true" from the client's bool.
    internal interface IRentalNativeAuthority
    {
        bool IsLive(WorldClientSession session);
        bool IsReady { get; }
        bool VerifySign(WorldClientSession session, int scene, int port, int berth, int observedDay,
            byte releaseProfile, string settingsDigest, Guid returningVessel, uint generation);
    }

    // Candidate workflow. No host instantiates this until the native authority and
    // replication adapters exist. All methods run under the existing WAL lock so
    // callbacks must be local, bounded and may not send messages or mutate the world.
    internal sealed class RentalCheckout
    {
        private const long OfferLifetimeMs = 8000;
        private sealed class Pending
        {
            internal WorldClientSession Actor;
            internal RentalLease Lease;
            internal RentalOffer Offer;
            internal long ExpiresAt;
            internal uint Generation;
            internal ulong Epoch, AuthorityStamp;
            internal RentalReturnBasis ReturnBasis;
        }

        private readonly WalTransactionService _tx;
        private readonly RentalWal _ledger;
        private readonly ServerModCompatCoordinator _market;
        private readonly IRentalNativeAuthority _native;
        private readonly Dictionary<int, RentalTariff124> _approved = new Dictionary<int, RentalTariff124>();
        private readonly Dictionary<uint, Pending> _pending = new Dictionary<uint, Pending>();
        private readonly List<uint> _expired = new List<uint>();
        private readonly struct Due
        {
            internal readonly int Scene;
            internal readonly uint Revision;
            internal Due(int scene, uint revision) { Scene = scene; Revision = revision; }
        }
        private readonly Queue<Due> _due = new Queue<Due>();
        private int _scheduledDay;

        internal RentalCheckout(WalTransactionService tx, IRentalNativeAuthority authority, IEnumerable<RentalTariff124> tariffs,
            ServerModCompatCoordinator market = null)
        {
            _tx = tx ?? throw new ArgumentNullException(nameof(tx));
            _native = authority ?? throw new ArgumentNullException(nameof(authority));
            if (tx.IsReadOnly) throw new InvalidOperationException("Rental checkout requires a writable WAL.");
            _ledger = new RentalWal(tx);
            _market = market;
            foreach (var t in tariffs ?? throw new ArgumentNullException(nameof(tariffs)))
            {
                if (t == null || !t.Verified(out _) || _approved.ContainsKey(t.Scene))
                    throw new InvalidDataException("Invalid or duplicate authored rental tariff.");
                _approved.Add(t.Scene, t.Copy());
            }
        }

        private static string Key(int id) => RentalLease.Prefix + id.ToString(CultureInfo.InvariantCulture);
        private WorldDatabase Db => _tx.Database;

        private bool TryGetCurrentTerms(RentalTariff124 source, out RentalTariff124 terms)
        {
            terms = null;
            if (source.DurableProfile != 1)
                return _market != null && _market.TryPriceOpenWorldRental(Db, source, out terms);
            // Historical 1.0.2 authored-price workflow only.
            terms = source;
            return terms.FxDay == Db.GameDay;
        }

        private bool StillPriced(RentalLease l) => l.Change == RentalChange.Return ||
            _approved.TryGetValue(l.Terms.Scene, out var source) && TryGetCurrentTerms(source, out var terms) &&
            terms.FxDay == l.Terms.FxDay && terms.GoldRate == l.Terms.GoldRate && terms.HomeRate == l.Terms.HomeRate;

        private void Expire(long now)
        {
            foreach (var pair in _pending)
                if (pair.Value.Epoch != Db.WorldEpoch || pair.Value.ExpiresAt <= now || pair.Value.Lease.Day != Db.GameDay || !_native.IsLive(pair.Value.Actor))
                    _expired.Add(pair.Key);
            foreach (uint id in _expired) _pending.Remove(id);
            _expired.Clear();
        }

        internal bool TryOffer(WorldClientSession session, RentalIntent intent, long now, out RentalOffer offer)
        {
            offer = default;
            lock (_tx.SyncRoot)
            {
                if (!_native.IsReady || session == null || intent.Request == Guid.Empty || now < 0 ||
                    !_native.IsLive(session) || !_approved.TryGetValue(intent.Scene, out var tariff) ||
                    _tx.Receipts.TryGet(session.PlayerId, intent.Request, now, out _) ||
                    !Db.Players.TryGetValue(session.PlayerId, out var payer)) return false;
                Expire(now);
                if (_pending.TryGetValue(session.SessionId, out var prior))
                {
                    if (StillPriced(prior.Lease) && SameReturnEvidence(prior))
                    {
                        if (prior.Offer.Request != intent.Request || prior.Actor != session || !intent.Matches(prior.Lease)) return false;
                        offer = prior.Offer;
                        return true;
                    }
                    _pending.Remove(session.SessionId);
                }

                var lease = Db.Sidecars.TryGetValue(Key(intent.Scene), out var raw) ? RentalLease.Decode(raw) : null;
                if (lease?.Revision == uint.MaxValue) return false;
                uint generation = 0;
                RentalLease next;
                if (intent.Return)
                {
                    if (lease == null || !lease.Active || lease.Payer != session.PlayerId ||
                        lease.Terms.Port != tariff.Port || lease.Terms.Berth != tariff.Berth ||
                        lease.Terms.DurableProfile != tariff.DurableProfile || lease.Terms.SettingsDigest != tariff.SettingsDigest ||
                        !Db.Vessels.TryGetValue(lease.Vessel, out var ship)) return false;
                    generation = ship.Generation;
                    next = lease.Copy();
                    next.Change = RentalChange.Return;
                }
                else
                {
                    if (lease?.Active == true || !TryGetCurrentTerms(tariff, out tariff)) return false;
                    next = new RentalLease
                    {
                        Terms = tariff, Vessel = Guid.NewGuid(), Boat = Db.AllocateClonedBoatIndex(),
                        Payer = session.PlayerId, Crew = payer.CrewId, Change = RentalChange.Rent,
                    };
                }
                next.Day = Db.GameDay;
                next.Revision = (lease?.Revision ?? 0) + 1;
                // The live sign is independent from the payer's UI. Modern returns also require
                // actual condition and a same-world exchange rate, never just parked + no hull damage.
                if (!_ledger.CanConfirm(session,next) || !SignMatches(session, next, generation) ||
                    !CaptureReturn(session, next, generation, out var basis, out var stamp) ||
                    !_ledger.TryPreview(session, next, out int debit, basis)) return false;
                offer = new RentalOffer(intent.Request, Guid.NewGuid(), next.Day, debit, next);
                _pending.Add(session.SessionId, new Pending { Actor = session, Lease = next, Offer = offer,
                    Epoch = Db.WorldEpoch, Generation = generation, ReturnBasis = basis, AuthorityStamp = stamp, ExpiresAt = now >= long.MaxValue - OfferLifetimeMs ? long.MaxValue : now + OfferLifetimeMs });
                return true;
            }
        }

        private bool CaptureReturn(WorldClientSession payer, RentalLease lease, uint generation,
            out RentalReturnBasis basis, out ulong authorityStamp)
        {
            basis = null; authorityStamp = 0;
            if (lease.Change != RentalChange.Return || lease.Terms.DurableProfile == 1) return true;
            return _native is IRentalReturnAuthority witness &&
                witness.TryObserveReturn(payer,lease.Vessel,generation,out basis,out authorityStamp) &&
                authorityStamp != 0 && basis != null && basis.Generation == generation &&
                basis.TryFees(lease.Terms.Price,out _) && _market != null &&
                _market.MatchesRentalReturnRate(Db,lease.Terms,basis);
        }

        private bool SameReturnEvidence(Pending p) => p.ReturnBasis == null ||
            CaptureReturn(p.Actor,p.Lease,p.Generation,out var current,out var stamp) &&
            p.AuthorityStamp == stamp && p.ReturnBasis.Encode().SequenceEqual(current.Encode());

        private bool SignMatches(WorldClientSession player, RentalLease lease, uint generation)
        {
            var t = lease.Terms;
            bool returning = lease.Change == RentalChange.Return;
            return (!returning || Db.Vessels.TryGetValue(lease.Vessel, out var v) && v.Generation == generation) &&
                _native.VerifySign(player, t.Scene, t.Port, t.Berth, lease.Day, t.DurableProfile, t.SettingsDigest,
                    returning ? lease.Vessel : Guid.Empty, generation);
        }

        // Retries use private receipt lookup, never reconstruct a new transaction
        // using an expired confirmation token.
        internal OperationReceiptMsg Confirm(WorldClientSession session, RentalIntent intent, Guid token,
            int acceptedDebit, long now, out RentalView view)
        {
            view = default;
            lock (_tx.SyncRoot)
            {
                if (!_native.IsReady || session == null || !_native.IsLive(session) || token == Guid.Empty || now < 0)
                    return null;
                Expire(now);
                if (!_pending.TryGetValue(session.SessionId, out var p) || p.Actor != session ||
                    p.Offer.Token != token || p.Offer.Request != intent.Request || !intent.Matches(p.Lease) ||
                    acceptedDebit != p.Offer.Debit || !SignMatches(session, p.Lease, p.Generation))
                    return null;
                _pending.Remove(session.SessionId);
                if (!StillPriced(p.Lease) || !SameReturnEvidence(p)) return null;
                var result = _ledger.Confirm(session, intent.Request, p.Lease, acceptedDebit, now, p.ReturnBasis);
                if (result != null) view = new RentalView(p.Lease);
                return result;
            }
        }

        internal bool TryStatus(WorldClientSession session, RentalIntent intent, long now, out RentalView view)
        {
            view = default;
            lock (_tx.SyncRoot)
            {
                if (session == null || !_native.IsLive(session) ||
                    !_tx.Receipts.TryGet(session.PlayerId, intent.Request, now, out var record) ||
                    record.OpKind != (ushort)WalOpKind.EconomyRental || record.ResultPayload == null ||
                    record.ResultPayload.Length != RentalLease.Size + sizeof(int)) return false;
                var lease = RentalLease.Decode(record.ResultPayload.Take(RentalLease.Size).ToArray());
                if (lease.Payer != session.PlayerId || !intent.Matches(lease)) return false;
                view = new RentalView(lease);
                return true;
            }
        }

        private IEnumerable<RentalLease> Leases()
        {
            foreach (var pair in Db.Sidecars)
                if (pair.Key.StartsWith(RentalLease.Prefix, StringComparison.Ordinal))
                {
                    var lease = RentalLease.Decode(pair.Value);
                    if (lease.Key != pair.Key) throw new InvalidDataException("Misdirected rental lease.");
                    yield return lease;
                }
        }

        internal RentalView[] Baseline()
        {
            lock (_tx.SyncRoot)
                // Observer state is authoritative storage, not evidence that the observer can rent.
                // Rejoining before a native sign loads must not make an already paid ship vanish.
                return Leases().Where(l => l.Active).OrderBy(l => l.Terms.Scene)
                    .Select(l => new RentalView(l)).ToArray();
        }

        // Called by the host clock lane, with no client-supplied day. Each tick
        // commits at most one installment. A lease is queued once per day and
        // resumes on the next ready tick after load. One immutable view per commit.
        internal bool TryAdvance(long now, out RentalView view)
        {
            view = default;
            lock (_tx.SyncRoot)
            {
                // The sign authority gates NEW player actions, not installments of an
                // already signed contract. An empty world can advance its server day, too.
                if (now < 0) return false;
                if (_scheduledDay != Db.GameDay)
                {
                    _due.Clear();
                    _scheduledDay = Db.GameDay;
                    foreach (var l in Leases().Where(l => l.Active).OrderBy(l => l.Terms.Scene))
                        if (_scheduledDay - l.Terms.FxDay >= 20L * (l.Charges + 1L))
                            _due.Enqueue(new Due(l.Terms.Scene, l.Revision));
                }
                while (_due.Count > 0)
                {
                    var target = _due.Peek();
                    var result = _ledger.Collect(Guid.NewGuid(), target.Scene, target.Revision, now);
                    // Do not discard the due revision before a pre-commit failure. The
                    // underlying WAL still dictates recovery for an ambiguous write.
                    _due.Dequeue();
                    if (result == null) continue;
                    var updated = RentalLease.Decode(result.ResultPayload.Take(RentalLease.Size).ToArray());
                    view = new RentalView(updated);
                    if (updated.Change == RentalChange.Collect &&
                        _scheduledDay - updated.Terms.FxDay >= 20L * (updated.Charges + 1L))
                        _due.Enqueue(new Due(updated.Terms.Scene, updated.Revision));
                    return true;
                }
                return false;
            }
        }
    }
}
