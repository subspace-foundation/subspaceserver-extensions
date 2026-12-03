using SS.Core;
using SS.Core.ComponentInterfaces;
using SS.Utilities;

namespace OpenSubSpace.Extensions.Plugin.Voice;

/// <summary>
/// The server side of the Voice Menu pack (spec page <c>voice-menu</c>, 0.1.0 draft): a
/// player holding <c>example.voice-menu</c> picks a clip, its client sends <c>PLAY_REQ</c> in
/// a pack <c>DATA</c> frame, and the server alone judges it.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Rate.</b> One request per player per <c>VoiceMenu:Interval</c> ticks (an arena
/// setting, default 200: the spec's one request per 2 seconds). Requests inside the interval
/// are dropped without an answer.</item>
/// <item><b>Clip id.</b> It must be 1 to <c>VoiceMenu:Clips</c> (an arena setting, default 3,
/// at most 255). Anything else is answered with <c>NACK</c> 1 to the requester alone, and
/// still counts against the rate.</item>
/// </list>
/// A valid request is sent as <c>PLAY</c> (clip id and the requester's pid) to every player
/// in the requester's arena who holds the pack, the requester included, each on their own
/// <c>pack_idx</c>. Players without the pack, classic clients included, are sent nothing.
/// Requests from a player not yet playing in an arena, payloads that don't decode, and
/// <c>PLAY</c> or <c>NACK</c> sent by a client are dropped. Nothing here disconnects a player.
/// Load it after <see cref="ExtensionModule"/>.
/// <code>
/// [ VoiceMenu ]
/// Clips = 3
/// Interval = 200
/// </code>
/// </remarks>
[ModuleInfo("""
    Open SubSpace Voice Menu: validates and rate-limits PLAY_REQ, broadcasts PLAY to the
    arena's pack holders. Needs the extension module.
    """)]
public sealed class VoiceModule(
    IExtensions extensions,
    ILogManager logManager,
    IConfigManager configManager,
    IPlayerData playerData) : IModule
{
    /// <summary>The pack this module implements.</summary>
    public const string PackId = "example.voice-menu";

    private const string Name = nameof(VoiceModule);

    private readonly IExtensions _ext = extensions ?? throw new ArgumentNullException(nameof(extensions));
    private readonly ILogManager _log = logManager ?? throw new ArgumentNullException(nameof(logManager));
    private readonly IConfigManager _config = configManager ?? throw new ArgumentNullException(nameof(configManager));
    private readonly IPlayerData _playerData = playerData ?? throw new ArgumentNullException(nameof(playerData));

    private PlayerDataKey<VoicePlayer> _pdKey;

    bool IModule.Load(IComponentBroker broker)
    {
        _pdKey = _playerData.AllocatePlayerData<VoicePlayer>();
        _ext.AddDataHandler(PackId, Data_Voice);
        _log.LogM(LogLevel.Info, Name, $"Voice Menu loaded (pack {PackId}).");
        return true;
    }

    bool IModule.Unload(IComponentBroker broker)
    {
        _ext.RemoveDataHandler(PackId, Data_Voice);
        _playerData.FreePlayerData(ref _pdKey);
        return true;
    }

    private void Data_Voice(Player player, ReadOnlySpan<byte> payload)
    {
        byte clipId;
        try
        {
            if (VoiceMessage.Decode(payload) is not VoiceMessage.PlayReq req)
            {
                // A server never relays a client's PLAY.
                _log.LogP(LogLevel.Drivel, Name, player, "Voice message from a client that isn't PLAY_REQ dropped.");
                return;
            }
            clipId = req.ClipId;
        }
        catch (VoiceMessageException ex)
        {
            _log.LogP(LogLevel.Drivel, Name, player, $"Voice payload dropped: {ex.Code}.");
            return;
        }

        if (player.Status != PlayerState.Playing || player.Arena is not Arena arena)
            return;
        if (!_ext.HasPack(player, PackId) || !player.TryGetExtraData(_pdKey, out VoicePlayer? vp))
            return;

        VoiceVerdict verdict;
        lock (vp)
        {
            verdict = VoiceRules.Judge(clipId, SettingsOf(arena), ServerTick.Now, ref vp.LastCounted);
        }

        switch (verdict)
        {
            case VoiceVerdict.TooFast:
                return; // costs one comparison; no answer, so it can't be used for amplification

            case VoiceVerdict.NackInvalidClip:
                _log.LogP(LogLevel.Drivel, Name, player, $"Invalid clip id {clipId}.");
                _ext.SendData(player, PackId, new VoiceMessage.Nack(VoiceMessage.NackInvalidClip).Encode());
                return;

            case VoiceVerdict.Play:
                byte[] play = new VoiceMessage.Play(clipId, (ushort)player.Id).Encode();
                foreach (Player to in HoldersIn(arena))
                    _ext.SendData(to, PackId, play);
                return;
        }
    }

    private VoiceSettings SettingsOf(Arena arena) =>
        arena.Cfg is ConfigHandle cfg
            ? VoiceSettings.From(
                _config.GetInt(cfg, "VoiceMenu", "Clips", VoiceSettings.DefaultClips),
                _config.GetInt(cfg, "VoiceMenu", "Interval", VoiceSettings.DefaultInterval))
            : VoiceSettings.Default;

    private List<Player> HoldersIn(Arena arena)
    {
        var holders = new List<Player>();
        _playerData.Lock();
        try
        {
            foreach (Player p in _playerData.Players)
            {
                if (p.Arena == arena && p.Status == PlayerState.Playing && _ext.HasPack(p, PackId))
                    holders.Add(p);
            }
        }
        finally
        {
            _playerData.Unlock();
        }
        return holders;
    }

    private sealed class VoicePlayer
    {
        public uint? LastCounted;
    }
}
