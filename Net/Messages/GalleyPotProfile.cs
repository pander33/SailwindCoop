using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Actor observes the mod recipe through its public/verified readers. The server still owns
    // the pot, native nutrients, time budget, player, commit and replay. No locally applied sip.
    internal readonly struct GalleyPotProfile
    {
        internal const byte Schema = 1;
        internal const int Bytes = 2 + sizeof(uint) + 5 * sizeof(float);
        // 0 Better Stoves only; 1 Vittles normal; 2 watered rum; 3 grog.
        internal readonly byte Mode;
        internal readonly uint StateRevision;
        internal readonly float DrinkFraction, AlcoholPerWater, MeanHydrationDelta, DishExtra, Done;
        internal GalleyPotProfile(byte mode, float fraction, float alcohol, float hydration, float extra, float done, uint revision = 0)
        { StateRevision = revision; Mode = mode; DrinkFraction = fraction; AlcoholPerWater = alcohol; MeanHydrationDelta = hydration; DishExtra = extra; Done = done; }
        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        internal bool Valid => (Mode != 0 || StateRevision == 0) && Mode <= 3 && DrinkFraction >= 0 && Finite(DrinkFraction) && Finite(AlcoholPerWater) &&
            Finite(MeanHydrationDelta) && DishExtra >= 0 && Finite(DishExtra) && Done >= 0 && Done <= 1 &&
            (Mode == 1 || (DrinkFraction == 0 && AlcoholPerWater == 0 && MeanHydrationDelta == 0 && DishExtra == 0 && Done == 0));
        internal GalleyPotProfile WithRevision(uint revision) => new GalleyPotProfile(Mode, DrinkFraction, AlcoholPerWater, MeanHydrationDelta, DishExtra, Done, revision);
        internal bool SameServing(GalleyPotProfile p) => Mode == p.Mode && DrinkFraction == p.DrinkFraction && AlcoholPerWater == p.AlcoholPerWater && MeanHydrationDelta == p.MeanHydrationDelta && DishExtra == p.DishExtra && Done == p.Done;
        internal void Write(NetDataWriter w)
        { w.Put(Schema); w.Put(Mode); w.Put(DrinkFraction); w.Put(AlcoholPerWater); w.Put(MeanHydrationDelta); w.Put(DishExtra); w.Put(Done); w.Put(StateRevision); }
        internal static GalleyPotProfile Read(NetDataReader r) =>
            new GalleyPotProfile(r.GetByte(), r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetUInt());
    }
}
