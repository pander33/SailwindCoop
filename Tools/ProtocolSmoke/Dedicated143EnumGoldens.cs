using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace ProtocolSmoke
{
    internal static class Dedicated143EnumGoldens
    {
        internal static void Run(List<string> failures)
        {
            // Ordered flag names are numbered by bit index, independent of source enum order.
            // Retired slots remain protected: their absence from live samples does not free an ID.
            Flags<HelloExtClientFeatures>(failures,
                "None CargoStorageAge AuthoritativeCargoCarrierFees EoMarketSettings DeckHandoverFence " +
                "CreditNativeMissionFence BubbleModProducers VanillaExchange PreparedMissionDelivery CrewPreparedMissionDelivery " +
                "PreparedMissionReputationFence ReleasedMissionDelivery BoundMissionCargo VanillaWarehouseCheckout VanillaShelfReservations " +
                "ScopedAuthorityV1 NativeRescueV2 ExactMoneyOffers CrestAtomicFollowerClock NativeLampSocketsV1 " +
                "MissionPortPolicy NativeShelfCheckoutV1 NativeWallsV1 HandTransfersV1 CanonicalMissionAcceptV1 " +
                "AtomicNativeShipyardV1 AtomicStarterSetV1 NativeOnsenPurchaseV1 PreparedMissionHistory DedicatedCaulkV1 " +
                "NativeConsumptionV1 ScopedItemStreamsV1 AtomicNativeWaterV1");
            Flags<HelloExtServerFlags>(failures,
                "None AllowSteamFriendJoin AllowSleepFastForward ReadOnlyAccess TradeBookQuotes " +
                "AuthoritativeCargoTrade HorizonVisual CrestVisualPrewarm WorldContent CargoPriceGrid " +
                "VerifiedCargoCondition NoMissionDeadline ExactMoneyOffers EconomyNativeQuotes124 CrestAtomicFollowerClock " +
                "AtomicCargoCredit StampedNpcBoats CargoStorageAge AuthoritativeCargoCarrierFees EoMarketSettings " +
                "DeckHandoverFence CharacterOnDisconnect VanillaExchange BubbleModProducers PreparedMissionDelivery " +
                "CrewPreparedMissionDelivery PreparedMissionReputationFence VanillaWarehouseStockFence ReleasedMissionDelivery BoundMissionCargo " +
                "VanillaWarehouseCheckout VanillaShelfReservations ScopedAuthorityV1");
            Values<WorldAdminSubType>(failures,
                "None=0 StatusQuery=1 StatusReply=2 SaveNow=3 Drain=4 " +
                "Kick=5 Ban=6 ImportOwner=7 PauseToggle=8 EconomyAuthority=9 " +
                "DebugForceStorm=10 CommandResult=100 EconomyOfficePayWages=150 ClassicCarrierTransactions=151 EconomyOfficeWagesOrder=152 " +
                "EconomyOfficeWagesProposal=153 EconomyOfficeWagesResult=154 ClassicNativeRental=157 ClassicLanCarrier=161 VanillaExchange=162 " +
                "VanillaExchangeResult=163 CanonicalMissionAcceptV1=164 CanonicalMissionAcceptResultV1=165 PreparedMissionHistory=168 NativeOnsenPurchaseV1=174 " +
                "NativeOnsenPurchaseResultV1=175 NativeShelfCheckoutIntentV1=182 NativeShelfCheckoutResultV1=183 NativeShelfCheckoutStockV1=184");
            Values<NativeDomainContract>(failures,
                "None=0 Meals=1 Water=2 Charts=4 Freight=8 " +
                "All=15");
            Values<DiceAction>(failures,
                "Place=0 Join=1 Leave=2 Ready=3 Start=4 " +
                "Roll=5 SetHeldMask=6 Bank=7 Pause=8 ResumeReady=9 " +
                "CancelVote=10 Remove=11 Rematch=12 RequestBaseline=13 Presence=14 " +
                "SetStake=15 SetMode=16 LiarBid=17 LiarChallenge=18 LiarNext=19");
            Values<DiceResultKind>(failures, "Applied=0 AlreadyApplied=1 ResyncNeeded=2");
            Values<MoneyOfferKind>(failures,
                "Offer=0 Withdraw=1 Take=2 OfferExact=3 WithdrawExact=4 " +
                "TakeExact=5 ReceivedExact=6 UnavailableExact=7 UpgradeRequiredExact=8");
            Values<ModBubbleControlSubType>(failures,
                "VesselLinkLease=100 VesselLinkRelease=101 ModWorldStatusList=102 SceneAuthorityRequest=103 WorldExecutorReady=104 " +
                "ScopeAuthorityChanged=105");
        }

        private static void Flags<T>(List<string> failures, string names) where T : struct, Enum
        {
            var slots = names.Split(' ');
            for (int i = 0; i < slots.Length; ++i)
                Check<T>(failures, slots[i], i == 0 ? 0u : 1u << (i - 1));
        }

        private static void Values<T>(List<string> failures, string slots) where T : struct, Enum
        {
            foreach (string slot in slots.Split(' '))
            {
                string[] fields = slot.Split('=');
                Check<T>(failures, fields[0], uint.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        private static void Check<T>(List<string> failures, string name, uint number) where T : struct, Enum
        {
            if (!Enum.IsDefined(typeof(T), name) || !Enum.TryParse<T>(name, out var value) ||
                Convert.ToUInt32(value) != number)
                failures.Add("Dedicated 143 enum slot drift: " + typeof(T).Name + "." + name + " != " + number);
        }
    }
}
