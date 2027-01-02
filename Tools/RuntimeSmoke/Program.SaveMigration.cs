using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    private static void RunSaveMigrationTests()
    {
        Test("Save compatibility C10: an older numeric-only offer cannot authorize native Kemy slots", () => WithRuntimeAssembly(a =>
        {
            const BindingFlags all = BindingFlags.Static|BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
            var options = Activator.CreateInstance(a.GetType("SailwindCoop.Net.SpawnOptionsMsg",true));
            options.GetType().GetField("ExtraKnownPrefabs").SetValue(options,new[]{830,831,832});
            var check = a.GetType("SailwindCoop.Sync.LegacyGuestCharacter",true).GetMethod("IsKnownWorldPrefab",all);
            bool Known(int id) => (bool)check.Invoke(null,new object[]{options,id});
            var endpoints=a.GetType("SailwindCoop.ModApi.ModApiRuntime",true).GetField("Endpoints",all).GetValue(null);
            var reset=endpoints.GetType().GetMethod("ResetForDedicatedHandshake",all);
            var entry=a.GetType("SailwindCoop.Net.NegotiatedModApiEntry",true);
            void Negotiate(uint flags)
            {
                var row=Activator.CreateInstance(entry);
                var hash=a.GetType("SailwindCoop.Net.ModIdHasher",true).GetMethod("ComputeModId",all);
                entry.GetField("ModId").SetValue(row,hash.Invoke(null,new object[]{"com.larsonlogistics.sailwind.navsuite"}));
                entry.GetField("SchemaVersion").SetValue(row,(ushort)1); entry.GetField("NegotiatedFlags").SetValue(row,flags);
                var rows=Array.CreateInstance(entry,1);rows.SetValue(row,0);reset.Invoke(endpoints,new object[]{rows,2u,Guid.NewGuid()});
            }
            try
            {
                Negotiate(0); Assert(!Known(830),"ID alone must not authorize old data");
                var admitted = check.DeclaringType.GetMethod("IsKnownAdmittedWorldPrefab", all);
                bool CandidateKnown(int id, bool offered) => (bool)admitted.Invoke(null,new object[]{options,id,offered});
                Assert(CandidateKnown(45256,true) && !CandidateKnown(45256,false) && !CandidateKnown(830,true),
                    "the admitted directory supplies high IDs omitted from the bounded hint; exact Kemy negotiation still applies");
                Negotiate(0x40100u); Assert(Known(830) && Known(831) && Known(832),"same catalog on both sides");
                Negotiate(0x40300u); Assert(!Known(831),"inactive status must override an otherwise valid row");
            }
            finally { endpoints.GetType().GetMethod("Clear",all).Invoke(endpoints,null); }
        }));
        Test("Save compatibility C10: proof only echoed for an exact new directed offer", () => WithRuntimeAssembly(a=>
        {
            const BindingFlags all=BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic;
            var wire=a.GetType("SailwindCoop.Net.EmbeddedLegacyBeltWire",true);
            var opt=Activator.CreateInstance(a.GetType("SailwindCoop.Net.SpawnOptionDto",true));
            var t=opt.GetType();
            t.GetField("OptionId").SetValue(opt,(byte)1);t.GetField("Kind").SetValue(opt,(byte)2);
            var select=wire.GetMethod("SelectionId",all);
            byte Select(bool legacy)=>(byte)select.Invoke(null,new object[]{opt,legacy});
            Assert(Select(true)==1 && Select(false)==1,"old server gets original option ID");
            t.GetField("HullName").SetValue(opt,"coop:lossless-belt-v1");
            Assert(Select(true)==129 && Select(false)==1,"new server gets proof only for auto-import");
            t.GetField("Kind").SetValue(opt,(byte)0);
            Assert(Select(true)==1,"normal dedicated choice never overloads the ID");
        }));
        Test("Save compatibility C09: a confirmed unhang is not resurrected by disk fallback", () => WithRuntimeAssembly(a =>
        {
            var f = new OverlayFixture(a);
            var dst = f.Save(); var original = f.Save(); var live = f.Live(f.Save());
            var source = new Dictionary<string,string> { ["vendor.hung.117"]="old", ["other.private"]="opaque" };
            f.Set(original, "modData", source); f.Set(dst, "modData", new Dictionary<string,string>(source));
            var tracker = a.GetType("SailwindCoop.Sync.ManagedSaveErasures");
            Assert(tracker != null, "managed erasures must be recorded before the source is rehydrated");
            var log = Activator.CreateInstance(tracker, true);
            var record = tracker.GetMethod("Record",OverlayFixture.All);
            var capture = tracker.GetMethod("Capture",OverlayFixture.All);
            record.Invoke(log,new object[]{"vendor.hung.117", false});
            capture.Invoke(log,new[]{live});
            f.Set(live,"ModData",new Dictionary<string,string>{{"new-control","new"}});
            f.Merge(dst,live,original);
            var result = (Dictionary<string,string>)f.Get(dst,"modData");
            Assert(!result.ContainsKey("vendor.hung.117") && result["other.private"]=="opaque" &&
                result["new-control"]=="new" && source.ContainsKey("vendor.hung.117"), "erasure vs opaque data");
            record.Invoke(log,new object[]{"vendor.hung.117",true}); capture.Invoke(log,new[]{live});
            f.Set(live,"ModData",new Dictionary<string,string>{{"vendor.hung.117","new-hang"}});
            f.Merge(dst,live,original);
            Assert(result["vendor.hung.117"]=="new-hang", "rehang must cancel the tombstone");
            f.Merge(dst,null,original);
            Assert(result["vendor.hung.117"]=="old","no live evidence, do not erase");
        }));
    }
}
