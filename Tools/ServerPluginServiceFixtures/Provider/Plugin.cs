using Fixture.Shared;
using SailwindCoop.Server.Contracts;
namespace Fixture.Provider;
public sealed class ProviderPlugin : ServerPluginBase
{
    public override PluginMetadata Metadata { get; } = new() { Guid = "com.smoke.fixture.provider", DisplayName = "Fixture Provider" };
    private sealed class Banner : IBanner { public string Text => "fixture-banner"; }
    public override void OnLoad(IPluginContext ctx) => ctx.Services.Register<IBanner>(new Banner());
}
public sealed class CoPackConsumer : ServerPluginBase
{
    public override PluginMetadata Metadata { get; } = new() { Guid = "com.smoke.fixture.copack", DisplayName = "Fixture Co-pack", Dependencies = new[] { new PluginDependencySpec { Guid = "com.smoke.fixture.provider" } } };
    public override void OnStart(IPluginContext ctx)
    {
        var result = ctx.Services.TryGet<IBanner>(out var value) ? value.Text : "missing";
        ctx.Commands.RegisterCommand("fixturesame", (_, _) => result);
    }
}