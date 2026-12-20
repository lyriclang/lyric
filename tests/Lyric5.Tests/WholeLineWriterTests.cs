namespace Lyric5.Tests;

/// <summary>A report is written in pieces and the status lines come from another thread: the one
/// must not land inside the other (a build's <c>Linking app</c> inside <c>error[LYR-PKG0002]</c>).</summary>
public class WholeLineWriterTests
{
    /// <summary>One thread writes the head of an error, another a whole status line, the first the
    /// rest — in that order, as the build raced them once.</summary>
    private static void Race(TextWriter target)
    {
        var headWritten = new ManualResetEventSlim();
        var statusWritten = new ManualResetEventSlim();
        var report = Task.Run(() =>
        {
            target.Write("error[LYR-PKG0002]");
            headWritten.Set();
            statusWritten.Wait();
            target.Write(": the source tree needs its hash");
            target.WriteLine();
        });
        headWritten.Wait();
        target.WriteLine("     Linking app (out/app)");
        statusWritten.Set();
        report.Wait();
        target.Flush();
    }

    [Fact]
    public void A_plain_writer_tears_the_report_which_is_what_the_control_shows()
    {
        var sink = new StringWriter();
        Race(TextWriter.Synchronized(sink));
        var torn = sink.ToString().Replace("\r\n", "\n");
        Assert.Contains("error[LYR-PKG0002]     Linking app", torn);
    }

    [Fact]
    public void The_whole_line_writer_keeps_each_report_line_in_one_piece()
    {
        var sink = new StringWriter();
        Race(new WholeLineWriter(sink));
        Assert.Equal("     Linking app (out/app)\nerror[LYR-PKG0002]: the source tree needs its hash\n", sink.ToString().Replace("\r\n", "\n"));
    }

    [Fact]
    public void A_flush_or_a_carriage_return_lets_a_line_drawn_over_through_and_the_end_the_rest()
    {
        var sink = new StringWriter();
        var whole = new WholeLineWriter(sink);
        whole.Write("   Compiling app");
        Assert.Equal("", sink.ToString());
        whole.Flush();
        Assert.Equal("   Compiling app", sink.ToString());
        whole.Write("\r  fetching x 1.0 MB");
        Assert.Equal("   Compiling app\r  fetching x 1.0 MB", sink.ToString());
        whole.Write("tail without newline");
        Assert.DoesNotContain("tail", sink.ToString());
        whole.FlushAll();
        Assert.EndsWith("tail without newline", sink.ToString());
    }
}
