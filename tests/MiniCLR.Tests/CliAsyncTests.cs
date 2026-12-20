using CliProgram = MiniCLR.Cli.Program;

namespace MiniCLR.Tests;

[TestFixture]
[NonParallelizable]
public sealed class CliAsyncTests
{
    [Test]
    public async Task RunReadsStandardInputInRequestOrderAndReturnsNullAtEnd()
    {
        using var input = new StringReader("first\r\nsecond\n");
        using var output = new StringWriter();
        var exitCode = await RunAsync("""
            Task<string> first = Task.ReadLine();
            Task<string> second = Task.ReadLine();
            print(await first, "|", await second, "|", await Task.ReadLine() == null);
            """, input, output);

        Assert.That(exitCode, Is.Zero);
        Assert.That(output.ToString(), Is.EqualTo("first|second|true"));
    }

    [Test]
    public async Task CanceledReadLeavesPendingConsoleInputForTheNextRequest()
    {
        using var input = new BlockingInput();
        using var output = new SignalingOutput();
        var execution = RunAsync("""
            CancellationToken token = CancellationToken.Create();
            Task<string> abandoned = Task.ReadLine(token);
            token.Cancel();
            try { await abandoned; } catch (exception e) { print("canceled|"); }
            print(await Task.ReadLine());
            """, input, output);

        try
        {
            await output.FirstWrite.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            input.Line.TrySetResult("saved");
        }

        Assert.That(await execution, Is.Zero);
        Assert.That(output.ToString(), Is.EqualTo("canceled|saved"));
        Assert.That(input.Reads, Is.EqualTo(1));
    }

    private static async Task<int> RunAsync(string source, TextReader input, TextWriter output)
    {
        var path = Path.GetTempFileName();
        var previousInput = Console.In;
        var previousOutput = Console.Out;
        try
        {
            File.WriteAllText(path, source);
            Console.SetIn(input);
            Console.SetOut(output);
            return await Task.Run(() => CliProgram.Main(["run", path])).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Console.SetIn(previousInput);
            Console.SetOut(previousOutput);
            File.Delete(path);
        }
    }

    private sealed class BlockingInput : TextReader
    {
        public TaskCompletionSource<string> Line { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }

        public override string? ReadLine()
        {
            Reads++;
            return Line.Task.GetAwaiter().GetResult();
        }
    }

    private sealed class SignalingOutput : StringWriter
    {
        private readonly TaskCompletionSource _firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task FirstWrite => _firstWrite.Task;

        public override void Write(string? value)
        {
            base.Write(value);
            _firstWrite.TrySetResult();
        }
    }
}
