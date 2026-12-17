using System;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDurableLayoutCombination()
    {
        const string baseline = "WST8\n", rescue = "DURABLE-RESCUE-1\n";
        const string lamp = "NATIVE-LAMP-SOCKETS-1\n", effects = "DURABLE-RESCUE-NATIVE-EFFECTS-1\n";
        const string walls = "NATIVE-WALLS-1\n";
        foreach (int mask in new[] { 0, 1, 2, 3, 5, 7, 10, 11, 15 })
        {
            var flags = (DurableWorldFeatures)mask;
            string expected = baseline + ((mask & 1) != 0 ? rescue : "") +
                ((mask & 2) != 0 ? lamp : "") + ((mask & 4) != 0 ? effects : "") + ((mask & 8) != 0 ? walls : "");
            Assert(Encoding.ASCII.GetString(DurableWorldLayout.Encode(flags)) == expected &&
                DurableWorldLayout.Decode(Encoding.ASCII.GetBytes(expected)) == flags,
                "canonical layout for enabled mask " + mask);
        }
        foreach (int mask in new[] { 4, 6, 8, 9, 12, 13, 14, 255 })
        {
            bool rejected = false;
            try { DurableWorldLayout.Encode((DurableWorldFeatures)mask); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "reject an unknown feature or rescue effects without rescue: " + mask);
        }
        foreach (string malformed in new[] { baseline + effects, baseline + walls, baseline + walls + lamp, baseline + lamp + effects,
            baseline + rescue + effects + lamp, baseline + rescue + rescue, baseline + "UNKNOWN\n" })
        {
            bool rejected = false;
            try { DurableWorldLayout.Decode(Encoding.ASCII.GetBytes(malformed)); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected, "invalid dependency, order, duplicate or unrecognized feature fails closed");
        }
    }
}
