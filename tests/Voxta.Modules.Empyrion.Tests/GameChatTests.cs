using Voxta.Modules.Empyrion.Bridge;
using Xunit;

namespace Voxta.Modules.Empyrion.Tests;

public class GameChatTests
{
    [Fact]
    public void First_list_is_the_baseline_then_new_prefixed_messages_pass()
    {
        var f = new GameChatFilter("@ida");
        Assert.Empty(f.Take([(1, "Global", "@ida old message")]));
        var sent = f.Take([(1, "Global", "@ida old message"), (2, "Faction", "hi all"), (3, "Faction", "@IDA: how's the ship?")]).ToList();
        Assert.Equal(["how's the ship?"], sent);
        Assert.Empty(f.Take([(3, "Faction", "@IDA: how's the ship?")]));
    }

    [Theory]
    [InlineData("@ida hello", "hello")]
    [InlineData("@ida, hello", "hello")]
    [InlineData("@idaho is a state", null)]
    [InlineData("hello @ida", null)]
    [InlineData("@ida", "")]
    public void Prefix(string text, string? expected) => Assert.Equal(expected, new GameChatFilter("@ida").Strip(text));

    [Fact]
    public void Empty_prefix_passes_everything()
    {
        var f = new GameChatFilter("");
        f.Take([]);
        Assert.Equal(["what's around?"], f.Take([(5, "Global", " what's around? ")]));
    }

    [Fact]
    public void Restarted_bridge_starts_a_new_baseline()
    {
        var f = new GameChatFilter("");
        f.Take([(40, "Global", "a")]);
        Assert.Empty(f.Take([(1, "Global", "after restart")]));
        Assert.Equal(["next"], f.Take([(1, "Global", "after restart"), (2, "Global", "next")]));
    }

    [Fact]
    public void Channels_per_choice()
    {
        Assert.True(GameChatChannels.Allows("private", "SinglePlayer"));
        Assert.False(GameChatChannels.Allows("private", "Global"));
        Assert.True(GameChatChannels.Allows("private_global", "Global"));
        Assert.False(GameChatChannels.Allows("private_global", "Faction"));
        Assert.True(GameChatChannels.Allows("all", "Alliance"));
        Assert.False(GameChatChannels.Allows("all", "Server"));
        Assert.False(GameChatChannels.Allows("off", "SinglePlayer"));
        Assert.False(GameChatChannels.Allows("nonsense", "Global")); // unknown → the safe default (whispers only)
    }

    [Fact]
    public void Mode_picks_the_setting()
    {
        Assert.Equal("private_global", GameChatChannels.For("SinglePlayer", "private", null));
        Assert.Equal("all", GameChatChannels.For("SinglePlayer", "private", "all"));
        Assert.Equal("private", GameChatChannels.For("DedicatedServer", null, "all"));
        Assert.Equal("private", GameChatChannels.For(null, null, null));
    }

    [Fact]
    public void Filtered_lines_feed_the_filter()
    {
        var f = new GameChatFilter(null);
        List<(long, string, string)> first = [(1, "Global", "old")];
        f.Take(GameChatChannels.Filter(first, "private_global"));
        List<(long, string, string)> next = [(1, "Global", "old"), (2, "Faction", "to my faction"), (3, "Global", "hello ida"), (4, "SinglePlayer", "psst")];
        Assert.Equal(["hello ida", "psst"], f.Take(GameChatChannels.Filter(next, "private_global")));
    }
}
