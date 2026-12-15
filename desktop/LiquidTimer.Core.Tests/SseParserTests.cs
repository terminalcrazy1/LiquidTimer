using LiquidTimer.Core;
using Xunit;

namespace LiquidTimer.Core.Tests;

public class SseParserTests
{
    [Fact]
    public void FeedLine_PutFrame_DispatchesOnBlankLine()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine("event: put"));
        Assert.Null(parser.FeedLine("data: {\"path\":\"/\",\"data\":null}"));
        var ev = parser.FeedLine("");
        Assert.NotNull(ev);
        Assert.Equal(SseEventKind.Put, ev!.Kind);
        Assert.Equal("{\"path\":\"/\",\"data\":null}", ev.Data);
        Assert.Null(parser.FeedLine(""));
    }

    [Fact]
    public void FeedLine_PatchAndKeepAlive_DispatchedCorrectly()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine("event: keep-alive"));
        Assert.Null(parser.FeedLine("data: null"));
        var keepAlive = parser.FeedLine("");
        Assert.NotNull(keepAlive);
        Assert.Equal(SseEventKind.KeepAlive, keepAlive!.Kind);

        Assert.Null(parser.FeedLine("event: patch"));
        Assert.Null(parser.FeedLine("data: {\"path\":\"/foo\"}"));
        var patch = parser.FeedLine("");
        Assert.NotNull(patch);
        Assert.Equal(SseEventKind.Patch, patch!.Kind);
        Assert.Equal("{\"path\":\"/foo\"}", patch.Data);
    }

    [Fact]
    public void FeedLine_KeepAliveWithoutData_DispatchesEmptyData()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine("event: keep-alive"));
        var ev = parser.FeedLine("");
        Assert.NotNull(ev);
        Assert.Equal(SseEventKind.KeepAlive, ev!.Kind);
        Assert.Equal(string.Empty, ev.Data);
    }

    [Fact]
    public void FeedLine_CRLF_StripsCarriageReturns()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine("event: put\r"));
        Assert.Null(parser.FeedLine("data: {\"a\":1}\r"));
        var ev = parser.FeedLine("\r");
        Assert.NotNull(ev);
        Assert.Equal(SseEventKind.Put, ev!.Kind);
        Assert.Equal("{\"a\":1}", ev.Data);
    }

    [Fact]
    public void FeedLine_MultiLineData_JoinsWithNewline()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine("event: put"));
        Assert.Null(parser.FeedLine("data: line-1"));
        Assert.Null(parser.FeedLine("data: line-2"));
        Assert.Null(parser.FeedLine("data: line-3"));
        var ev = parser.FeedLine("");
        Assert.NotNull(ev);
        Assert.Equal("line-1\nline-2\nline-3", ev!.Data);
    }

    [Fact]
    public void FeedLine_CommentsUnknownFieldsAndUnknownEvents_AreIgnored()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine(": comment"));
        Assert.Null(parser.FeedLine("retry: 5000"));
        Assert.Null(parser.FeedLine("event: bogus"));
        Assert.Null(parser.FeedLine("data: {\"x\":1}"));
        Assert.Null(parser.FeedLine("")); // unknown event ignored

        // Parser remains usable after ignored frame.
        Assert.Null(parser.FeedLine("event: put"));
        Assert.Null(parser.FeedLine("data: ok"));
        var ev = parser.FeedLine("");
        Assert.NotNull(ev);
        Assert.Equal(SseEventKind.Put, ev!.Kind);
        Assert.Equal("ok", ev.Data);
    }

    [Fact]
    public void FeedLine_DataWithoutSpaceAfterColon_AndFlush()
    {
        var parser = new SseParser();
        Assert.Null(parser.FeedLine("event: put"));
        Assert.Null(parser.FeedLine("data:{\"a\":1}"));
        var ev = parser.Flush();
        Assert.NotNull(ev);
        Assert.Equal(SseEventKind.Put, ev!.Kind);
        Assert.Equal("{\"a\":1}", ev.Data);

        // Blank line without event ignores stray data.
        Assert.Null(parser.FeedLine("data: orphan"));
        Assert.Null(parser.FeedLine(""));
    }
}
