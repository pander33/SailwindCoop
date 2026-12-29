using System;
using System.IO;
using System.Text;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestPlayerHomePortableLayout(string root)
    {
        string world=NewPlayableWorld(root,"home-deeds-portable");
        var cfg=ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(world,"server.config.json"),true,out _);
        string regular=Path.Combine(root,"home-prior.json"), lossy=Path.Combine(root,"home-unsupported.json");
        SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world,regular,cfg);
        var before=File.ReadAllText(regular);
        var prior=PortableTransferReader.Parse(File.ReadAllBytes(regular));
        Assert(prior.RequiredFeatures==DedicatedWorldProfile.RequiredFeatures,"Control: ordinary partial export still opens.");

        using(var host=M5OrdinaryStartup(world).Open(new NullTransport()))
        {
            host.Checkpoints.FenceOptionalFeature(host.Database,PlayerHomeDeeds.Features);
            Assert(host.TryFinalizeShutdown(out var error),"Close world with canonical Player Home marker: "+error);
        }
        Refused(()=>SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world,lossy,cfg),"Do not publish a portable file that drops the paid title.");
        Assert(!File.Exists(lossy),"Lossy export refused before publication.");

        const string separator="\",\"payload\":";
        int start=before.IndexOf(separator,StringComparison.Ordinal)+separator.Length;
        var body=before.Substring(start,before.Length-start-1);
        var newBody=body.Replace("\"requiredFeatures\":"+(int)prior.RequiredFeatures+",",
            "\"requiredFeatures\":"+(int)(prior.RequiredFeatures|PlayerHomeDeeds.Features)+",",StringComparison.Ordinal);
        Assert(newBody!=body,"Actual prior JSON contains the required feature field.");
        var digest=CheckpointWriter.ComputeSha256Hex(Encoding.UTF8.GetBytes(newBody)).ToUpperInvariant();
        var adjusted=before.Substring(0,start-separator.Length-64)+digest+separator+newBody+"}";
        string reason=null;
        try { PortableTransferReader.Parse(Encoding.UTF8.GetBytes(adjusted)); }
        catch(InvalidDataException e) { reason=e.Message; }
        Assert(reason?.Contains("Player Home deeds")==true,"Expected the deed loss explanation, got: "+reason);
    }

}
