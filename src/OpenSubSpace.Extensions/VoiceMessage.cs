namespace OpenSubSpace.Extensions;

/// <summary>A Voice Menu payload was refused (spec page <c>voice-menu</c>). The payload is dropped.</summary>
public sealed class VoiceMessageException(ExtErrorCode code)
    : Exception($"voice payload refused: {code}")
{
    /// <summary><see cref="ExtErrorCode.Truncated"/>, <see cref="ExtErrorCode.UnknownMsg"/> or <see cref="ExtErrorCode.Malformed"/>.</summary>
    public ExtErrorCode Code { get; } = code;
}

/// <summary>
/// A Voice Menu message, carried in <c>DATA</c> frames on the voice pack's <c>pack_idx</c>
/// (spec page <c>voice-menu</c>, 0.1.0).
/// </summary>
public abstract record VoiceMessage
{
    public const byte PlayReqType = 0x01;
    public const byte PlayType = 0x02;
    public const byte NackType = 0x03;

    /// <summary><c>NACK</c> reason: the clip id is not one the server serves.</summary>
    public const byte NackInvalidClip = 1;

    /// <summary><c>NACK</c> reason: requests came too fast.</summary>
    public const byte NackTooFast = 2;

    /// <summary>Decodes a <c>DATA</c> payload. Bytes after the message's fields are ignored.</summary>
    /// <exception cref="VoiceMessageException">The payload is not a valid voice message.</exception>
    public static VoiceMessage Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
            throw new VoiceMessageException(ExtErrorCode.Truncated);

        switch (payload[0])
        {
            case PlayReqType:
                Need(payload, 2);
                return new PlayReq(NonZero(payload[1]));
            case PlayType:
                Need(payload, 4);
                return new Play(NonZero(payload[1]), (ushort)(payload[2] | payload[3] << 8));
            case NackType:
                Need(payload, 2);
                return new Nack(NonZero(payload[1]));
            default:
                throw new VoiceMessageException(ExtErrorCode.UnknownMsg);
        }
    }

    /// <summary>Encodes the message as a <c>DATA</c> payload.</summary>
    /// <exception cref="VoiceMessageException">A field is 0 (<see cref="ExtErrorCode.Malformed"/>).</exception>
    public abstract byte[] Encode();

    private static void Need(ReadOnlySpan<byte> payload, int length)
    {
        if (payload.Length < length)
            throw new VoiceMessageException(ExtErrorCode.Truncated);
    }

    private static byte NonZero(byte value) =>
        value != 0 ? value : throw new VoiceMessageException(ExtErrorCode.Malformed);

    /// <summary>C2S: play clip <paramref name="ClipId"/> (1–N).</summary>
    public sealed record PlayReq(byte ClipId) : VoiceMessage
    {
        public override byte[] Encode() => [PlayReqType, NonZero(ClipId)];
    }

    /// <summary>S2C: play clip <paramref name="ClipId"/>, asked for by player <paramref name="Pid"/>.</summary>
    public sealed record Play(byte ClipId, ushort Pid) : VoiceMessage
    {
        public override byte[] Encode() => [PlayType, NonZero(ClipId), (byte)Pid, (byte)(Pid >> 8)];
    }

    /// <summary>S2C: a request was refused, for <paramref name="Reason"/>.</summary>
    public sealed record Nack(byte Reason) : VoiceMessage
    {
        public override byte[] Encode() => [NackType, NonZero(Reason)];
    }
}
