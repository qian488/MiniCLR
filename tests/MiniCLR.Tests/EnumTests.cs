using MiniCLR.Core;
using MiniCLR.Core.Diagnostics;

namespace MiniCLR.Tests;

[TestFixture]
public sealed class EnumTests
{
    [Test]
    public void EnumMembersHaveExplicitAndSuccessiveIntegerValues()
    {
        var output = TestHost.Run("""
            enum Mode { Off, On = 4, Fast, Mask = On | Fast, Negative = -3, Next }
            print(Mode.Off, ",", Mode.On, ",", Mode.Fast, ",", Mode.Mask, ",", Mode.Negative, ",", Mode.Next);
            """);
        Assert.That(output, Is.EqualTo("0,4,5,5,-3,-2"));
    }

    [Test]
    public void EnumValuesUseSingleSlotsInFieldsAndArrays()
    {
        var output = TestHost.Run("""
            enum Mode { Off, On, Fast }
            class State { Mode mode; int guard = 77; }
            State state = new State();
            state.mode = Mode.Fast;
            Mode[] modes = new Mode[2];
            modes[0] = state.mode;
            modes[1] = Mode.On;
            print(modes[0], ",", modes[1], ",", state.guard);
            """);
        Assert.That(output, Is.EqualTo("2,1,77"));
    }

    [Test]
    public void EnumSupportsConversionsComparisonAndSwitch()
    {
        var output = TestHost.Run("""
            enum Mode : int { Off, On, Fast }
            Mode mode = 0;
            print(mode == Mode.Off);
            mode = (Mode)2;
            print(mode > Mode.On);
            int number = (int)mode;
            switch (mode) {
                case Mode.Fast: print(number); break;
                default: print(0); break;
            }
            """);
        Assert.That(output, Is.EqualTo("truetrue2"));
    }

    [Test]
    public void QualifiedEnumMembersWorkAcrossNamespaces()
    {
        var output = TestHost.Run("""
            namespace Device {
                enum State { Idle, Running }
                class Reader { State Value() { return State.Running; } }
            }
            Device.State state = Device.State.Idle;
            Device.Reader reader = new Device.Reader();
            print(state, reader.Value());
            """);
        Assert.That(output, Is.EqualTo("01"));
    }

    [Test]
    public void EnumBitwiseOperatorsAndConstantZeroPreserveEnumType()
    {
        var output = TestHost.Run("""
            enum Access { None, Read = 1, Write = 2 }
            Access Empty(Access mask) { return mask; }
            Access mask = Access.Read | Access.Write;
            print(mask, mask & Access.Read, mask ^ Access.Write, ~Access.None, Empty(0) == 0);
            """);
        Assert.That(output, Is.EqualTo("311-1true"));
    }

    [TestCase("enum Mode { Off } Mode mode = 2;")]
    [TestCase("enum A { X } enum B { Y } A a = B.Y;")]
    [TestCase("enum Mode { X, X }")]
    [TestCase("enum Mode { X = 2147483647, Y }")]
    [TestCase("enum Mode { X = Missing }")]
    [TestCase("enum Mode { X } Mode x = new Mode();")]
    public void InvalidEnumOperationsAreDiagnosed(string source)
    {
        var result = Compiler.Compile(source);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), Is.True);
    }
}
