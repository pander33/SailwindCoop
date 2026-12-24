using System;
using System.IO;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    // The 1.0.6 loader reads a port only when its supply row is present, then takes the length of
    // that port's known-price row without a null check. Prices are computed from the supply. Demand
    // is created by the scene and drawn again every day, so a port without a row keeps valid demand.
    private static void VerifyPortableMarketCopy(Assembly plugin, object native)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var type = native.GetType();
        var supply = type.GetField("marketsSupply");
        var prices = type.GetField("marketsKnownPrices");
        var demand = type.GetField("portDemands");
        var report = prices.FieldType.GetElementType().GetElementType();
        object[] before = { supply.GetValue(native), prices.GetValue(native), demand.GetValue(native) };
        var serialize = plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true).GetMethod("SerializeContainer", hidden);
        var verify = plugin.GetType("SailwindCoop.Sync.PortableTransferAuthoring", true).GetMethod("VerifyNativeCopy", hidden);
        void Fill(float changed, bool withPrices, int rows)
        {
            var stock = new float[34][];
            stock[2] = new[] { 1.5f, changed, 0f, 40.25f }.Take(rows).ToArray();
            stock[33] = new[] { 7f };
            var known = Array.CreateInstance(report.MakeArrayType(), 34);
            if (withPrices) known.SetValue(Array.CreateInstance(report, 0), 2);
            known.SetValue(Array.CreateInstance(report, 0), 33);
            supply.SetValue(native, stock);
            prices.SetValue(native, known);
            demand.SetValue(native, new int[0][]);
        }
        byte[] Bytes() => (byte[])serialize.Invoke(null, new[] { native });
        void Refused(byte[] bytes, string what)
        {
            Fill(-3f, true, 4);
            try { verify.Invoke(null, new object[] { native, bytes }); }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException failure)
            {
                Assert(failure.Message.IndexOf("port", StringComparison.OrdinalIgnoreCase) >= 0,
                    "The refusal does not name the port data for " + what + ": " + failure.Message);
                return;
            }
            throw new Exception("The Solo copy verifier accepted " + what + ".");
        }
        try
        {
            Fill(-3f, true, 4);
            byte[] valid = Bytes();
            Fill(-3f, true, 4);
            verify.Invoke(null, new object[] { native, valid });

            Fill(-2f, true, 4); Refused(Bytes(), "a changed supply quantity");
            Fill(-3f, true, 3); Refused(Bytes(), "a shortened supply row");
            Fill(-3f, false, 4); Refused(Bytes(), "a supplied port without a known-price row");
            Fill(-3f, true, 4); ((float[][])supply.GetValue(native))[33] = null; Refused(Bytes(), "a lost port");
            Fill(-3f, true, 4); ((float[][])supply.GetValue(native))[4] = new[] { 1f }; Refused(Bytes(), "an extra port");
            Fill(-3f, true, 4); supply.SetValue(native, null); Refused(Bytes(), "no supplies at all");
            Fill(-3f, true, 4); demand.SetValue(native, null); Refused(Bytes(), "a missing demand table, which stops the loader");
            Fill(-3f, true, 4); demand.SetValue(native, new[] { new[] { 0, 0 } }); Refused(Bytes(), "blank demand over the scene's own");
        }
        finally
        {
            supply.SetValue(native, before[0]);
            prices.SetValue(native, before[1]);
            demand.SetValue(native, before[2]);
        }
    }

    private static void VerifyNativeCopyQualification()
    {
        var plugin = Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var profiles = plugin.GetType("SailwindCoop.Net.SailwindBuildProfile", true);
        var qualifies = plugin.GetType("SailwindCoop.Sync.PortableTransferAuthoring", true).GetMethod("QualifiesNativeCopy", hidden);
        Assert(qualifies != null, "The Solo copy writer has no single build decision");
        object Profile(string version, string assembly) => profiles.GetMethod("FindClient", hidden)
            .Invoke(null, new[] { version, profiles.GetField(assembly, hidden).GetRawConstantValue() });
        Guid Module(object profile) => (Guid)profile.GetType().GetField("ModuleId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(profile);
        bool Ask(Guid module, object observed) => (bool)qualifies.Invoke(null, new[] { module, observed });
        object v103 = Profile("1.0.3", "Assembly103"), v105 = Profile("1.0.5", "Assembly105"), v106 = Profile("1.0.6", "Assembly106");
        Assert(Ask(Module(v103), v103), "Sailwind 1.0.3 lost its verified Solo copy");
        Assert(Ask(Module(v106), v106), "The exact verified Sailwind 1.0.6 must support an experimental Solo copy in every edition");
        var constructor = profiles.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        object badHash = constructor.Invoke(new object[] { "1.0.6", "27613042", new string('0', 64),
            Module(v106).ToString(), Enum.ToObject(constructor.GetParameters()[4].ParameterType, 0), "", "" });
        Assert(!Ask(Module(v106), null) && !Ask(Module(v106), v105) && !Ask(Guid.NewGuid(), v106) &&
            !Ask(Module(v106), badHash),
            "An unobserved build or mismatched module/hash was accepted as 1.0.6");
        Assert(!Ask(Module(v105), v105), "Sailwind 1.0.5 was never checked and must stay closed");
    }
}
