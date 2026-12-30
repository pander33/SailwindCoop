using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestCombinedDurableMarkers(string root)
    {
        var all=DedicatedWorldProfile.RequiredFeatures|DurableWorldLayout.Promotable;
        var wide=all|DurableWorldFeatures.AdminLabV1;
        var marker=DurableWorldLayout.Encode(wide);
        var lines=System.Text.Encoding.ASCII.GetString(marker).Split('\n');
        Assert(((uint)all & 0xC0000000u)==0xC0000000u && new[] {"RNB1","RKW1"}.All(s=>lines.Count(x=>x==s)==1),
            "the independently evolved rental bit 30 and knife bit 31 have distinct, unique physical stamps");
        Assert(marker.Length>256 && marker.Length<=DurableWorldLayout.MaxMarkerBytes &&
            DurableWorldLayout.Decode(marker)==wide,"All combinations of playable features plus LAB round-trip beyond the old 256-byte cap.");
        var bad=new byte[DurableWorldLayout.MaxMarkerBytes+1];
        Refused(()=>DurableWorldLayout.Decode(bad),"Marker is still bounded.");
        var wideDir=Path.Combine(root,"all-markers-wide");
        var path=Path.Combine(wideDir,CheckpointWriter.DurableCommandArchiveMarker);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path,marker);
        Assert(CheckpointWriter.ReadVerifiedDurableCommandMarker(wideDir).SequenceEqual(marker),"The physical reader accepts the long valid marker.");
        File.WriteAllBytes(path,bad);
        Refused(()=>CheckpointWriter.ReadVerifiedDurableCommandMarker(wideDir),"The physical reader caps input before allocating it.");

        // Actual production (not LAB) world crosses the old cap as additional feature bits
        // are integrated. Ordinary and LAB markers cannot silently take each other's place.
        var fixture=new M5OwnedPackFixture(root,pending:false,beforeStop:host=>
        {
            host.Checkpoints.FenceOptionalFeature(host.Database,DurableWorldLayout.Promotable);
            Assert(host.Database.RequiredDurableFeatures==all,"One physical promotion retains all elected features.");
        });
        var ordinary=DurableWorldLayout.Encode(all);
        Assert(CheckpointWriter.ReadVerifiedDurableCommandMarker(fixture.Source).SequenceEqual(ordinary),"Published marker preserves every elected capability.");
        var restored=Path.Combine(fixture.Root,"wide-restored");
        string zip;
        using(var host=M5OrdinaryStartup(fixture.Source).Open(new NullTransport()))
        {
            string error=null;
            using(var backup=new SailwindCoop.Server.WorldBackupService(host,_=>{},e=>error=e)) backup.Request();
            Assert(error==null,"Write the all-features ZIP: "+error);
            zip=Directory.GetFiles(Path.Combine(fixture.Source,"backups"),"*.zip").Single();
            Assert(host.TryFinalizeShutdown(out var closed),"Confirm the closed cut for full transfer: "+closed);
        }
        using(var archive=ZipFile.OpenRead(zip))
        using(var reader=archive.GetEntry(CheckpointWriter.DurableCommandArchiveMarker).Open())
        using(var copy=new MemoryStream())
        { reader.CopyTo(copy); Assert(copy.ToArray().SequenceEqual(ordinary),"The backup contains the unchanged bytes."); }
        SailwindCoop.Server.WorldBackupRestoreCli.Restore(zip,restored);
        Assert(DiskMarker(restored)==all && CheckpointWriter.TryLoadCurrentValidReadOnly(restored,out var db,out _,out _) &&
            db.RequiredDurableFeatures==all,"Official restore preserves the complete feature marker and checkpoint.");

        string stage=M5EmptyPackStage(fixture.Root,"all-features-dedicated");
        string target=Path.Combine(Path.GetDirectoryName(stage),"all-features-target");
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(fixture.Source,out _,out _,out var cut),"Read the actual post-backup closed cut.");
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(fixture.Source,stage,target,
            StoppedWorldPackPreparation.TargetShell.Dedicated,cut.DurableFingerprint(),fixture.OwnerKey))
            transfer.ConfirmPreparation(transfer.Preview);
        Assert(DiskMarker(stage)==all && CheckpointWriter.TryLoadCurrentValidReadOnly(stage,out var copied,out _,out _) &&
            copied.RequiredDurableFeatures==all,"Stopped World Pack verified and copied the same full marker.");
        Console.WriteLine("All playable features marker: "+ordinary.Length+" bytes; with LAB: "+marker.Length+"; ceiling "+DurableWorldLayout.MaxMarkerBytes+".");
    }
}
