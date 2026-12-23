using System;
using System.Collections.Generic;
using System.Linq;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        // The odd coin goes to the first winning seat. Closing claims already contain the exact remaining shares.
        private static DiceClaim[] DicePayoutClaims(DiceEscrow escrow, Guid[] winners)
        {
            if (escrow.Closing || winners == null || winners.Length == 0 || winners.Distinct().Count() != winners.Length ||
                !winners.All(pid => escrow.Claims.Any(c => c.Player == pid))) return escrow.Claims;
            int pot = escrow.Claims.Sum(c => c.Amount);
            return winners.Select((pid, i) =>
            {
                var seat = escrow.Claims.First(c => c.Player == pid);
                return new DiceClaim { Player = pid, Crew = seat.Crew, Amount = DiceWinnerShare(pot, winners.Length, i) };
            }).ToArray();
        }

        private static int DiceWinnerShare(int pot, int winners, int index) => pot / winners + (index == 0 ? pot % winners : 0);

        private static bool CoversRemainingPayout(DiceEscrow owed, DiceMatchResult result)
        {
            if (!owed.Closing || owed.MatchId != result.MatchId || owed.Mode != result.Mode || owed.Currency != result.Currency)
                return false;
            Guid[] winners = result.Winners();
            int pot = result.Stake * result.Seats.Length, pending = 0;
            // Payouts may have been partly released; the stored claims are a subsequence of whole winner shares.
            // History does not identify the original funding crews, so do not substitute current membership here.
            for (int i = 0; i < winners.Length && pending < owed.Claims.Length; i++)
                if (owed.Claims[pending].Player == winners[i])
                {
                    if (owed.Claims[pending].Amount != DiceWinnerShare(pot, winners.Length, i)) return false;
                    pending++;
                }
            return pending == owed.Claims.Length;
        }

        private bool CheckDiceFunding(DiceEscrow escrow, byte currency, DiceBalance[] changes)
        {
            var debits = new Dictionary<DiceWalletNotice, long>();
            foreach (var claim in escrow.Claims)
            {
                if (!_db.Players.TryGetValue(claim.Player, out var payer)) return false;
                DicePersonalRoutes(payer, out bool mayUsePersonal, out bool mayUseShared);
                if (claim.Crew == Guid.Empty ? !mayUsePersonal : !mayUseShared || payer.CrewId != claim.Crew) return false;
                var key = claim.Crew == Guid.Empty ? new DiceWalletNotice(claim.Player, DiceWalletKind.Personal)
                    : new DiceWalletNotice(claim.Crew, DiceWalletKind.Treasury);
                debits.TryGetValue(key, out long total);
                debits[key] = total + claim.Amount;
            }
            return changes.Length == debits.Count && changes.All(b =>
            {
                var key = new DiceWalletNotice(b.Id, b.Kind);
                if (!debits.TryGetValue(key, out long debit) || !ReferenceEquals(b.Wallet, DiceTargetWallet(b.Id, b.Kind)) ||
                    b.After < 0 || (long)b.Wallet[currency] - b.After != debit) return false;
                return debits.Remove(key);
            });
        }

        // Only a global single crew with shared treasury off can depend on the writer's host setting.
        // For all other recorded memberships the personal/reserve destination is unambiguous.
        private void DicePersonalRoutes(PlayerRecord player, out bool mayUsePersonal, out bool mayUseShared)
        {
            bool hasCrew = _db.Crews.TryGetValue(player.CrewId, out var c) && c != null;
            bool alwaysShared = hasCrew && c.UseSharedTreasury && (c.IsGlobalSingleCrew || c.IsExplicitTeam || c.MemberPlayerIds.Count > 1);
            mayUsePersonal = !alwaysShared;
            mayUseShared = hasCrew && (alwaysShared || c.IsGlobalSingleCrew);
        }

        private bool CheckDicePayout(DiceClaim[] due, DiceEscrow remaining, byte currency, DiceBalance[] changes)
        {
            var paid = new Dictionary<int[], long>();
            int pending = 0;
            foreach (var claim in due)
            {
                bool treasury = claim.Crew != Guid.Empty && _db.Crews.ContainsKey(claim.Crew);
                Guid id = treasury ? claim.Crew : claim.Player;
                // Facts pin the physical destination. The replay host's current single-crew setting is not evidence
                // of which of a player's two wallets was active when the original writer paid.
                bool personal = false, reserve = false;
                if (!treasury && _db.Players.TryGetValue(id, out var p)) DicePersonalRoutes(p, out personal, out reserve);
                var balance = changes.FirstOrDefault(b => b.Id == id && (treasury ? b.Kind == DiceWalletKind.Treasury :
                    personal && b.Kind == DiceWalletKind.Personal || reserve && b.Kind == DiceWalletKind.Reserve));
                bool Fits(int[] wallet)
                {
                    if (wallet == null) return false;
                    paid.TryGetValue(wallet, out long added);
                    return (long)wallet[currency] + added + claim.Amount <= int.MaxValue;
                }
                if (remaining != null && pending < remaining.Claims.Length && remaining.Claims[pending].Player == claim.Player)
                {
                    var held = remaining.Claims[pending++];
                    if (held.Crew != claim.Crew || held.Amount != claim.Amount) return false;
                    // A missing/full destination defers the entire share, never an arbitrary fraction. Without a
                    // physical route in the record do not derive one from today's host configuration.
                    if (balance != null ? Fits(balance.Wallet) : treasury ? Fits(DiceTargetWallet(id, DiceWalletKind.Treasury)) :
                        (personal || reserve) && (!personal || Fits(DiceTargetWallet(id, DiceWalletKind.Personal))) &&
                        (!reserve || Fits(DiceTargetWallet(id, DiceWalletKind.Reserve)))) return false;
                    continue;
                }
                if (balance == null || !Fits(balance.Wallet) || !ReferenceEquals(balance.Wallet, DiceTargetWallet(id, balance.Kind))) return false;
                paid.TryGetValue(balance.Wallet, out long sum);
                paid[balance.Wallet] = sum + claim.Amount;
            }
            return pending == (remaining?.Claims.Length ?? 0) && changes.Length == paid.Count && changes.All(b =>
                paid.TryGetValue(b.Wallet, out long amount) && (long)b.After - b.Wallet[currency] == amount);
        }

        private bool CheckDiceRelease(DiceEscrow old, DiceEscrow remaining, byte currency, DiceBalance[] changes)
        {
            if (CheckDicePayout(old.Claims, remaining, currency, changes)) return true;
            if (old.Closing || old.MatchId != Guid.Empty) return false;
            // A DES1 stake carried through promotion may pay a winner without recording its match. The old Release
            // format omitted the winner list. Accept exactly the possible splits of those seats (at most five).
            // Winners supplied by the released table are in seat order; the low-level legacy API also accepted
            // any winner order, which can determine who gets a remainder or a shared treasury's last free slot.
            var choices = new List<Guid>(old.Claims.Length);
            bool Matches()
            {
                if (choices.Count != 0 && CheckDicePayout(DicePayoutClaims(old, choices.ToArray()), remaining, currency, changes))
                    return true;
                foreach (var c in old.Claims)
                {
                    if (choices.Contains(c.Player)) continue;
                    choices.Add(c.Player);
                    if (Matches()) return true;
                    choices.RemoveAt(choices.Count - 1);
                }
                return false;
            }
            return Matches();
        }
    }
}
