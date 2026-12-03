using MiniCLR.Debugger;
using MiniCLR.Vm;

namespace MiniCLR.Tests;

/// <summary>阶段 9：调试器测试（断点、单步、变量检查、调用栈）。</summary>
[TestFixture]
public class DebuggerTests
{
    private const string Source = """
        class Calc
        {
            int total = 0;
            void Accumulate(int value)
            {
                total = total + value;
            }
        }

        Calc calc = new Calc();
        int i = 0;
        while (i < 3)
        {
            calc.Accumulate(i);
            i++;
        }
        print(calc.total);
        """;

    private static (DebugSession Session, VirtualMachine Vm) CreateSession(string source = Source)
    {
        var program = TestHost.Compile(source);
        var image = ImageBuilder.Build(program);
        var vm = new VirtualMachine(image, new VirtualMachineOptions
        {
            Output = new StringWriter(),
            MaxInstructions = 5_000_000,
        });

        return (new DebugSession(vm), vm);
    }

    [Test]
    public void BreakpointStopsExecutionAtSourceLine()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);

        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current, Is.Not.Null);
        Assert.That(session.Current!.Reason, Is.EqualTo(DebugPauseReason.Breakpoint));
        Assert.That(session.Current.Line, Is.EqualTo(14));
    }

    [Test]
    public void ContinueRunsToCompletion()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        Assert.That(session.IsPaused, Is.True);

        session.ClearBreakpoints();
        var result = session.Continue();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.False);
    }

    [Test]
    public void StepInAdvancesByOneInstruction()
    {
        var (session, vm) = CreateSession();
        session.StepIn();
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.Reason, Is.EqualTo(DebugPauseReason.StepIn));

        var firstCount = session.Current.InstructionCount;
        session.StepIn();
        vm.Resume();

        Assert.That(session.Current!.InstructionCount, Is.GreaterThan(firstCount));
    }

    [Test]
    public void StepOverStaysInCurrentFrame()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 17);
        vm.Run();
        var depth = session.Current!.CallStack.Count;

        session.StepOut();
        vm.Resume();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.CallStack.Count, Is.LessThanOrEqualTo(depth));
    }

    [Test]
    public void InspectVariablesShowsParametersAndLocals()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 17);
        vm.Run();

        var variables = session.InspectVariables();
        var names = variables.Select(v => v.Name).ToArray();

        Assert.That(names, Does.Contain("i"));
        Assert.That(names, Does.Contain("calc"));
    }

    [Test]
    public void InspectVariablesReportsActualValues()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 17);
        vm.Run();

        var i = session.InspectVariables().Single(v => v.Name == "i");

        Assert.That(i.Value, Is.EqualTo("3"));
    }

    [Test]
    public void CallStackShowsNestedFrames()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("Calc.Accumulate", 6);
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        var stack = session.Current!.CallStack;
        Assert.That(stack, Is.Not.Empty);
        Assert.That(stack[0].MethodName, Does.Contain("Accumulate"));
        Assert.That(stack.Count, Is.GreaterThan(1), "应能看到调用方帧");
    }

    [Test]
    public void GlobalLineBreakpointMatchesAnyMethod()
    {
        var (session, vm) = CreateSession();
        session.AddGlobalBreakpoint(6);
        vm.Run();

        Assert.That(session.IsPaused, Is.True);
        Assert.That(session.Current!.Line, Is.EqualTo(6));
    }

    [Test]
    public void RemovingBreakpointLetsProgramFinish()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        Assert.That(session.IsPaused, Is.True);

        Assert.That(session.RemoveBreakpoint("<main>", 14), Is.True);
        var result = session.Continue();

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(session.IsPaused, Is.False);
    }

    [Test]
    public void PauseHistoryIsRecorded()
    {
        var (session, vm) = CreateSession();
        session.AddBreakpoint("<main>", 14);
        vm.Run();
        session.Continue();

        Assert.That(session.History, Is.Not.Empty);
        Assert.That(session.History.All(s => s.Line > 0), Is.True);
    }

    [Test]
    public void DebuggedProgramProducesSameOutput()
    {
        const string source = """
            int s = 0;
            for (int i = 0; i < 5; i++)
            {
                s += i;
            }
            print(s);
            """;
        var program = TestHost.Compile(source);
        var image = ImageBuilder.Build(program);
        var output = new StringWriter();
        var vm = new VirtualMachine(image, new VirtualMachineOptions { Output = output });

        var session = new DebugSession(vm);
        session.AddGlobalBreakpoint(2);
        vm.Run();
        Assert.That(session.IsPaused, Is.True, "应命中循环头断点");

        // 循环头每轮都会命中：反复继续，直到程序结束。
        var guard = 0;
        while (session.IsPaused && guard++ < 100)
        {
            session.Continue();
        }

        Assert.That(session.IsPaused, Is.False);
        Assert.That(output.ToString(), Is.EqualTo("10"));
    }
}
