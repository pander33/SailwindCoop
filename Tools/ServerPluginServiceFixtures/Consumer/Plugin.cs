using Fixture.Shared;
using SailwindCoop.Server.Contracts;
namespace Fixture.Consumer;
public sealed class ConsumerPlugin : ServerPluginBase
{
    public override PluginMetadata Metadata { get; } = new() { Guid = "com.smoke.fixture.consumer", DisplayName = "Fixture Consumer", Dependencies = new[] { new PluginDependencySpec { Guid = "com.smoke.fixture.provider" } } };
    public override void OnStart(IPluginContext ctx)
    {
        var result = ctx.Services.TryGet<IBanner>(out var value) ? value.Text : "missing";
        // Look up twice: the same problem should not spam the server's log.
        ctx.Services.TryGet<IBanner>(out _);
        ctx.Commands.RegisterCommand("fixtureseparate", (_, _) => result);
    }
}