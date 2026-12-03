using OpenSubSpace.Extensions.Plugin;
using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Core.Modules;
using SS.Packets.Game;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Plugin;

/// <summary>
/// Loads <see cref="ExtensionModule"/> through SubspaceServer's own module manager, with the
/// server's real log manager and a recording network. (tests/smoke/zone-smoke.sh loads it
/// in a full zone.)
/// </summary>
public class ExtensionModuleTests
{
    [Fact]
    public async Task Loads_registers_the_extension_frame_and_unloads()
    {
        var network = new RecordingNetwork();
        var manager = new ModuleManager();
        try
        {
            Assert.True(await manager.LoadModuleAsync<ObjectPoolManager>());
            Assert.True(await manager.LoadModuleAsync<LogManager>());
            manager.RegisterInterface<INetwork>(network);

            Assert.True(await manager.LoadModuleAsync<ExtensionModule>());

            Assert.True(manager.TryGetModuleInfo(typeof(ExtensionModule), out ModuleInfo info));
            Assert.Contains("extension frame", info.Description);
            Assert.Equal((C2SPacketType)0x40, ExtensionModule.ExtensionPacketType);
            Assert.NotNull(network.Handlers[(C2SPacketType)0x40]);

            Assert.True(await manager.UnloadModuleAsync(typeof(ExtensionModule)));
            Assert.Null(network.Handlers[(C2SPacketType)0x40]);
        }
        finally
        {
            await manager.UnloadAllModulesAsync();
        }
    }

    [Fact]
    public async Task Does_not_load_without_a_network()
    {
        var manager = new ModuleManager();
        try
        {
            Assert.True(await manager.LoadModuleAsync<ObjectPoolManager>());
            Assert.True(await manager.LoadModuleAsync<LogManager>());

            Assert.False(await manager.LoadModuleAsync<ExtensionModule>());
        }
        finally
        {
            await manager.UnloadAllModulesAsync();
        }
    }
}
