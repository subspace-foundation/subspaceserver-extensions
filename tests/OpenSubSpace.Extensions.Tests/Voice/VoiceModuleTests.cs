using OpenSubSpace.Extensions.Plugin;
using OpenSubSpace.Extensions.Plugin.Voice;
using OpenSubSpace.Extensions.Tests.Plugin;
using SS.Core;
using SS.Core.ComponentInterfaces;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Voice;

/// <summary>
/// Loads <see cref="VoiceModule"/> after the extension module. Players here never reach an
/// arena (that needs the whole server), so these cover loading and what is dropped before
/// the rules; tests/smoke/zone-smoke.sh covers the broadcast with real clients.
/// </summary>
public sealed class VoiceModuleTests : ZoneTestBase
{
    private static byte[] Data(params byte[] payload) => Frame(0, new DataBody(payload));

    [Fact]
    public async Task Loads_after_the_extension_module_and_unloads_cleanly()
    {
        await LoadAsync();
        Assert.True(await _manager.LoadModuleAsync<VoiceModule>());
        Assert.True(_manager.TryGetModuleInfo(typeof(VoiceModule), out ModuleInfo info));
        Assert.Contains("PLAY_REQ", info.Description);

        Assert.True(await _manager.UnloadModuleAsync(typeof(VoiceModule)));
        Assert.True(await _manager.UnloadModuleAsync(typeof(ExtensionModule)));
    }

    [Fact]
    public async Task Does_not_load_without_the_extension_module()
    {
        Assert.False(await _manager.LoadModuleAsync<VoiceModule>());
    }

    [Fact]
    public async Task Requests_from_a_player_not_playing_in_an_arena_and_bad_payloads_are_dropped()
    {
        await LoadAsync();
        Assert.True(await _manager.LoadModuleAsync<VoiceModule>());
        Player player = _players.NewPlayer(ClientType.Continuum);
        Handshake(player, Voice.Entry);
        int sent = _network.Sent.Count;

        Receive(player, Data(0x01, 0x01));             // PLAY_REQ, but not in an arena yet
        Receive(player, Data());                       // truncated
        Receive(player, Data(0x01, 0x00));             // clip 0: malformed
        Receive(player, Data(0x09, 0x01));             // unknown voice message
        Receive(player, Data(0x02, 0x01, 0x05, 0x00)); // PLAY from a client is never relayed
        Receive(player, Data(0x03, 0x02));             // NACK from a client

        Assert.Equal(sent, _network.Sent.Count);
    }
}
