using OpenSubSpace.Extensions.Plugin.Packs;
using Xunit;

namespace OpenSubSpace.Extensions.Tests.Packs;

public class PacksSettingTests
{
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(".x")]
    public void An_id_starting_with_a_dot_is_refused(string id)
    {
        Assert.False(PacksSetting.IsValidPackId(id));

        PacksSetting? setting = PacksSetting.Parse($"{id} 1.0.0", "", out PacksError? error);

        Assert.Null(setting);
        Assert.Equal("invalid_pack_id", error!.Code);
        Assert.Equal("Required", error.Where);
        Assert.Equal(
            $"Required pack id \"{id}\" is not a valid pack id: use lowercase letters, digits, \".\", \"_\" or \"-\" (at most 64). The id must not start with \".\".",
            error.Message);
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("x.")]
    public void A_dot_inside_an_id_stays_valid(string id)
    {
        Assert.True(PacksSetting.IsValidPackId(id));

        PacksSetting? setting = PacksSetting.Parse($"{id} 1.0.0", "", out PacksError? error);

        Assert.NotNull(setting);
        Assert.Null(error);
        var pack = Assert.Single(setting!.Required);
        Assert.Equal(id, pack.PackId);
    }
}