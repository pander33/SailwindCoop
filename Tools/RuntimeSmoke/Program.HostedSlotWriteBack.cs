using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using SailwindCoop.Sync;

internal static partial class Program
{
    private const BindingFlags AnyMember = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static void RunHostedSlotWriteBackTests(string root)
    {
        void Case(string name, Action<HostedSlotFixture> body, bool durable = false) =>
            Test("HostThisGame T05: " + name, () => WithVanillaSaveTypes((plugin, save) =>
            {
                using var f = new HostedSlotFixture(plugin, save, Path.Combine(root, "host-t05-" + Guid.NewGuid().ToString("N")), durable);
                body(f);
            }));

        foreach(int slot in new[]{0,5})
            Test("HostThisGame T05: actual linked target writes native slot "+slot, () => WithVanillaSaveTypes((plugin, save) =>
            {
                using var f = new HostedSlotFixture(plugin, save, Path.Combine(root,"host-native-slot-"+Guid.NewGuid().ToString("N")), nativeSlot:slot);
                f.BindActualTarget(cold:false);
                Assert(f.Stop(out var reason) && !f.Running, "real target stop: "+reason);
                Assert(!File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length==1 && File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original), "native primary and backup");
            }));
        foreach (int slot in new[] { 0, 5 })
            foreach (bool withHome in new[] { false, true })
                Test("HostThisGame T05 H04: cold Continue and stop from Unity path, slot " + slot + (withHome ? " with house" : " without house"),
                    () => WithVanillaSaveTypes((plugin, save) =>
                    {
                        using var f = new HostedSlotFixture(plugin, save, Path.Combine(root, "cold-" + Guid.NewGuid().ToString("N")),
                            durable: withHome, nativeSlot: slot);
                        string sidecar = withHome ? f.AttachUnchangedHome("original house") : null;
                        byte[] witness = withHome ? File.ReadAllBytes(sidecar) : null;
                        f.BindActualTarget(cold: true);
                        Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length == 0,
                            "Continue must not write the native slot or its backups");
                        Assert(f.Stop(out var reason) && !f.Running, "same-slot stop after cold Continue: " + reason);
                        Assert(!File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length == 1 &&
                            File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original), "only the reviewed primary and its backup");
                        if (withHome) Assert(File.ReadAllBytes(sidecar).SequenceEqual(witness), "the separate house was rewritten");
                    }));
        foreach (string alias in new[] { "other-root", "other-leaf", "dot-segment" })
            Test("HostThisGame T05 H04: " + alias + " cannot close the real slot's publishing link", () => WithVanillaSaveTypes((plugin, save) =>
            {
                using var f = new HostedSlotFixture(plugin, save, Path.Combine(root, "other-" + Guid.NewGuid().ToString("N")));
                string nativeRoot = Path.GetDirectoryName(f.Slot);
                string wrong = alias == "other-root" ? Path.Combine(f.Config, "other", Path.GetFileName(f.Slot))
                    : alias == "other-leaf" ? Path.Combine(nativeRoot, "slot2.save")
                    : Path.Combine(nativeRoot, ".", Path.GetFileName(f.Slot));
                if (alias != "dot-segment")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(wrong));
                    File.WriteAllBytes(wrong, f.Original); // matching bytes must not publish the real slot link
                }
                var api = new SlotLinkApi(plugin);
                object link = api.New(4, 0);
                api.Call(link, "Begin", Guid.NewGuid(), new string('a', 64));
                api.Call(link, "MarkPublishing", f.SourceDigest);
                api.Call(link, "Write", f.Config);
                string marker = Path.Combine(f.Config, "SailwindCoop", "host-links", "slot4-p0.json");
                byte[] before = File.ReadAllBytes(marker);
                Assert(f.OpenFromUnityPath(wrong, 3) == null && File.ReadAllBytes(marker).SequenceEqual(before) &&
                    File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length == 0,
                    "an unselected path with identical bytes changed the real slot or its recovery link");
            }));
        Case("Player Home deeds keep both solo files untouched on Save and stop", f =>
        {
            f.PromoteDeeds();
            var external=Path.Combine(Path.GetDirectoryName(f.Slot),"slot3","com.yourname.playerhome.save");
            Directory.CreateDirectory(Path.GetDirectoryName(external));
            var originalSidecar=new byte[]{11,24,71,0,45}; File.WriteAllBytes(external,originalSidecar);
            var prior=HostedSlotBackup.Create(f.Config,4,f.Slot);
            bool published=false; f.Publishing=_=>published=true;
            Assert(!f.Stop(out var reason) && reason.Contains("Player Home") && reason.Contains("World Pack"),
                "Decline the native slot before publishing a wallet without its purchased deed: "+reason);
            Assert(f.Running && !f.Drained && !f.Recovery && !published && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) &&
                File.ReadAllBytes(external).SequenceEqual(originalSidecar) && f.Backups().SequenceEqual(new[]{prior}) &&
                File.ReadAllBytes(prior).SequenceEqual(f.Original), "Keep the playable world, original .save, separate mod file and previous backup.");
            var saved=f.ReadWorld();
            Assert(!f.HasLeftBehind(saved) && f.Get(saved,"RequiredDurableFeatures").ToString().Contains("PlayerHomeDeedsV1"),
                "The continuing checkpoint retains the deed fence and no completed stop.");
        }, durable:true);
        Case("Player Home: an unchanged house file allows a real same-slot stop without publishing any other file", f =>
        {
            string file=f.AttachUnchangedHome("original house");
            byte[] expected=File.ReadAllBytes(file);
            Assert(f.Stop(out var reason) && !f.Running, "qualified stop: "+reason);
            Assert(!File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(expected) &&
                f.Backups().Length==1 && File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original),
                "ordinary wallet/progress was published with a backup; the native house was not rewritten");
        }, durable:true);
        Case("Player Home cold Continue restores original accepted house proof", f =>
        {
            string file=f.AttachUnchangedHome("original house");
            byte[] expected=File.ReadAllBytes(file);
            f.BindActualTarget(cold:true);
            Assert(f.Stop(out var reason) && !f.Running, "cold hosted stop: "+reason);
            Assert(!File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(expected) &&
                f.Backups().Length==1 && File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original), "native primary and unchanged house after cold Continue");
        }, durable:true);
        Case("Player Home cold Continue refuses changed original house file", f =>
        {
            string file=f.AttachUnchangedHome("original house"); byte[] changed={6,1,7};
            f.BindActualTarget(cold:true,beforeCold:()=>File.WriteAllBytes(file,changed));
            Assert(!f.Stop(out var reason) && reason.Contains("house file changed") && f.Running && !f.Drained && !f.Recovery &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(changed) && f.Backups().Length==0,
                "the original pin, rather than the replacement house file, governs cold stop: "+reason);
        }, durable:true);
        foreach (string damage in new[] { "truncated", "changed" })
            Case("Player Home cold Continue works with a " + damage + " house proof and refuses only the write-back", f =>
            {
                string file = f.AttachUnchangedHome("original house");
                byte[] house = File.ReadAllBytes(file);
                f.BindActualTarget(cold: true, beforeCold: () =>
                {
                    string pin = Directory.GetFiles(f.Config, "*.home-pin", SearchOption.AllDirectories).Single();
                    byte[] bytes = File.ReadAllBytes(pin);
                    if (damage == "truncated") bytes = bytes.Take(10).ToArray(); else bytes[20] ^= 1;
                    File.WriteAllBytes(pin, bytes);
                });
                Assert(!f.Stop(out var reason) && reason.Contains("separate house file") && f.Running && !f.Recovery &&
                    File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(house) &&
                    f.Backups().Length == 0, "a damaged proof must not qualify the slot: " + reason);
            }, durable: true);
        Case("Player Home cold Continue preserves the original archived item proof", f =>
        {
            f.AttachUnchangedHome("original house");
            var items=(Dictionary<int,string>)f.Get(f.Home,"_items");
            items.Add(98765,Convert.ToBase64String(new byte[32]));
            f.BindActualTarget(cold:true);
            Assert(!f.Stop(out var reason) && reason.Contains("stored item no longer") && f.Running &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "cold stop cannot discard the accepted item proof: "+reason);
        }, durable:true);
        Case("Player Home: sidecar changed before final publication leaves slot and hosted world available", f =>
        {
            string file=f.AttachUnchangedHome("original house"); int checkpoints=0;
            byte[] outside={2,9,7};
            f.Checkpoint(()=>{if(++checkpoints==2)File.WriteAllBytes(file,outside);});
            Assert(!f.Stop(out var reason) && f.Running && !f.Drained && !f.Recovery &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(outside),
                "no stale or partial commit: "+reason);
        }, durable:true);
        Case("Player Home: a previously absent sidecar appearing before staging blocks replacement", f =>
        {
            string file=Path.Combine(Path.GetDirectoryName(f.Slot),"slot3","com.yourname.playerhome.save");
            Directory.CreateDirectory(Path.GetDirectoryName(file)); byte[] outside={5,2,4}; File.WriteAllBytes(file,outside);
            bool announced=false;f.Publishing=_=>announced=true;
            Assert(!f.Stop(out var reason) && f.Running && !f.Drained && !f.Recovery && !announced &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(outside),
                "an unpinned sidecar must not be paired with the new primary: "+reason);
        });
        Case("Player Home: a previously absent sidecar appearing between stage and publish blocks replacement", f =>
        {
            string file=Path.Combine(Path.GetDirectoryName(f.Slot),"slot3","com.yourname.playerhome.save");
            byte[] outside={9,1,7}; int checkpoints=0; bool announced=false;
            f.Publishing=_=>announced=true;f.Checkpoint(()=>{if(++checkpoints==2){Directory.CreateDirectory(Path.GetDirectoryName(file));File.WriteAllBytes(file,outside);}});
            Assert(!f.Stop(out var reason) && f.Running && !f.Drained && !f.Recovery && !announced &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(outside),
                "stage/publish must revalidate absence before announcing replacement: "+reason);
        });
        Case("Player Home: a sidecar created by an external publishing callback blocks replacement", f =>
        {
            string file=Path.Combine(Path.GetDirectoryName(f.Slot),"slot3","com.yourname.playerhome.save");
            byte[] outside={8,1,6}; bool appeared=false;
            f.Publishing=_=>{Directory.CreateDirectory(Path.GetDirectoryName(file));File.WriteAllBytes(file,outside);appeared=true;};
            Assert(!f.Stop(out var reason) && appeared && f.Running && !f.Drained && !f.Recovery &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && File.ReadAllBytes(file).SequenceEqual(outside),
                "re-check the absent external witness immediately before native commit: "+reason);
        });
        Case("authoritative cargo credit cannot disappear in an ordinary or hosted Solo save", f =>
        {
            const string key = "cargo.v1.credit";
            byte[] Loan(uint item, Guid debtor)
            {
                using var buffer = new MemoryStream(); using var writer = new BinaryWriter(buffer);
                writer.Write(item); writer.Write(debtor.ToByteArray()); writer.Write(0); writer.Write(100); writer.Write(12); writer.Write((byte)0);
                return buffer.ToArray();
            }
            bool Refuses(Action action)
            {
                try { action(); } catch (Exception ex) { return ex.ToString().Contains("outstanding cargo credit"); }
                return false;
            }
            byte[] Ordinary(Guid player) => (byte[])f.Static("SailwindCoop.Sync.WorldPackExporter", "SynthesizeSaveBytesFromDatabase",
                new object[] { f.Database, null, player, f.Original, null });
            f.Sidecars[key] = Loan(702u, f.Owner);
            Assert(Refuses(() => Ordinary(f.Owner)) && Refuses(() => Ordinary(Guid.Empty)),
                "neither owner nor whole-world authoring may erase a personal loan");
            Assert(!f.Stop(out string why) && f.Running && !f.Drained && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) &&
                f.Backups().Length == 0, "failed Save and stop must leave the session and slot recoverable: " + why);
            f.Sidecars[key] = Loan(702u, f.Guest);
            Assert(Refuses(() => f.Build(f.View())), "a guest's collateral still cannot leave inside the owner's projection");
            f.Sidecars[key] = Loan(801u, f.Guest);
            Assert(f.Build(f.View()).Length > 0 && Refuses(() => Ordinary(Guid.Empty)),
                "a guest-only debt can stay in the hosted world but not in an unfiltered Solo export");
            f.Sidecars.Remove(key);
            Assert(f.Stop(out why) && !f.Running && f.Backups().Length == 1, "repayment allows the same slot to be published: " + why);
        });

        Case("the slot is replaced once, after the backup and the verified checkpoint", f =>
        {
            var order = new List<string>();
            f.Checkpoint(() => order.Add("checkpoint"));
            f.Publishing = digest =>
            {
                Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length == 1, "backup exists, slot is still the old one");
                f.Published = null;
                order.Add("publishing:" + digest);
            };
            f.AfterPublish = () => order.Add("published:" + HostedSlotFixture.Digest(File.ReadAllBytes(f.Slot)));
            Assert(f.Stop(out string error), "stop: " + error);
            string digestNow = HostedSlotFixture.Digest(File.ReadAllBytes(f.Slot));
            Assert(string.Join("|", order) == "checkpoint|checkpoint|publishing:" + digestNow + "|published:" + digestNow, string.Join("|", order));
            Assert(digestNow != f.SourceDigest && f.Backups().Length == 1 &&
                File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original), "one dated backup with the exact old bytes");
            Assert(!f.Running && f.Drained, "the session is stopped");
        });

        foreach (bool rollback in new[] { false, true })
        {
            Case("retains the exact pre-stop backup across a retry " + (rollback ? "after clock rollback" : "with normal time"), f =>
            {
                string stagedSource = Path.Combine(f.Config, "prior-slot.save");
                var start = DateTime.UtcNow.Date.AddYears(rollback ? 1 : -1);
                var prior = Enumerable.Range(0, HostedSlotBackup.Keep).Select(i =>
                {
                    File.WriteAllBytes(stagedSource, new byte[] { (byte)i, 255 });
                    return HostedSlotBackup.CreateAt(f.Config, 4, stagedSource, start.AddMinutes(i));
                }).ToArray();
                f.Publishing = _ => throw new IOException("injected link failure");
                Assert(!f.Stop(out _) && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && prior.All(File.Exists),
                    "a failed replacement may create a backup but cannot prune or change the slot");
                string current = f.Backups().Except(prior).Single();
                f.Publishing = null;
                Assert(f.Stop(out string why), "retry: " + why);
                Assert(f.Backups().Length == HostedSlotBackup.Keep && File.ReadAllBytes(current).SequenceEqual(f.Original) &&
                    !File.Exists(prior[0]) && prior.Skip(1).Select((p, i) => File.ReadAllBytes(p).SequenceEqual(new byte[] { (byte)(i + 1), 255 })).All(b => b) &&
                    !File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "wrong recovery point(s) after confirmed slot replacement");
            });
        }

        Case("Vittles pruned namespace: Save and stop replaces the same solo slot without restoring the last removed object", f =>
        {
            const uint removed = 899;
            f.CheckpointRemovedVittlesItem(removed);
            Assert(f.Stop(out string why), "same-slot stop after pruning last Vittles item: " + why);
            var saved = f.ReadSlot();
            var ids = ((IEnumerable)f.Get(saved, "savedPrefabs")).Cast<object>().Select(i => (int)f.Get(i, "instanceId")).ToArray();
            Assert(!f.Running && !ids.Contains((int)removed) && ids.Contains(702) &&
                f.Backups().Length == 1 && File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original) &&
                f.Get(f.ReadWorld(), "RequiredDurableFeatures").ToString().Contains("VittlesScopedItemsV1"),
                "keep unrelated cargo, original slot backup, and the durable compatibility boundary in the stopped world");
        }, durable:true);
        Case("Vittles pruned namespace: a remaining native row without a binding keeps the slot and the running world", f =>
        {
            const uint removed = 899;
            f.CheckpointRemovedVittlesItem(removed);
            var unbound = new Dictionary<string,string>{["Vittles.baked"]="701"};
            f.Static("SailwindCoop.WorldServer.VanillaExportState", "CaptureModData", new object[]{f.Database, unbound});
            byte[] originalData = ((byte[])f.Sidecars["vanilla_moddata"]).ToArray();
            Assert(!f.Stop(out string why) && why.Contains("Vittles") && f.Running && !f.Drained && !f.Recovery &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length == 0 &&
                originalData.SequenceEqual((byte[])f.Sidecars["vanilla_moddata"]), "no publication on an unbound live row: " + why);
        }, durable:true);
        Case("Vittles item binding refuses native Save and stop before replacing the slot", f =>
        {
            f.SeedVittlesBinding(701u);
            Assert(!f.Stop(out string why) && why.IndexOf("full WorldPack", StringComparison.OrdinalIgnoreCase) >= 0, "explicit guidance when native save cannot represent the retained recipe: " + why);
            Assert(f.Running && !f.Drained && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && f.Backups().Length == 0,
                "a refused export leaves the actual synthetic slot and running world intact");
        }, durable: true);
        string releasedVittles=Environment.GetEnvironmentVariable("SAILWIND_VITTLES1080_DLL");
        if(!string.IsNullOrEmpty(releasedVittles))
            Test("Vittles native recipes: real 1.0.80 native map parser and writer retain the exported entries",()=>
            {
                string game=Environment.GetEnvironmentVariable("SAILWIND_GAME_DIR")??@"D:\SteamLibrary\steamapps\common\Sailwind";
                ResolveEventHandler resolver=(s,e)=>{
                    string name=new AssemblyName(e.Name).Name+".dll";
                    foreach(string dir in new[]{Path.Combine(game,@"Sailwind_Data\Managed"),Path.Combine(game,@"BepInEx\core"),Path.GetDirectoryName(releasedVittles)})
                    {string path=Path.Combine(dir,name);if(File.Exists(path))return Assembly.LoadFrom(path);}
                    return null;
                };
                AppDomain.CurrentDomain.AssemblyResolve+=resolver;
                try
                {
                    var vendor=Assembly.LoadFrom(releasedVittles);
                    var mind=vendor.GetType("Vittles.MindVittles",true);
                    var flags=BindingFlags.Static|BindingFlags.NonPublic;
                    var state=new Dictionary<int,Dictionary<string,float>>();
                    string projected="701=fish:3.25,rice:2.5";
                    mind.GetMethod("Read",flags).Invoke(null,new object[]{projected,state});
                    Assert(state.Count==1&&state[701].Count==2&&state[701]["rice"]==2.5f&&state[701]["fish"]==3.25f,"native loader reads exact map");
                    Assert((string)mind.GetMethod("Write",flags).Invoke(null,new object[]{state,new HashSet<int>{701}})==projected,"native writer keeps the representation");
                    var gameAsm=Assembly.LoadFrom(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll"));
                    var nativeData=gameAsm.GetType("GameState",true).GetField("modData",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic);
                    object previous=nativeData.GetValue(null);
                    var original=new Dictionary<string,string>{
                        ["Vittles.flour"]="42=7.5",["Vittles.bake"]="42=0.25:0s,1,3s",
                        ["Vittles.jars"]="42=1,2,3,4,0.5,6,1,0,2,0.25",["Vittles.hens"]="42=4,2,5,6,7,8",
                        ["Vittles.casks"]="42=1,9",["Vittles.sealed"]="42=1,0.25,2,3,4,salted fish",
                        ["Vittles.meat"]="42=4,2.5,3.75",["Vittles.brine"]="42"};
                    var live=new Dictionary<string,string>(original);
                    try
                    {
                        nativeData.SetValue(null,live);
                        foreach(var name in new[]{"Dry","Bake","Jars","Hens","SaltMeat"})
                            vendor.GetType("Vittles."+name,true).GetMethod("AfterLoad",flags).Invoke(null,null);
                        live.Clear();
                        foreach(var name in new[]{"Dry","Bake","Jars","Hens","SaltMeat"})
                            vendor.GetType("Vittles."+name,true).GetMethod("BeforeSave",flags).Invoke(null,new object[]{new HashSet<int>{42}});
                        Assert(live.Count==original.Count&&original.All(k=>live.ContainsKey(k.Key)&&live[k.Key]==k.Value),
                            "official native save/load of flour, baking, jars, hens and salted meat changed exported records");
                    }
                    finally{nativeData.SetValue(null,previous);}
                }
                finally{AppDomain.CurrentDomain.AssemblyResolve-=resolver;}
            });
        Case("Vittles native recipes are exported in the real hosted slot and the guest recipe stays in the hosted world", f =>
        {
            f.SeedVittlesBinding(701u, recipe:true);
            f.SeedVittlesBinding(801u, recipe:true);
            Assert(f.Stop(out string why),"native slot projection failed: "+why);
            var data=(IDictionary)f.Get(f.ReadSlot(),"modData");
            Assert((string)data["StirFry.vittles"]=="701=rice:2.5","owner recipe not written to native save or guest row leaked");
            var world=f.ReadWorld();
            Assert(f.Item(world,801u)!=null,"guest item disappeared");
            var store=Activator.CreateInstance(world.GetType().Assembly.GetType("SailwindCoop.WorldServer.ModStateStore",true),new[]{world,null,null,null,null,null,null});
            uint mod=(uint)f.Static("SailwindCoop.Net.ModIdHasher","ComputeModId",new object[]{"com.pander33.sailwind.vittles.item"});
            object[] args={801u,mod,(ushort)1,null,0u};
            Assert((bool)store.GetType().GetMethod("TryGetItem").Invoke(store,args)&&((byte[])args[3]).Length>20,"guest recipe no longer durable");
        }, durable:true);
        Case("Galley big pot: Vittles #157 typed recipe above the small pot capacity survives actual native Save and stop", f =>
        {
            f.SeedVittlesBinding(701u, recipe:true, bigPot:true);
            Assert(f.Stop(out string why), "big-pot native writeback: " + why);
            var slot = f.ReadSlot();
            var pot = ((IEnumerable)f.Get(slot, "savedPrefabs")).Cast<object>().Single(o=>(int)f.Get(o,"instanceId")==701);
            Assert((int)f.Get(pot,"prefabIndex")==157 && (float)f.Get(pot,"itemHealth")==17.5f &&
                ((IDictionary)f.Get(slot,"modData"))["StirFry.vittles"] as string == "701=rice:2.5", "same native pot quantity and ingredient identity");
        }, durable:true);
        Case("Vittles pure water: depleted native pot keeps exact canonical water and guest scoped row", f =>
        {
            const float current=3.528552f, guestCurrent=19.9803f;
            f.SeedPlainWaterBinding(701u,current,20f);
            byte[] expected=f.SeedPlainWaterBinding(801u,guestCurrent,20f);
            Assert(f.Stop(out string why),"pure water native writeback: "+why);
            var slot=f.ReadSlot();
            var items=((IEnumerable)f.Get(slot,"savedPrefabs")).Cast<object>().ToDictionary(o=>(int)f.Get(o,"instanceId"));
            var pot=items[701];
            Assert((int)f.Get(pot,"prefabIndex")==157 && (float)f.Get(pot,"itemHealth")==current &&
                (float)f.Get(pot,"itemAmount")==0 && !items.ContainsKey(801),"the native slot keeps the canonical water, never the older recipe volume or guest item");
            Assert(string.IsNullOrEmpty((string)((IDictionary)f.Get(slot,"modData"))["StirFry.vittles"])&&
                f.Backups().Length==1&&File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original),"no invented recipe; original backup retained");
            var world=f.ReadWorld();
            Assert((float)f.Get(f.Item(world,801u),"Health")==guestCurrent,"guest retains current water in the world");
            var store=Activator.CreateInstance(world.GetType().Assembly.GetType("SailwindCoop.WorldServer.ModStateStore",true),new[]{world,null,null,null,null,null,null});
            uint mod=(uint)f.Static("SailwindCoop.Net.ModIdHasher","ComputeModId",new object[]{"com.pander33.sailwind.vittles.item"});
            object[] args={801u,mod,(ushort)1,null,0u};
            Assert((bool)store.GetType().GetMethod("TryGetItem").Invoke(store,args)&&((byte[])args[3]).SequenceEqual(expected),
                "guest's scoped data stays byte-identical across the stopped checkpoint");
        }, durable:true);
        Case("Vittles pure water: equal captured volume still exports without a hidden recipe", f =>
        {
            f.SeedPlainWaterBinding(701u,17.5f,17.5f);
            Assert(f.Stop(out string why),"equal plain water: "+why);
            var pot=((IEnumerable)f.Get(f.ReadSlot(),"savedPrefabs")).Cast<object>().Single(o=>(int)f.Get(o,"instanceId")==701);
            Assert((float)f.Get(pot,"itemHealth")==17.5f,"exact water in native save");
        }, durable:true);
        foreach (string unknown in new[]{"recipe","nutrient","amount","grog","refill","dish bonus"})
            Case("Vittles pure water: disallow stale " + unknown + " without changing the owner slot", f =>
            {
                f.SeedPlainWaterBinding(701u,unknown=="refill"?19f:17f,18f,
                    unknown=="grog"?(byte)3:(byte)1,unknown=="recipe"?BitConverter.GetBytes(1<<5):null,
                    unknown=="dish bonus"?.1f:0f);
                if(unknown=="nutrient")f.Set(f.Item(f.Database,701u),"ExtraValues",new[]{1f,0f,0f,0f,0f});
                if(unknown=="amount")f.Set(f.Item(f.Database,701u),"Amount",1f);
                Assert(!f.Stop(out string why)&&why.IndexOf("full WorldPack",StringComparison.OrdinalIgnoreCase)>=0,
                    "unproven stale record must refuse native writeback: "+why);
                Assert(f.Running&&!f.Drained&&f.Backups().Length==0&&File.ReadAllBytes(f.Slot).SequenceEqual(f.Original),
                    "original native bytes and continuing world stay intact");
            }, durable:true);
        Case("Vittles native recipes: a guest skillet is not an owner native export blocker", f =>
        {
            f.SeedVittlesBinding(701u, recipe:true);
            byte[] expected=f.SeedVittlesBinding(801u,skillet:true);
            Assert(f.Stop(out string why),"pure guest packed skillet must not block owner slot: "+why);
            var data=(IDictionary)f.Get(f.ReadSlot(),"modData");
            Assert((string)data["StirFry.vittles"]=="701=rice:2.5","only the owner's qualified native recipe appears");
            var world=f.ReadWorld();Assert((int)f.Get(f.Item(world,801u),"PrefabIndex")==32707,"guest skillet stayed in old world");
            var store=Activator.CreateInstance(world.GetType().Assembly.GetType("SailwindCoop.WorldServer.ModStateStore",true),new[]{world,null,null,null,null,null,null});
            uint mod=(uint)f.Static("SailwindCoop.Net.ModIdHasher","ComputeModId",new object[]{"com.pander33.sailwind.vittles.item"});
            object[] args={801u,mod,(ushort)1,null,0u};
            Assert((bool)store.GetType().GetMethod("TryGetItem").Invoke(store,args)&&((byte[])args[3]).SequenceEqual(expected),
                "guest skillet retained byte-for-byte in the continuing checkpoint");
        }, durable:true);
        Case("the written save holds the owner's game and nothing of an online guest", f =>
        {
            Assert(f.Stop(out string error), "stop: " + error);
            object saved = f.ReadSlot();
            Assert(((int[])f.Get(saved, "playerCurrency")).Take(4).SequenceEqual(new[] { 900, 0, 0, 0 }), "owner's money only");
            var scenes = ((IEnumerable)f.Get(saved, "savedObjects")).Cast<object>()
                .Where(o => (bool)f.Get(o, "extraSetting")).Select(o => (int)f.Get(o, "sceneIndex")).ToArray();
            Assert(scenes.SequenceEqual(new[] { 20 }), "owner's boat only: " + string.Join(",", scenes));
            var items = ((IEnumerable)f.Get(saved, "savedPrefabs")).Cast<object>().ToDictionary(p => (int)f.Get(p, "instanceId"));
            Assert(items.Keys.OrderBy(i => i).SequenceEqual(new[] { 701, 702, 703, 704 }), "owner's items only: " + string.Join(",", items.Keys));
            Assert((int)f.Get(items[701], "inventorySlot") == 1 && (int)f.Get(items[703], "crateId") == 702 &&
                (int)f.Get(items[702], "itemParentObject") == 20, "belt, crate and deck");
            var missions = (Array)f.Get(saved, "savedMissions");
            Assert(missions.Length == 5 && missions.GetValue(2) != null && missions.Cast<object>().Count(m => m != null) == 1 &&
                (int)f.Get(items[704], "itemMissionIndex") == 2, "the active mission and its crate accepted by the guest");

            object world = f.ReadWorld();
            Assert(f.Count(world, "Players") == 2 && f.Vessel(world, f.GuestBoat) != null && f.Item(world, 801u) != null &&
                ((int[])f.Get(f.Player(world, f.Guest), "Currencies"))[0] == 77, "the guest's boat, item and money stay in the world");
            var left = new object[] { world, null, null };
            Assert((bool)f.Static("SailwindCoop.WorldServer.HostLeftBehind", "TryRead", left) &&
                ((Guid[])left[1]).SequenceEqual(new[] { f.GuestBoat }) && ((uint[])left[2]).SequenceEqual(new[] { 801u }),
                "the world remembers what stayed behind");
        });

        Case("Large-world bootstrap: actual client receives modern initial and refresh cuts; old connection rejects both", TestLargeClientBootstrap);
        Case("Large-world bootstrap: hosted and ordinary owner export retain 65537 visible items", f =>
        {
            var items = (IDictionary)f.Get(f.Database, "Items");
            // Four original items belong in this owner's export; the guest's item does not.
            for (uint id = 10000; id < 10000 + 65533; id++)
            {
                object row = f.NewCore("ItemRecord");
                f.Set(row, "ItemId", id); f.Set(row, "PrefabIndex", 8);
                items.Add(id, row);
            }
            byte[] hosted = f.Build(f.View());
            byte[] ordinary = (byte[])f.Static("SailwindCoop.Sync.WorldPackExporter", "SynthesizeSaveBytesFromDatabase",
                new object[] { f.Database, null, f.Owner, f.Original, null });
            foreach (var bytes in new[] { hosted, ordinary })
            {
                using var input = new MemoryStream(bytes, false);
                object saved = new BinaryFormatter().Deserialize(input);
                var ids = new HashSet<int>(((IEnumerable)f.Get(saved, "savedPrefabs")).Cast<object>().Select(p => (int)f.Get(p, "instanceId")));
                Assert(ids.Count == 65537 && ids.Contains(701) && ids.Contains(75532) && !ids.Contains(801),
                    "the last shore item and owner's belt are present; the guest's cargo stays out: " + ids.Count);
            }
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "export did not publish over the synthetic slot");
            Assert(f.Stop(out string why), "actual Save and stop must stage, verify and publish the complete slot: " + why);
            Assert(f.Backups().Length == 1 && File.ReadAllBytes(f.Backups()[0]).SequenceEqual(f.Original) && !f.Running,
                "stop did not preserve the synthetic pre-host slot");
        });

        Case("old missions of the slot do not return when the owner has none", f =>
        {
            Assert(((Array)f.Get(f.ReadSlot(), "savedMissions")).GetValue(4) != null, "fixture slot has an old mission");
            f.ClearMissions();
            Assert(f.Stop(out string error), "stop: " + error);
            Assert(((Array)f.Get(f.ReadSlot(), "savedMissions")).Cast<object>().All(m => m == null), "no mission came back from the old slot");
        });

        // Each refusal leaves the slot byte-identical and the host running. The same host then stops normally.
        void Refuses(string name, string expected, Action<HostedSlotFixture> arrange, Action<HostedSlotFixture> repair, int backups = 0) =>
            Case(name + ": slot unchanged, second attempt works", f =>
            {
                arrange(f);
                byte[] before = File.ReadAllBytes(f.Slot);
                bool stopped = f.Stop(out string error);
                Assert(!stopped && error.Contains(expected), "wanted \"" + expected + "\", got: " + error);
                Assert(File.ReadAllBytes(f.Slot).SequenceEqual(before) && f.Running && !f.Drained && !f.Recovery, "slot and session stay: " + error);
                Assert(f.Backups().Length == backups, "backups: " + f.Backups().Length);
                Assert(Directory.GetFiles(Path.GetDirectoryName(f.Slot), "*.tmp").Length == 0, "no staged file is left");
                Assert(f.Vessel(f.Database, f.OwnerBoat) != null && f.Get(f.Vessel(f.Database, f.OwnerBoat), "SimState").ToString() == "Simulated",
                    "the live boat is not parked");
                repair(f);
                Assert(f.Stop(out error) && f.Backups().Length == 1 && f.ReadSlot() != null, "second attempt: " + error);
            });

        Refuses("first checkpoint fails", "injected checkpoint", f => f.FailCheckpoint(1), f => f.Checkpoint(null));
        Refuses("final checkpoint fails", "injected checkpoint", f => f.FailCheckpoint(2), f => f.Checkpoint(null), backups: 1);
        Refuses("the save cannot be built", "injected build", f => f.BuildFailure = new IOException("injected build failure"), f => f.BuildFailure = null);
        Refuses("the built save differs", "does not match the hosted game (item 702", f => f.Corrupt = 702u, f => f.Corrupt = 0u);
        Refuses("the backup cannot be written", "slot-backups", f =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f.BackupFolder));
                File.WriteAllText(f.BackupFolder, "not a folder");
            }, f => File.Delete(f.BackupFolder));
        Refuses("dice stakes are open", "dice", f => f.SetDice(true), f => f.SetDice(false));
        Refuses("the link cannot be written", "injected link", f => f.Publishing = _ => throw new IOException("injected link failure"),
            f => f.Publishing = null, backups: 1);
        Case("the slot was changed since hosting began", f =>
        {
            byte[] other = f.Original.Concat(new byte[] { 0 }).ToArray();
            File.WriteAllBytes(f.Slot, other);
            Assert(!f.Stop(out string error) && error == "This save was changed outside the hosted game. It was not overwritten.", error);
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(other) && f.Running && f.Backups().Length == 0, "the foreign save is untouched");
            File.WriteAllBytes(f.Slot, f.Original);
            Assert(f.Stop(out error), "second attempt: " + error);
        });
        Case("a locked slot", f =>
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            using (File.Open(f.Slot, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert(!f.Stop(out string error) && error.Contains(f.Slot) && f.Running && !f.Drained && !f.Recovery, "locked: " + error);
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "a locked slot keeps its bytes");
            Assert(!f.HasLeftBehind(f.ReadWorld()), "the continuing checkpoint is the live world again");
            Assert(f.Stop(out string again) && f.Backups().Length == 1, "second attempt reuses the backup: " + again);
        });

        Case("an uncertain checkpoint pointer keeps the slot and asks for recovery", f =>
        {
            int writes = 0;
            f.Checkpoint(() =>
            {
                if (++writes != 2) return;
                string newest = Directory.GetDirectories(Path.Combine(f.World, "generations")).OrderBy(d => d).Last();
                byte[] staged = File.ReadAllBytes(Path.Combine(newest, "manifest.json"));
                AtomicSaveFile.Write(Path.Combine(f.World, "current.manifest"), s => s.Write(staged, 0, staged.Length));
                throw new IOException("injected lost acknowledgement");
            });
            Assert(!f.Stop(out string error) && f.Recovery, "recovery is requested: " + error);
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "the slot is unchanged");
        });

        Case("a lost acknowledgement while returning to the live world keeps the game going", f =>
        {
            int writes = 0;
            f.Checkpoint(() =>
            {
                if (++writes != 3) return; // live world, stop, live world again
                string newest = Directory.GetDirectories(Path.Combine(f.World, "generations")).OrderBy(d => d).Last();
                byte[] staged = File.ReadAllBytes(Path.Combine(newest, "manifest.json"));
                AtomicSaveFile.Write(Path.Combine(f.World, "current.manifest"), s => s.Write(staged, 0, staged.Length));
                throw new IOException("injected lost acknowledgement");
            });
            f.Publishing = _ => throw new IOException("injected link failure");
            Assert(!f.Stop(out string error) && writes == 3 && f.Running && !f.Recovery, "the game goes on: " + error);
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && !f.HasLeftBehind(f.ReadWorld()), "the slot is unchanged, the world is the live one");
            f.Publishing = null;
            Assert(f.Stop(out error) && f.HasLeftBehind(f.ReadWorld()), "second attempt: " + error);
        });

        Case("an unreadable old save is not replaced by one without its journals", f =>
        {
            byte[] damaged = f.Original.Take(f.Original.Length / 2).ToArray();
            File.WriteAllBytes(f.Slot, damaged);
            f.SourceDigest = HostedSlotFixture.Digest(damaged);
            Assert(!f.Stop(out string error) && error.Contains("could not be read") && f.Running && f.Backups().Length == 0 &&
                File.ReadAllBytes(f.Slot).SequenceEqual(damaged), "refused: " + error);
        });

        Case("a full crate in the owner's hands goes back on deck with its contents", f =>
        {
            object crate = f.Item(f.Database, 702u), inside = f.Item(f.Database, 703u);
            f.Set(crate, "Placement", "PlayerHand");
            f.Set(crate, "HolderPlayerId", f.Owner);
            f.Set(crate, "VesselId", Guid.Empty);
            f.Set(crate, "LastConfirmedKind", "Vessel");
            f.Set(crate, "LastConfirmedVesselId", f.OwnerBoat);
            f.Set(crate, "LastConfirmedPos", f.Vector(1f, 2f, 3f));
            f.Set(inside, "VesselId", Guid.Empty);
            Assert(f.Stop(out string error), "stop: " + error);
            var items = ((IEnumerable)f.Get(f.ReadSlot(), "savedPrefabs")).Cast<object>().ToDictionary(p => (int)f.Get(p, "instanceId"));
            Assert((int)f.Get(items[702], "itemParentObject") == 20 && (int)f.Get(items[703], "itemParentObject") == 20 &&
                (int)f.Get(items[703], "crateId") == 702, "crate and contents are on the boat");
        });

        Case("failures after the replacement are only logged", f =>
        {
            f.AfterPublish = () => throw new IOException("injected link failure after publication");
            Assert(f.Stop(out string error), "the stop is successful: " + error);
            Assert(!File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "the slot was replaced");
        });

        Case("without a target no slot and no backup folder is touched", f =>
        {
            f.UseTarget = false;
            Assert(f.Stop(out string error), "ordinary stop: " + error);
            Assert(File.ReadAllBytes(f.Slot).SequenceEqual(f.Original) && !Directory.Exists(Path.GetDirectoryName(f.BackupFolder)) &&
                !f.HasLeftBehind(f.ReadWorld()), "nothing but the world was written");
        });

        Case("held items, a house and a broken number do not stop the owner", f =>
        {
            object held = f.AddItem(f.Database, 705u, 12, "PlayerHand", Guid.Empty);
            f.Set(held, "HolderPlayerId", f.Owner);
            f.Set(held, "LastConfirmedKind", "Vessel");
            f.Set(held, "LastConfirmedVesselId", f.OwnerBoat);
            f.Set(held, "LastConfirmedPos", f.Vector(1f, 2f, 3f));
            f.Set(f.Item(f.Database, 703u), "Amount", float.NaN);
            var houses = (IDictionary)f.Get(f.Database, "OwnedHouses");
            houses[(ushort)201] = f.Get(f.Player(f.Database, f.Owner), "CrewId");
            ((IDictionary)f.Get(f.Database, "OwnedHouseOriginalBuyers"))[(ushort)201] = f.Owner;
            Assert(f.Stop(out string error), "stop: " + error);
            object saved = f.ReadSlot();
            object item = ((IEnumerable)f.Get(saved, "savedPrefabs")).Cast<object>().Single(p => (int)f.Get(p, "instanceId") == 705);
            Assert((int)f.Get(item, "itemParentObject") == 20 && (int)f.Get(item, "inventorySlot") == -1, "the held item lies on the boat");
            Assert(((IEnumerable)f.Get(saved, "savedObjects")).Cast<object>().Any(o => (int)f.Get(o, "sceneIndex") == 201 &&
                (bool)f.Get(o, "extraSetting")), "the house is still owned");
        });

        Case("an object that the import left out stays in the slot", f =>
        {
            Type live = f.Plugin.GetType("SailwindCoop.Sync.LiveFleetSlots", true);
            FieldInfo known = live.GetField("_slots", AnyMember);
            object before = known.GetValue(null);
            Type slot = f.Plugin.GetType("SailwindCoop.WorldServer.VanillaSaveImporter+FleetSlot", true);
            var slots = (IDictionary)Activator.CreateInstance(known.FieldType);
            slots[640] = slot.GetField("Other", AnyMember).GetValue(null); // a mod's house
            slots[651] = slot.GetMethod("Rope", AnyMember).Invoke(null, new object[] { 650, 0 }); // a rope without its ship
            known.SetValue(null, slots);
            try
            {
                f.AddSlotObjects(640, 651);
                Assert(f.Stop(out string error), "stop: " + error);
                var scenes = ((IEnumerable)f.Get(f.ReadSlot(), "savedObjects")).Cast<object>()
                    .Where(o => (bool)f.Get(o, "extraSetting")).Select(o => (int)f.Get(o, "sceneIndex")).OrderBy(i => i).ToArray();
                Assert(scenes.SequenceEqual(new[] { 20, 640 }), "the house stays, the rope does not: " + string.Join(",", scenes));
            }
            finally { known.SetValue(null, before); }
        });

        Case("a world without a host crew is never written into a slot", f =>
        {
            f.Sidecars.Remove("host_crew");
            Assert(!f.Stop(out string error) && error.Contains("host crew") && f.Running &&
                File.ReadAllBytes(f.Slot).SequenceEqual(f.Original), "refused: " + error);
        });

        Case("Better Fishing fitted lure survives Save and stop in the real native slot", f =>
        {
            f.FenceFeature("SwapLureV1");
            int[] lures = { 99, 803, 804, 805 };
            for (int i = 0; i < lures.Length; ++i)
            {
                uint id = (uint)(901 + i);
                object rod = f.AddItem(f.Database, id, 95, "VesselDeck", f.OwnerBoat);
                f.Set(rod, "ExtraValues", new float[] { 19f, 20f, 21f, 22f, 23f });
                using var buffer = new MemoryStream();
                using var w = new BinaryWriter(buffer);
                w.Write((ulong)f.Get(f.Database, "WorldEpoch")); w.Write(id); w.Write(1u); w.Write(1u);
                w.Write(lures[i]); w.Write(.7f); w.Write(1f); w.Write(1f);
                f.Sidecars["bf_lure_v1_s_" + id] = buffer.ToArray();
            }
            object old = f.AddItem(f.Database, 905u, 95, "VesselDeck", f.OwnerBoat);
            f.Set(old, "ExtraValues", new float[] { 2f, 20f, 21f, 22f, 23f }); // an untracked native rod
            var proofDb = f.Get(f.View(), "Database");
            Assert(((float[])f.Get(f.Item(proofDb, 901u), "ExtraValues"))[0] == 0f, "owner projection missing; flags=" + f.Get(proofDb, "RequiredDurableFeatures"));
            Assert(f.Stop(out string why), "save and stop: " + why);
            var items = ((IEnumerable)f.Get(f.ReadSlot(), "savedPrefabs")).Cast<object>().ToDictionary(p => (int)f.Get(p, "instanceId"));
            for (int i = 0; i < lures.Length; ++i)
            {
                object rod = items[901 + i];
                Assert((float)f.Get(rod, "extraValue0") == i && (float)f.Get(rod, "extraValue4") == 23f,
                    "stock Better Fishing's SaveLure discriminator must match the installed lure " + lures[i] + "; saw " + f.Get(rod,"extraValue0") + "/" + f.Get(rod,"extraValue4"));
                Assert(((float[])f.Get(f.Item(f.Database, (uint)(901 + i)), "ExtraValues"))[0] == 19f,
                    "the write-back projection must not rewrite the running world");
            }
            Assert((float)f.Get(items[905], "extraValue0") == 2f, "a rod with no canonical slot keeps its native discriminator");
        }, durable: true);

        Case("Better Fishing corrupt fitted lure leaves the original slot untouched", f =>
        {
            f.FenceFeature("SwapLureV1");
            f.AddItem(f.Database, 901u, 95, "VesselDeck", f.OwnerBoat);
            f.Sidecars["bf_lure_v1_s_901"] = new byte[3];
            Assert(!f.Stop(out string why) && why.Contains("rod 901") && f.Running &&
                f.Backups().Length == 0 && File.ReadAllBytes(f.Slot).SequenceEqual(f.Original),
                "corrupt fitted lure must not overwrite the owner's save: " + why);
        }, durable: true);
        Case("used Better Fishing operations do not trap the host", f =>
        {
            f.FenceFeature("SealCrateV1", "SwapLureV1");
            object view = f.View();
            Assert(f.Matches(f.Build(view), view, out string difference), "hosted save is built and matches: " + difference);
        }, durable: true);

        Case("the verifier names each lost or changed value", f =>
        {
            object view = f.View();
            byte[] good = f.Build(view);
            Assert(f.Matches(good, view, out string none) && none == "", "the untouched save matches: " + none);
            void Differs(string expected, Action change, Action undo)
            {
                change();
                bool same = f.Matches(good, view, out string difference);
                undo();
                Assert(!same && difference.Contains(expected), "wanted " + expected + ", got: " + difference);
            }
            void Field(string expected, object target, string name, object value)
            {
                object old = f.Get(target, name);
                Differs(expected, () => f.Set(target, name, value), () => f.Set(target, name, old));
            }
            object db = f.Get(view, "Database"), boat = f.Vessel(db, f.OwnerBoat), owner = f.Player(db, f.Owner);
            object crate = f.Item(db, 702u), inside = f.Item(db, 703u), belt = f.Item(db, 701u);
            object mission = ((IEnumerable)f.Get(((IDictionary)f.Get(db, "Crews"))[f.Get(owner, "CrewId")], "SavedMissions")).Cast<object>().Single();
            Field("day", db, "GameDay", 77);
            Field("money", owner, "Currencies", new[] { 901, 0, 0, 0 });
            Field("position", boat, "RealPos", f.Vector(100.02f, 1f, 200f));
            Field("sails", boat, "Sails", Array.CreateInstance(f.Get(boat, "Sails").GetType().GetElementType(), 0));
            Field("colours", boat, "HullColors", new[] { 1, 2, 9 });
            f.Set(boat, "AnchorLength", 0.4f);
            Field("anchor", boat, "AnchorSet", true);
            Field("item 702", crate, "PrefabIndex", 33);
            Field("item 702", crate, "Amount", 5.001f);
            Field("item 703", inside, "ParentItemId", 704u);
            Field("item 701", belt, "SlotKey", (byte)3);
            var journal = (IList)f.Get(((IDictionary)f.Get(db, "Crews"))[f.Get(owner, "CrewId")], "SavedMissions");
            void Mission(int price) { f.Set(mission, "TotalPrice", price); journal[0] = mission; } // a struct
            Differs("mission", () => Mission(251), () => Mission(250));
            Differs("mission", () => journal.Clear(), () => journal.Add(mission));
            // Express mail is written like freight; without it the slot would lose the mission.
            f.Set(mission, "PostalKind", (byte)5); journal[0] = mission;
            Assert(f.Matches(f.Build(view), view, out string express), "express mail in the slot: " + express);
            Differs("mission", () => Mission(251), () => Mission(250));
            f.Set(mission, "PostalKind", (byte)0); journal[0] = mission;
            var items = (IDictionary)f.Get(db, "Items");
            object removed = items[703u];
            Differs("item 703", () => items.Remove(703u), () => items[703u] = removed);
            var boats = (IDictionary)f.Get(db, "Vessels");
            Differs("boat", () => boats.Remove(f.OwnerBoat), () => boats[f.OwnerBoat] = boat);
            Assert(!f.Matches(new byte[] { 1, 2, 3 }, view, out string unreadable) && unreadable != "", "unreadable bytes are a difference");
        });

        Case("the verifier reads anchors and mooring lines", f =>
        {
            object view = f.View(), boat = f.Vessel(f.Get(view, "Database"), f.OwnerBoat);
            byte[] without = f.Build(view);
            f.Set(boat, "AnchorSet", true);
            f.Set(boat, "AnchorLength", 0.35f);
            object line = f.NewCore("MooringLinkDto", "SailwindCoop.Net.");
            f.Set(line, "MooringIndex", (byte)2);
            f.Set(line, "IsActive", true);
            f.Set(line, "TargetRealPos", f.Vector(105f, 2f, 203f));
            f.Set(line, "SpringLength", 7.5f);
            ((IList)f.Get(boat, "Moorings")).Add(line);
            Assert(!f.Matches(without, view, out string difference) && difference.Contains("anchor"), "a lost anchor: " + difference);
            Assert(f.Matches(f.Build(view), view, out difference), "the export keeps the anchor and line of a stock hull: " + difference);
            byte[] with = f.AddGear(without, boat, anchorScene: 29, ropeScene: 23, line);
            Assert(f.Matches(with, view, out difference), "anchor and line are found: " + difference);
            f.Set(line, "SpringLength", 9f);
            Assert(!f.Matches(with, view, out difference) && difference.Contains("mooring"), "changed line length: " + difference);
            f.Set(line, "SpringLength", 7.5f);
            f.Set(boat, "AnchorLength", 0.5f);
            Assert(!f.Matches(with, view, out difference) && difference.Contains("anchor"), "changed anchor length: " + difference);
            f.Set(boat, "AnchorLength", 0.35f);
            ((IList)f.Get(boat, "Moorings")).Clear();
            Assert(!f.Matches(with, view, out difference) && difference.Contains("mooring"), "an extra line: " + difference);
        });

        Test("HostThisGame T05: the connected owner's stop passes the slot to the single writer", () =>
        {
            using var module = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var host = module.MainModule.GetType("SailwindCoop.Runtime.EmbeddedHostController");
            bool Calls(Mono.Cecil.TypeDefinition type, string from, string to) =>
                type.Methods.Concat(type.NestedTypes.SelectMany(n => n.Methods)).Any(m => m.Name.Contains(from) && m.HasBody &&
                    m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == to));
            Assert(Calls(host, "TryStopPublishedOwner", "BeginHostedSlotWrite") && Calls(host, "TryStopPublishedOwner", "TrySaveOwner") &&
                Calls(host, "BeginHostedSlotWrite", "TryCaptureOwnerExport"), "owner stop uses the hosted slot");
        });
    }

    // A real WorldServerHost with an owner, a guest in the same crew and a vanilla slot, all in one temporary folder.
    private sealed class HostedSlotFixture : IDisposable
    {
        internal readonly string Slot, World, Config;
        internal readonly byte[] Original;
        internal string SourceDigest;
        internal readonly Guid Owner, Guest = Guid.NewGuid();
        private static readonly string OwnerKey = string.Concat(Enumerable.Repeat("ab", 32));
        private object _target;
        internal Guid OwnerBoat, GuestBoat;
        internal Action<string> Publishing;
        internal Action Published, AfterPublish;
        internal Exception BuildFailure;
        internal uint Corrupt;
        internal bool UseTarget = true;
        internal object Personal, Home;
        private readonly Assembly _plugin;
        private readonly Type _save;
        private readonly object _host, _transport, _controller;

        internal HostedSlotFixture(Assembly plugin, Type save, string root, bool durable = false, int nativeSlot = 3)
        {
            _plugin = plugin;
            _save = save;
            var identity = new object[] { OwnerKey, Guid.Empty };
            Assert((bool)Static("SailwindCoop.WorldServer.IdentityStore", "TryDerivePlayerIdFromHexKey", identity), "owner identity");
            Owner = (Guid)identity[1];
            Config = root;
            World = Path.Combine(root, "world");
            Slot = Path.Combine(root, "saves", "slot" + nativeSlot + ".save");
            Directory.CreateDirectory(Path.GetDirectoryName(Slot));
            object old = OldSave();
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, old);
                Original = stream.ToArray();
            }
            File.WriteAllBytes(Slot, Original);
            SourceDigest = Digest(Original);

            string worldId = Guid.NewGuid().ToString("N");
            object config = NewCore("ServerConfig");
            Set(config, "WorldId", worldId);
            if (durable) { Set(config, "DurableCommandWorld", true); Set(config, "DurableNativeConsumptionV1", true); }
            _transport = Activator.CreateInstance(Core("LiteNetLibWorldTransport"), 15, 45000, 0);
            _host = Activator.CreateInstance(Core("WorldServerHost"), World, _transport, config);
            Set(_host, "EmbeddedOwnerPlayerId", Owner);
            Set(_host, "_lastClusterTickMs", 1000000000L);
            Seed();
            _controller = Activator.CreateInstance(plugin.GetType("SailwindCoop.Runtime.EmbeddedHostController", true));
            Set(_controller, "_host", _host);
            Set(_controller, "_transport", _transport);
            Set(_controller, "_running", true);
        }

        internal byte[] SeedVittlesBinding(uint item,bool recipe=false,bool skillet=false,bool bigPot=false)
        {
            byte[] value={1,2,3};
            if(recipe||skillet)
            {
                byte[] model;
                var record=Item(Database,item);
                using(var stream=new MemoryStream())using(var w=new BinaryWriter(stream))
                {
                    if(skillet)
                    {
                        Set(record,"PrefabIndex",32707);Set(record,"Health",1f);
                        w.Write(1);w.Write(.25f);w.Write(1000001);w.Write(0);w.Write(0);
                        w.Write((ushort)1);w.Write(1000001);w.Write(.5f);
                    }
                    else {w.Write(1<<3);w.Write((ushort)1);w.Write("rice");w.Write(2.5f);}
                    model=stream.ToArray();
                }
                object serving = null;
                if(bigPot)
                {
                    Set(record,"PrefabIndex",157); Set(record,"Health",17.5f);
                    var profileType=_plugin.GetType("SailwindCoop.Net.GalleyPotProfile",true);
                    serving=Activator.CreateInstance(profileType, BindingFlags.Instance|BindingFlags.NonPublic, null,
                        new object[]{(byte)1,0f,0f,0f,0f,0f,0u}, null);
                }
                var packed=(byte[])Static("SailwindCoop.Net.GalleyScopedItem","Pack",new object[]{Get(record,"PrefabIndex"),bigPot?17.5f:skillet?1f:0f,0u,model,serving});
                using(var stream=new MemoryStream())using(var w=new BinaryWriter(stream))
                {w.Write((byte)1);w.Write(10d);w.Write(packed);value=stream.ToArray();}
            }
            return WriteVittlesBinding(item,value);
        }
        internal byte[] SeedPlainWaterBinding(uint item,float current,float captured,byte mode=1,byte[] payload=null,float bonus=0f)
        {
            var record=Item(Database,item);
            Set(record,"PrefabIndex",157);Set(record,"Health",current);Set(record,"Amount",0f);
            Set(record,"ExtraValues",new float[5]);
            var profileType=_plugin.GetType("SailwindCoop.Net.GalleyPotProfile",true);
            object serving=Activator.CreateInstance(profileType, BindingFlags.Instance|BindingFlags.NonPublic, null,
                new object[]{mode,0f,0f,0f,bonus,0f,0u}, null);
            var packed=(byte[])Static("SailwindCoop.Net.GalleyScopedItem","Pack",new object[]{157,captured,0u,payload,serving});
            using(var stream=new MemoryStream())using(var w=new BinaryWriter(stream))
            {w.Write((byte)1);w.Write(10d);w.Write(packed);return WriteVittlesBinding(item,stream.ToArray());}
        }
        private byte[] WriteVittlesBinding(uint item,byte[] value)
        {
            uint mod=(uint)Static("SailwindCoop.Net.ModIdHasher","ComputeModId",new object[] { "com.pander33.sailwind.vittles.item" });
            // Prepare a real persistent ModApi key in the actual running synthetic host.
            object state=Get(_host,"ModApi"); Type scope=Core("ModStateStore").GetMethod("TryWriteState").GetParameters()[1].ParameterType;
            var parameters=Core("ModStateStore").GetMethod("TryWriteState").GetParameters();
            object[] args={ mod, Enum.Parse(scope,"Item"),(ushort)1,Guid.Empty,item,"",value,
                Enum.Parse(parameters[7].ParameterType,"Public"),Enum.Parse(parameters[8].ParameterType,"ScopeAuthorityOnly"),true,false,0u };
            Assert((bool)Core("ModStateStore").GetMethod("TryWriteState").Invoke(state,args),"write real recipe binding");
            // No checkpoint or manual sidecar flush. The owner export capture must include the live write.
            return value;
        }
        internal void CheckpointRemovedVittlesItem(uint id)
        {
            object pot = AddItem(Database, id, 156, "VesselDeck", OwnerBoat);
            Set(pot, "Health", 0f);
            SeedVittlesBinding(id, recipe:true);
            Set(pot, "Placement", "Tombstone");
            Invoke(_host, "WriteEmbeddedCheckpoint");
        }
        internal object Database => Get(_host, "Database");
        internal IDictionary Sidecars => (IDictionary)Get(Database, "Sidecars");
        internal bool Running => (bool)Get(_controller, "IsRunning");
        internal bool Recovery => (bool)Get(_controller, "RecoveryRequired");
        internal bool Drained => (bool)Get(_host, "IsDraining");
        internal string BackupFolder => Path.Combine(Config, "SailwindCoop", "slot-backups");
        internal string[] Backups() => Directory.Exists(BackupFolder) ? Directory.GetFiles(BackupFolder) : new string[0];
        internal static string Digest(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        internal object OpenFromUnityPath(string observed, int nativeSlot)
        {
            object prompt = Static("SailwindCoop.Runtime.HostedSlotRestore", "TryOpen",
                new object[] { Config, Path.GetDirectoryName(Slot).Replace(Path.DirectorySeparatorChar, '/'),
                    observed.Replace(Path.DirectorySeparatorChar, '/'), nativeSlot, 0, 0 });
            if (prompt != null) Assert(System.Threading.SpinWait.SpinUntil(() => !(bool)Get(prompt, "Checking"), 10000),
                "the restore inspection did not finish");
            return prompt;
        }
        // Construct the actual T08 Target through the public host flow. A separate idle controller
        // models the startup gateway; the fixture's running controller then executes the real stop.
        internal void BindActualTarget(bool cold, Action beforeCold = null)
        {
            int nativeSlot = int.Parse(Path.GetFileNameWithoutExtension(Slot).Substring(4));
            var selectionType = _plugin.GetType("SailwindCoop.Runtime.HostThisGameSelection",true);
            object scope = FormatterServices.GetUninitializedObject(selectionType);
            var lease = Activator.CreateInstance(_plugin.GetType("SailwindCoop.Runtime.LocalInstanceSlot+Lease",true),AnyMember,null,new object[]{0,null,"fixture"},null);
            Set(scope,"Slot",nativeSlot);Set(scope,"Lease",lease);Set(scope,"SlotPath",Slot);Set(scope,"ConfigRoot",Config);
            var type = _plugin.GetType("SailwindCoop.Runtime.HostThisGameLink",true);
            var idle = Activator.CreateInstance(_controller.GetType());
            var source=ReadSlot();
            var box=Activator.CreateInstance(typeof(T08Continue<>).MakeGenericType(source.GetType()), new object[]{(Func<object,int,bool>)((sc,n)=>true)});
            var start=type.GetMethod("StartOwner",AnyMember);
            var gateway=Delegate.CreateDelegate(start.GetParameters()[4].ParameterType,box,"Invoke");
            object binding=type.GetMethod("ForSelection",AnyMember).Invoke(null,new[]{scope});
            var world=Guid.Parse((string)Get(Database,"WorldId"));
            if(Home!=null)Set(binding,"Home",Home);
            Assert((bool)start.Invoke(binding,new object[]{world,SourceDigest,source,7,gateway,idle}),"fresh linked target");
            if(cold)
            {
                beforeCold?.Invoke();
                idle=Activator.CreateInstance(_controller.GetType());
                // The native menu supplies forward slashes on Windows, even for an absolute drive path.
                object prompt = OpenFromUnityPath(Slot, nativeSlot);
                Assert(prompt != null, "cold Continue must find the original slot link");
                source = Invoke(prompt, "ReadPersonal");
                binding = Invoke(prompt, "OpenLink");
                Assert((bool)type.GetMethod("StartLinked",AnyMember).Invoke(binding,new object[]{world,false,source,7,gateway,idle}),"cold linked target");
            }
            _target=Get(idle,"SlotTarget");
            Set(_controller,"SlotTarget",_target);
        }
        // The same reversible stop as the controller's, with the owner's authenticated capture replaced by the live database.
        internal bool Stop(out string error)
        {
            if (UseTarget && _target == null)
            {
                object target = _target = Activator.CreateInstance(_plugin.GetType("SailwindCoop.Runtime.HostedSlotTarget", true), true);
                Set(target, "Slot", 4); // the number on the button: slot3.save is slot 4, as HostThisGameLink sets it
                Set(target, "Path", Slot);
                Set(target, "ConfigRoot", Config);
                Set(target, "SourceDigest", SourceDigest);
                Set(target, "Publishing", (Action<string>)(d => Publishing?.Invoke(d)));
                Set(target, "Published", (Action)(() => AfterPublish?.Invoke()));
                if (Personal != null) Set(target, "Personal", Personal);
                if (Home != null) Set(target, "Home", Home);
                Set(_controller, "SlotTarget", target);
            }
            Type controller = _controller.GetType();
            string last = "";
            MethodInfo begin = controller.GetMethods(AnyMember).Single(m => m.Name == "BeginHostedSlotWrite" && m.GetParameters().Length == 2);
            object write = begin.Invoke(_controller, new object[] { CaptureDelegate(), null });
            Assert((write != null) == UseTarget, "a slot write exists exactly when a target is set");
            Type writeStop = controller.GetNestedType("WriteMenuStop", AnyMember);
            object stopTarget = Activator.CreateInstance(Core("EmbeddedMenuStopTarget"), AnyMember, null,
                new object[] { _host, (Func<bool>)(() => Running) }, null);
            bool Write(out string failure)
            {
                var args = new object[] { true, write == null ? null : Get(write, "Stage"), write == null ? null : Get(write, "RecordStop"), null };
                bool ok = (bool)Core("WorldServerHost").GetMethod("TrySaveRecordAndDrain", AnyMember).Invoke(_host, args);
                failure = last = (string)args[3];
                return ok;
            }
            var run = new object[] { stopTarget, World, Delegate.CreateDelegate(writeStop, new StopWriter(Write), "Invoke"),
                (Func<bool>)(() => { controller.GetMethod("StopNow", AnyMember).Invoke(_controller, null); return !Running; }), null };
            bool stopped = (bool)controller.GetMethod("TryRunMenuStop", AnyMember).Invoke(_controller, run);
            error = (string)run[4] ?? last;
            return stopped;
        }

        private delegate bool WriteStop(out string failure);
        private sealed class StopWriter
        {
            private readonly WriteStop _write;
            internal StopWriter(WriteStop write) { _write = write; }
            public bool Invoke(out string failure) => _write(out failure);
        }

        private Delegate CaptureDelegate()
        {
            Type source = Core("OwnerExportSource");
            return Delegate.CreateDelegate(typeof(Func<>).MakeGenericType(source),
                Activator.CreateInstance(typeof(Capture<>).MakeGenericType(source), (Func<object>)CaptureSource), "Read");
        }
        private sealed class Capture<T>
        {
            private readonly Func<object> _read;
            public Capture(Func<object> read) { _read = read; }
            public T Read() => (T)_read();
        }

        private object CaptureSource()
        {
            if (BuildFailure != null) throw BuildFailure;
            object source = Invoke(_host, "CaptureOwnerExport", Owner);
            if (Corrupt != 0u)
            {
                // Two rows with one native id: the importer has to renumber one, so the save cannot match.
                object db = Get(source, "World"), copy = Invoke(Item(db, Corrupt), "Clone");
                Set(copy, "Amount", 9f);
                ((IDictionary)Get(db, "Items"))[Corrupt + 5000u] = copy;
            }
            return source;
        }

        internal object View() => Static("SailwindCoop.WorldServer.OwnerExportView", "Create", new[] { Database, Owner });
        internal byte[] Build(object view) => (byte[])Static("SailwindCoop.Sync.WorldPackExporter", "BuildHostedSave",
            new[] { view, Owner, null, Original, null });
        internal bool Matches(byte[] bytes, object view, out string difference)
        {
            var args = new object[] { bytes, view, null };
            bool same = (bool)Static("SailwindCoop.Sync.HostedSlotVerifier", "Matches", args);
            difference = (string)args[2];
            return same;
        }

        internal byte[] AddGear(byte[] bytes, object boat, int anchorScene, int ropeScene, object line)
        {
            object container;
            using (var stream = new MemoryStream(bytes)) container = new BinaryFormatter().Deserialize(stream);
            MethodInfo add = _plugin.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer", true).GetMethod("TryAddVanillaBoatAttachment", AnyMember);
            object rotation = Get(boat, "Rot");
            Assert((bool)add.Invoke(null, new[] { container, boat, 20, anchorScene, Vector(101f, -5f, 201f), rotation, true, 0, 0f }), "add the anchor row");
            Assert((bool)add.Invoke(null, new[] { container, boat, 20, ropeScene, Get(line, "TargetRealPos"), rotation, false, 4, Get(line, "SpringLength") }),
                "add the rope row");
            using var output = new MemoryStream();
            new BinaryFormatter().Serialize(output, container);
            return output.ToArray();
        }

        internal void Checkpoint(Action hook) => Set(Get(_host, "Checkpoints"), "BeforeCurrentManifestPublishForTest", hook);
        internal void FailCheckpoint(int which)
        {
            int writes = 0;
            Checkpoint(() => { if (++writes == which) throw new IOException("injected checkpoint failure"); });
        }

        internal void ClearMissions()
        {
            foreach (object crew in ((IDictionary)Get(Database, "Crews")).Values) ((IList)Get(crew, "SavedMissions")).Clear();
            ((IDictionary)Get(Database, "Items")).Remove(704u);
        }

        internal string AttachUnchangedHome(string id)
        {
            PromoteDeeds();
            Type deed = _plugin.GetType("SailwindCoop.Net.PlayerHomeDeed",true);
            uint mod=(uint)deed.GetField("Mod",AnyMember).GetValue(null);
            object state=Get(_host,"ModApi");
            var fn=state.GetType().GetMethod("TryWriteState"); var pars=fn.GetParameters();
            object scene=deed.GetMethod("Scene",AnyMember).Invoke(null,new object[]{id});
            object value=deed.GetMethod("Encode",AnyMember).Invoke(null,new object[]{id,Owner,0,true});
            object[] args={ mod, Enum.Parse(pars[1].ParameterType,"Scene"),(ushort)1,Guid.Empty,0u,scene,value,
                Enum.Parse(pars[7].ParameterType,"Public"),Enum.Parse(pars[8].ParameterType,"TransactionalCasOnly"),true,false,0u };
            Assert((bool)fn.Invoke(state,args),"seed a real scene title");
            string file=Path.Combine(Path.GetDirectoryName(Slot),Path.GetFileNameWithoutExtension(Slot),"com.yourname.playerhome.save");
            Directory.CreateDirectory(Path.GetDirectoryName(file)); byte[] bytes={3,81,5};File.WriteAllBytes(file,bytes);
            using var sha=SHA256.Create();
            Home=Activator.CreateInstance(_plugin.GetType("SailwindCoop.Sync.PlayerHomeSoloPin",true),AnyMember,null,
                new object[]{Slot,file,Convert.ToBase64String(sha.ComputeHash(bytes)),new[]{id},new Dictionary<int,string>()},null);
            return file;
        }

        internal void PromoteDeeds()
        {
            var fs=Core("DurableWorldFeatures"); var required=Enum.Parse(fs,"ModWorldOperationsV1, PlayerHomeDeedsV1");
            Invoke(Get(_host,"Checkpoints"),"FenceOptionalFeature",Database,required);
        }
        internal void FenceFeature(params string[] names)
        {
            foreach (string name in names)
                Invoke(Get(_host, "Checkpoints"), "FenceOptionalFeature", Database, Enum.Parse(Core("DurableWorldFeatures"), name));
        }

        private Guid _escrow;
        internal void SetDice(bool open)
        {
            object economy = Get(_host, "Economy");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (open)
            {
                _escrow = Guid.NewGuid();
                Assert((bool)Invoke(economy, "TryFundDiceEscrow", _escrow, (byte)0, 10, new[] { Owner, Guest }, now), "fund a round");
            }
            else Invoke(economy, "RecoverDiceEscrows", true, now);
        }

        internal Assembly Plugin => _plugin;

        internal void AddSlotObjects(params int[] scenes)
        {
            object save = ReadSlot();
            var rows = (IList)Get(save, "savedObjects");
            foreach (int scene in scenes)
            {
                object row = FormatterServices.GetUninitializedObject(rows.GetType().GetGenericArguments()[0]);
                Set(row, "sceneIndex", scene);
                Set(row, "extraSetting", true);
                rows.Add(row);
            }
            using (var stream = new MemoryStream())
            {
                new BinaryFormatter().Serialize(stream, save);
                File.WriteAllBytes(Slot, stream.ToArray());
            }
            SourceDigest = Digest(File.ReadAllBytes(Slot));
        }

        internal object ReadSlot()
        {
            using var stream = File.OpenRead(Slot);
            object result = new BinaryFormatter().Deserialize(stream);
            Assert(_save.IsInstanceOfType(result), "the slot is not a vanilla save");
            return result;
        }

        internal object ReadWorld()
        {
            var args = new object[] { World, null, null, null };
            Assert((bool)Static("SailwindCoop.WorldServer.CheckpointWriter", "TryLoadLatestValidReadOnly", args), "the world is unreadable");
            return args[1];
        }
        internal bool HasLeftBehind(object world) => ((IDictionary)Get(world, "Sidecars")).Contains("host_left_behind");

        internal object Player(object db, Guid id) => ((IDictionary)Get(db, "Players"))[id];
        internal object Vessel(object db, Guid id) => ((IDictionary)Get(db, "Vessels"))[id];
        internal object Item(object db, uint id) => ((IDictionary)Get(db, "Items"))[id];
        internal int Count(object db, string name) => ((IDictionary)Get(db, name)).Count;
        internal object NewCore(string name, string space = "SailwindCoop.WorldServer.") =>
            Activator.CreateInstance(_plugin.GetType(space + name, true), true);
        internal object Vector(float x, float y, float z) => Activator.CreateInstance(Core("VesselRecord").GetField("RealPos").FieldType, x, y, z);

        internal object Get(object target, string name)
        {
            for (Type t = target.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo field = t.GetField(name, AnyMember | BindingFlags.DeclaredOnly);
                if (field != null) return field.GetValue(target);
                PropertyInfo property = t.GetProperty(name, AnyMember | BindingFlags.DeclaredOnly);
                if (property != null) return property.GetValue(target);
            }
            throw new MissingMemberException(target.GetType().Name, name);
        }
        internal void Set(object target, string name, object value)
        {
            Type t = target.GetType();
            FieldInfo field = t.GetField(name, AnyMember);
            if (field != null) field.SetValue(target, field.FieldType.IsEnum && value is string text ? Enum.Parse(field.FieldType, text) : value);
            else (t.GetProperty(name, AnyMember) ?? throw new MissingMemberException(t.Name, name)).SetValue(target, value);
        }

        internal object Static(string type, string method, object[] args) => Call(_plugin.GetType(type, true), null, method, args);
        private object Invoke(object target, string method, params object[] args) => Call(target.GetType(), target, method, args);
        private static object Call(Type type, object target, string method, object[] args)
        {
            MethodInfo found = type.GetMethods(AnyMember).Where(m => m.Name == method && m.GetParameters().Length >= args.Length &&
                m.GetParameters().Skip(args.Length).All(p => p.IsOptional)).OrderBy(m => m.GetParameters().Length).FirstOrDefault() ??
                throw new MissingMethodException(type.Name, method);
            ParameterInfo[] parameters = found.GetParameters();
            if (parameters.Length > args.Length) args = args.Concat(parameters.Skip(args.Length).Select(p => p.DefaultValue)).ToArray();
            try { return found.Invoke(target, args); }
            catch (TargetInvocationException e) { throw new InvalidOperationException(method + ": " + e.InnerException.Message, e.InnerException); }
        }
        private Type Core(string name) => _plugin.GetType("SailwindCoop.WorldServer." + name, true);

        private object OldSave()
        {
            object result = FormatterServices.GetUninitializedObject(_save);
            Set(result, "day", 9);
            Set(result, "gameVersion", 1);
            Set(result, "time", 8f);
            Set(result, "playerCurrency", new[] { 500, 0, 0, 0 });
            Set(result, "modData", new Dictionary<string, string> { ["some.mod"] = "kept" });
            FieldInfo missions = _save.GetField("savedMissions");
            Type mission = missions.FieldType.GetElementType();
            Array journal = Array.CreateInstance(mission, 5);
            journal.SetValue(Activator.CreateInstance(mission, 4, 0, 1, 5, 6, 111, 0.1f, 20f, 1, 17), 4);
            missions.SetValue(result, journal);
            foreach (string list in new[] { "savedObjects", "savedPrefabs" })
                Set(result, list, Activator.CreateInstance(_save.GetField(list).FieldType));
            return result;
        }

        private void Seed()
        {
            object db = Database;
            foreach (string name in new[] { "Vessels", "VesselByBoatIndex", "Items" }) ((IDictionary)Get(db, name)).Clear();
            Set(db, "GameDay", 12);
            Static("SailwindCoop.WorldServer.EmbeddedWorldOrigin", "RecordNew", new[] { db, Owner, OwnerKey });
            object owner = Invoke(db, "GetOrCreatePlayerWithOptions", Owner, "Owner", "", false, true);
            object guest = Invoke(db, "GetOrCreatePlayerWithOptions", Guest, "Guest", "", false, true);
            var crews = (IDictionary)Get(db, "Crews");
            Guid crewId = Guid.NewGuid();
            object crew = NewCore("CrewRecord");
            crews.Clear();
            Set(crew, "CrewId", crewId);
            Set(crew, "LeaderPlayerId", Owner);
            Set(crew, "IsExplicitTeam", true);
            Set(crew, "UseSharedTreasury", false);
            crews[crewId] = crew;
            foreach (object player in new[] { owner, guest })
            {
                Set(player, "CrewId", crewId);
                Set(player, "HasCompletedInitialSpawn", true);
                ((IList)Get(crew, "MemberPlayerIds")).Add(Get(player, "PlayerId"));
            }
            Static("SailwindCoop.WorldServer.HostCrewRecord", "Record", new[] { db, Owner, crewId });
            Set(owner, "Currencies", new[] { 900, 0, 0, 0 });
            Set(guest, "Currencies", new[] { 77, 0, 0, 0 });

            OwnerBoat = AddBoat(db, 20, Owner, crewId, 100f);
            GuestBoat = AddBoat(db, 40, Guest, crewId, 300f);
            object boat = Vessel(db, OwnerBoat);
            Type sail = Get(boat, "Sails").GetType().GetElementType();
            Array sails = Array.CreateInstance(sail, 1);
            object first = Activator.CreateInstance(sail);
            Set(first, "Prefab", 7);
            Set(first, "Mast", 1);
            Set(first, "Color", 3);
            Set(first, "Height", 2.25f);
            Set(first, "Health", 0.8f);
            sails.SetValue(first, 0);
            Set(boat, "Sails", sails);
            Set(boat, "HasCustomRig", true);
            Set(boat, "HullColors", new[] { 1, 2, 3 });
            Set(boat, "WaterLevel", 0.25f);

            object belt = AddItem(db, 701u, 5, "PlayerBelt", Guid.Empty);
            Set(belt, "HolderPlayerId", Owner);
            Set(belt, "SlotKey", (byte)1);
            ((uint[])Get(owner, "BeltItemIds"))[1] = 701u;
            AddItem(db, 702u, 30, "VesselDeck", OwnerBoat);
            Set(AddItem(db, 703u, 31, "Container", OwnerBoat), "ParentItemId", 702u);
            object crate = AddItem(db, 704u, 55, "VesselDeck", OwnerBoat);
            Set(crate, "MissionIndex", 2);
            Set(crate, "AccessMode", "Personal");
            Set(crate, "OwnerPlayerId", Guest); // the guest accepted the crew's mission
            Set(AddItem(db, 801u, 8, "VesselDeck", GuestBoat), "OwnerPlayerId", Guest);
            object mission = Activator.CreateInstance(Get(crew, "SavedMissions").GetType().GetGenericArguments()[0]);
            Set(mission, "MissionIndex", (byte)2);
            Set(mission, "GoodPrefabIndex", 55);
            Set(mission, "GoodCount", 1);
            Set(mission, "TotalPrice", 250);
            Set(mission, "DueDay", 30);
            ((IList)Get(crew, "SavedMissions")).Add(mission);
        }

        private Guid AddBoat(object db, int model, Guid owner, Guid crew, float x)
        {
            object boat = NewCore("VesselRecord");
            Guid id = Guid.NewGuid();
            Set(boat, "VesselId", id);
            Set(boat, "BoatIndex", (ushort)model);
            Set(boat, "PrefabIndex", model);
            Set(boat, "Generation", Convert.ChangeType(1, Core("VesselRecord").GetField("Generation").FieldType));
            Set(boat, "OwnerCrewId", crew);
            Set(boat, "OriginalOwnerPlayerId", owner);
            Set(boat, "RealPos", Vector(x, 1f, 200f));
            Set(boat, "Rot", Get(boat, "Rot").GetType().GetProperty("identity").GetValue(null));
            Set(boat, "SimState", "Simulated");
            ((IDictionary)Get(db, "Vessels"))[id] = boat;
            ((IDictionary)Get(db, "VesselByBoatIndex"))[(ushort)model] = id;
            return id;
        }

        internal object AddItem(object db, uint id, int prefab, string placement, Guid boat)
        {
            object item = NewCore("ItemRecord");
            Set(item, "ItemId", id);
            Set(item, "PrefabIndex", prefab);
            Set(item, "MissionIndex", -1);
            Set(item, "Placement", placement);
            Set(item, "VesselId", boat);
            Set(item, "LocalPos", Vector(0.5f, 1f, 1.5f));
            Set(item, "Amount", 5f);
            Set(item, "Health", 1f);
            Set(item, "ItemRevision", Convert.ChangeType(1, Core("ItemRecord").GetField("ItemRevision").FieldType));
            ((IDictionary)Get(db, "Items"))[id] = item;
            return item;
        }

        public void Dispose()
        {
            try { ((IDisposable)_host).Dispose(); } catch (Exception) { }
        }
    }
}
