using Microsoft.Extensions.Logging;

namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// The target policy an app that embeds the engine gives as a function (HelmsmanEngineOptions.DeniedProcesses): read at every
/// check, rebuilt only when the lists change, and kept as it was when the function fails. Over a mocked window wrapper: no
/// real window is read.
/// </summary>
public class LiveTargetPolicyTests
{
    private readonly Mock<INativeWindowWrapper> _windows = new();
    private readonly RecordingLogger<LiveTargetPolicy> _logger = new();

    private LiveTargetPolicy Policy(Func<TargetPolicySettings> settings) => new(settings, _windows.Object, _logger);

    private static TargetPolicySettings Denying(params string[] names) => new(names, null, "Glimt settings");

    [Fact]
    public void AChangedList_AppliesAtTheNextCheck()
    {
        // Arrange - the user adds an app to the app's deny list while the engine runs
        var current = Denying("KeePass");
        var policy = Policy(() => current);

        // Act & Assert
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue();
        policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse();

        current = Denying("KeePass", "notepad.exe");
        var refused = policy.Evaluate(["notepad"]);
        refused.Allowed.Should().BeFalse();
        refused.Reason.Should().Be("'notepad' is on the deny list (Glimt settings)");
        policy.Settings.DeniedProcesses.Should().Equal("KeePass", "notepad.exe");

        current = new TargetPolicySettings([], ["notepad"], "Glimt settings");
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue();
        policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse("the allow list names notepad only");
        policy.DeniesAnything().Should().BeTrue();
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public void AnUnchangedList_KeepsTheSamePolicy()
    {
        // Arrange - a function that builds a new list at every call, with the same names
        var calls = 0;
        var policy = Policy(() =>
        {
            calls++;
            return Denying("KeePass", "Bitwarden");
        });
        var first = policy.Settings;

        // Act
        for (var i = 0; i < 5; i++)
        {
            policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse();
        }

        // Assert - read at every check, rebuilt never: the settings in force are still the first ones read
        calls.Should().Be(6);
        policy.Settings.Should().BeSameAs(first);
    }

    [Fact]
    public void AProviderThatThrows_KeepsTheLastPolicy()
    {
        // Arrange
        Exception? failure = null;
        var policy = Policy(() => failure == null ? Denying("KeePass", "notepad") : throw failure);
        policy.Evaluate(["notepad"]).Allowed.Should().BeFalse();

        // Act - the app's settings cannot be read for a while, then can again
        failure = new IOException("settings.json is locked");
        var whileFailing = policy.Evaluate(["notepad"]);
        policy.Evaluate(["notepad"]);
        policy.Settings.DeniedProcesses.Should().Equal("KeePass", "notepad");
        failure = null;
        policy.Evaluate(["notepad"]).Allowed.Should().BeFalse();
        failure = new IOException("locked again");
        policy.Evaluate(["notepad"]);

        // Assert - the last lists stay in force, and one warning per failure, not per check
        whileFailing.Allowed.Should().BeFalse();
        _logger.Entries.Should().HaveCount(2).And.AllSatisfy(entry => entry.Level.Should().Be(LogLevel.Warning));
        _logger.Entries[0].Message.Should().Contain("settings.json is locked").And.Contain("the last deny and allow lists read");
        _logger.Entries[1].Message.Should().Contain("locked again");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AProviderThatThrowsAtFirst_UsesTheDefaultList(bool returnsNull)
    {
        // Fails closed to the server's default list (password managers, security prompts), not to no list
        var policy = Policy(() => returnsNull ? null! : throw new InvalidOperationException("not loaded yet"));

        var verdict = policy.Evaluate(["KeePass"]);

        verdict.Allowed.Should().BeFalse();
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue();
        policy.Settings.Should().BeSameAs(TargetPolicySettings.Default);
        verdict.Reason.Should().Contain("default deny list");
        _logger.Entries.Should().ContainSingle().Which.Message.Should().Contain("the default deny list");
    }

    [Fact]
    public void AProviderThatThrowsAtFirst_UsesTheFallback_WithItsAllowList()
    {
        // The deny list cannot be read yet, but the allow list is known: it must hold, or the agent could act on any app
        var fallback = new TargetPolicySettings(TargetPolicySettings.DefaultDeniedProcesses, ["notepad", "KeePass"], "default");
        Exception? failure = new InvalidOperationException("not loaded yet");
        var policy = new LiveTargetPolicy(
            () => failure == null ? new TargetPolicySettings(["notepad"], ["notepad", "KeePass"], "Glimt settings") : throw failure,
            _windows.Object, _logger, fallback);

        // Before the first read: the fallback's lists
        policy.Evaluate(["cmd"]).Allowed.Should().BeFalse("cmd is not on the fallback's allow list");
        policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse("the fallback's deny list is the default one");
        policy.Evaluate(["notepad"]).Allowed.Should().BeTrue();
        policy.Settings.Should().BeSameAs(fallback);

        // A read, then a failure: the last lists read, allow list included
        failure = null;
        policy.Evaluate(["notepad"]).Allowed.Should().BeFalse();
        failure = new InvalidOperationException("gone again");
        policy.Evaluate(["cmd"]).Allowed.Should().BeFalse();
        policy.Evaluate(["KeePass"]).Allowed.Should().BeTrue();
        _logger.Entries.Should().HaveCount(2);
        _logger.Entries[0].Message.Should().Contain("the fallback deny and allow lists");
        FluentActions.Invoking(() => new LiveTargetPolicy(() => fallback, _windows.Object, null, fallback with { DeniedProcesses = null! }))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void SettingsWithANullList_AreReadAsAFailure()
    {
        // Settings built by hand with a null deny list cannot be checked: as unreadable as a function that throws
        var policy = Policy(() => new TargetPolicySettings(null!, null, "Glimt settings"));

        policy.Evaluate(["KeePass"]).Allowed.Should().BeFalse();
        policy.Settings.Should().BeSameAs(TargetPolicySettings.Default);
        _logger.Entries.Should().ContainSingle();
    }

    [Fact]
    public void ChecksFromSeveralThreads_SeeOneListOrTheOther()
    {
        // Arrange - one thread switches the list while others check
        var lists = new[] { Denying("KeePass"), Denying("notepad") };
        var index = 0;
        var policy = Policy(() => lists[Volatile.Read(ref index) % 2]);

        // Act
        var verdicts = new System.Collections.Concurrent.ConcurrentBag<bool>();
        Parallel.For(0, 2000, i =>
        {
            if (i % 50 == 0)
            {
                Interlocked.Increment(ref index);
            }

            verdicts.Add(policy.Evaluate(["KeePass"]).Allowed);
        });

        // Assert - no check failed, and both lists were in force at some point
        verdicts.Should().HaveCount(2000).And.Contain(true).And.Contain(false);
        _logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public void EvaluateWindow_UsesTheListInForce()
    {
        // A list without the defaults drops the security prompt rule, so no window is read; the default list reads it
        var current = Denying();
        var policy = Policy(() => current);

        policy.EvaluateWindow(0x100).Allowed.Should().BeTrue();
        _windows.Invocations.Should().BeEmpty();

        current = new TargetPolicySettings(TargetPolicySettings.DefaultDeniedProcesses, null, "Glimt settings");
        policy.EvaluateWindow(0x100).Allowed.Should().BeTrue("the mocked window is no security prompt");
        _windows.Invocations.Should().NotBeEmpty();
    }
}
