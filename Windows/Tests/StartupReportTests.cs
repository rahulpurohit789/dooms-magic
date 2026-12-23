namespace DoomsMagic;

public class StartupReportTests
{
    [Fact]
    public void StagesPrintInOrderWithTheTimeEachTook()
    {
        var report = new StartupReport();
        report.Mark("Main entered", 412.4);
        report.Mark("mark drawn", 1630);
        report.Mark("bar built", 1210.6);
        report.Mark("bar built", 9000);
        report.Note("speech: first decode, 1 s of silence", 2345.5);
        report.Note("speech: no capture device here");
        Assert.Equal(1210.6, report.At("bar built"));
        Assert.Null(report.At("idle"));
        Assert.Equal(
            "Main entered                            412 ms  +    412\n" +
            "bar built                              1211 ms  +    798\n" +
            "mark drawn                             1630 ms  +    419\n" +
            "speech: first decode, 1 s of silence     2346 ms\n" +
            "speech: no capture device here\n", report.Format());
    }
}
