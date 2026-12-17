using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Helmsman.Infrastructure;
using Helmsman.Tools;

namespace Helmsman.Tests.Unit.Architecture;

/// <summary>
/// The public signatures of Helmsman.Engine 4.4.0 that observe 'changes' and run_steps' observe grew beside: each must still
/// exist exactly as 4.4.0 declared it, so code built against 4.4.0 keeps binding to it. A new parameter goes in an overload
/// or an init property, never in one of these.
/// </summary>
public class ObserveBinaryCompatibilityTests
{
    private const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

    private static string Signature(MethodBase method) =>
        $"{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})";

    [Fact]
    public void ActionObservationResultAsync_Keeps440sOverload()
    {
        var overloads = typeof(ActionObservation).GetMethods(Public).Where(m => m.Name == nameof(ActionObservation.ResultAsync))
            .Select(Signature);

        overloads.Should().Contain(
            "ResultAsync(T, Boolean, Int64, Boolean, ObserveMode, Func`3, IDesktopStateService, IWindowService, CancellationToken)");
    }

    [Fact]
    public void StepRunnerRunAsync_Keeps440sOverload()
    {
        var method = typeof(StepRunner).GetMethod(nameof(StepRunner.RunAsync), Public,
        [
            typeof(nint), typeof(IReadOnlyList<CheckedStep>), typeof(IStepDispatcher), typeof(TimeSpan), typeof(TimeSpan),
            typeof(IProgress<OperationProgress>), typeof(CancellationToken)
        ]);

        method.Should().NotBeNull();
        method!.ReturnType.Should().Be<Task<StepRunOutcome>>();
    }

    [Fact]
    public void StepSequenceToolsConstructor_Keeps440sSignature_WithItsOptionalLayout()
    {
        var constructor = typeof(StepSequenceTools).GetConstructor(
        [
            typeof(IInputSession), typeof(IWindowService), typeof(IElementRegistry), typeof(InputGuardOptions), typeof(ITakeoverMonitor),
            typeof(INativeKeyboardLayoutWrapper)
        ]);

        constructor.Should().NotBeNull();
        constructor!.GetParameters()[^1].HasDefaultValue.Should().BeTrue("4.4.0 callers may leave keyboardLayout out");
        constructor.GetCustomAttribute<ActivatorUtilitiesConstructorAttribute>().Should().BeNull("the server builds the tool with the newer one");
    }

    [Fact]
    public void StepSequenceToolsNewConstructor_TakesTheDesktopStateLast_AndIsTheOneTheServerUses()
    {
        var constructor = typeof(StepSequenceTools).GetConstructors().Single(c => c.GetParameters().Length == 7);

        constructor.GetParameters().Select(p => p.Name).Should().EndWith(["keyboardLayout", "desktopState"]);
        constructor.GetParameters()[^1].HasDefaultValue.Should().BeFalse("a call with six arguments, a literal null last, is 4.4.0's");
        constructor.GetParameters()[^2].HasDefaultValue.Should().BeTrue("a container without the layout queries can still create it");
        constructor.GetCustomAttribute<ActivatorUtilitiesConstructorAttribute>().Should().NotBeNull(
            "ToolJson creates the tool per call with ActivatorUtilities.CreateInstance, which takes the marked constructor");
    }

    [Fact]
    public void RunSteps_Keeps440sOverload()
    {
        var method = typeof(StepSequenceTools).GetMethod(nameof(StepSequenceTools.RunSteps), Public,
        [
            typeof(WindowSelector), typeof(RunStep[]), typeof(RequestContext<CallToolRequestParams>), typeof(int), typeof(int),
            typeof(IProgress<ProgressNotificationValue>), typeof(CancellationToken)
        ]);

        method.Should().NotBeNull();
        method!.ReturnType.Should().Be<Task<CallToolResult>>();
    }

    [Theory]
    [InlineData(ObserveMode.State)]
    [InlineData(ObserveMode.Changes)]
    public async Task The440Constructor_RefusesObserve_AsInvalidArguments(ObserveMode observe)
    {
        var tools = new StepSequenceTools(Mock.Of<IInputSession>(), Mock.Of<IWindowService>(), Mock.Of<IElementRegistry>(),
            InputGuardOptions.Default, Permissive.Takeover);

        var error = await FluentActions.Awaiting(() => tools.RunSteps(new WindowSelector { Handle = 0x1234 }, [], null!, observe: observe))
            .Should().ThrowAsync<ToolErrorException>();

        error.Which.ErrorCode.Should().Be(ToolErrorReporting.InvalidArgumentsErrorCode);
        error.Which.Message.Should().Contain("Nothing was done");
    }
}
