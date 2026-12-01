using ModbusToolBox.Cli;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Tests;

public class CliTests
{
    private static async Task<(int Exit, string Output)> Run(params string[] args)
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(args, output);
        return (exit, output.ToString());
    }

    [Fact]
    public async Task Read_registers_over_tcp()
    {
        await using var slave = new TestSlave(FramingMode.Tcp);
        var (exit, output) = await Run("read", "--tcp", $"127.0.0.1:{slave.Port}", "-a", "2", "-c", "3");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("OK", output);
        Assert.Matches(@"\s2\s+0014\s+20", output);
        Assert.Matches(@"\s4\s+0028\s+40", output);
    }

    [Fact]
    public async Task Read_float_word_swapped_over_rtu_over_tcp()
    {
        await using var slave = new TestSlave(FramingMode.Rtu, unit: 7);
        RegisterConverter.FromSingle(123.456f, WordOrder.WordSwap).CopyTo(slave.Holding, 10);
        var (exit, output) = await Run("read", "--tcp", $"127.0.0.1:{slave.Port}", "--framing", "rtu", "-u", "7", "-a", "10", "-f", "f32", "-w", "cdab");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("123.456001", output);
    }

    [Fact]
    public async Task Write_then_read_back_over_ascii()
    {
        await using var slave = new TestSlave(FramingMode.Ascii);
        var target = $"127.0.0.1:{slave.Port}";
        var (exit, output) = await Run("write", "--tcp", target, "--framing", "ascii", "-a", "0x10", "1000", "0x7FFF");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("Write confirmed", output);
        Assert.Equal(1000, slave.Holding[16]);
        Assert.Equal(0x7FFF, slave.Holding[17]);
    }

    [Fact]
    public async Task Write_coils()
    {
        await using var slave = new TestSlave(FramingMode.Tcp);
        var (exit, _) = await Run("write", "--tcp", $"127.0.0.1:{slave.Port}", "-t", "coil", "-a", "4", "on", "0", "1");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal([true, false, true], slave.Coils[4..7]);
    }

    [Fact]
    public async Task Exception_gives_exit_code_1()
    {
        await using var slave = new TestSlave(FramingMode.Tcp);
        var (exit, output) = await Run("read", "--tcp", $"127.0.0.1:{slave.Port}", "-a", "99", "-c", "2");
        Assert.Equal(ExitCodes.ExceptionResponse, exit);
        Assert.Contains("IllegalDataAddress", output);
    }

    [Fact]
    public async Task Timeout_gives_exit_code_2()
    {
        await using var slave = new TestSlave(FramingMode.Tcp) { Silent = true };
        var (exit, output) = await Run("read", "--tcp", $"127.0.0.1:{slave.Port}", "--timeout", "100", "--retries", "1");
        Assert.Equal(ExitCodes.NoValidReply, exit);
        Assert.Contains("Timeout (attempt 2)", output);
    }

    [Fact]
    public async Task Trace_shows_frames()
    {
        await using var slave = new TestSlave(FramingMode.Tcp);
        var (_, output) = await Run("read", "--tcp", $"127.0.0.1:{slave.Port}", "--trace");
        Assert.Contains("TX", output);
        Assert.Contains("00 01 00 00 00 06 01 03 00 00 00 01", output);
        Assert.Contains("RX", output);
    }

    [Fact]
    public async Task Polling_repeats()
    {
        await using var slave = new TestSlave(FramingMode.Tcp);
        var (exit, output) = await Run("read", "--tcp", $"127.0.0.1:{slave.Port}", "--poll", "10", "--times", "3");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal(3, slave.Requests);
        Assert.Equal(3, output.Split('\n').Count(l => l.StartsWith("OK")));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("read", "--tcp", "a", "--serial", "COM1")]
    [InlineData("read", "--tcp", "host:99999")]
    [InlineData("read", "--tcp", "host", "-a", "70000")]
    public async Task Usage_errors_give_exit_code_3(params string[] args)
    {
        var (exit, output) = await Run(args);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("error:", output);
    }

    [Theory]
    [InlineData("plc", "plc", 502)]
    [InlineData("10.0.0.5:1502", "10.0.0.5", 1502)]
    [InlineData("[::1]:5020", "::1", 5020)]
    [InlineData("::1", "::1", 502)]
    public void Host_port_parsing(string text, string host, int port) =>
        Assert.Equal((host, port), ConnectionOptions.ParseHostPort(text));
}
