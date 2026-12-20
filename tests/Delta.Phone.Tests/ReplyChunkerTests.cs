using Delta.Phone.WatchLink;
using Xunit;

namespace Delta.Phone.Tests;

public class ReplyChunkerTests
{
    [Fact]
    public void ShortTextIsOnePart() =>
        Assert.Equal(["The capital of Australia is Canberra."], ReplyChunker.Split("The capital of Australia is Canberra."));

    [Fact]
    public void StripsMarkdownAndEmoji() =>
        Assert.Equal(["Tomorrow at 7:00 PM there is a Planning Meeting."],
            ReplyChunker.Split("Tomorrow at 7:00 PM there is a **Planning Meeting**. 🎉"));

    [Fact]
    public void ListItemsBecomeSentences() =>
        Assert.Equal(["item one. item two. numbered three."], ReplyChunker.Split("- item one\n- item two\n1. numbered three"));

    [Fact]
    public void LongTextSplitsOnSentencesWithinLimit()
    {
        var text = string.Join(" ", Enumerable.Range(1, 12).Select(i => $"This is sentence number {i}, which is moderately long."));
        var parts = ReplyChunker.Split(text);

        Assert.True(parts.Count > 1);
        Assert.All(parts, p => Assert.True(p.Length <= ReplyChunker.DefaultMaxChars));
        Assert.All(parts, p => Assert.EndsWith(".", p));
        Assert.Equal(text, string.Join(" ", parts));
    }

    [Fact]
    public void HugeWordIsSplitNotLost()
    {
        var parts = ReplyChunker.Split(new string('x', 700));
        Assert.Equal(700, parts.Sum(p => p.Count(c => c == 'x')));
        Assert.All(parts, p => Assert.True(p.Length <= ReplyChunker.DefaultMaxChars));
    }

    [Theory]
    [InlineData("Which Talia do you mean, your sister or Talia from work?", true)]
    [InlineData("Want me to add it to the shopping list?\n", true)]
    [InlineData("Should I set it for **7 AM**?", true)]
    [InlineData("Done. Anything else? 🙂", true)]
    [InlineData("\"Is it raining?\" Not yet: rain starts around 4 PM.", false)]
    [InlineData("It's 72°F and sunny.", false)]
    [InlineData("", false)]
    public void KnowsWhenTheReplyAsksBack(string reply, bool asks) =>
        Assert.Equal(asks, ReplyChunker.EndsWithQuestion(reply));
}
