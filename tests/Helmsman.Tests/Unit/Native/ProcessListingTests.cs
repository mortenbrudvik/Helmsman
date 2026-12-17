namespace Helmsman.Tests.Unit.Native;

/// <summary>
/// The process-listing members of NativeProcessWrapper (roadmap M6.6): FindParent is pure; ListRunningProcesses and
/// ReadProcessDetails are read on this test process only, and only read.
/// </summary>
public class ProcessListingTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc);

    private static Func<int, DateTime?> StartTimes(Dictionary<int, DateTime> starts) =>
        pid => starts.TryGetValue(pid, out var t) ? t : null;

    [Fact]
    public void FindParent_IsTheParent_WhenItRunsAndStartedFirst()
    {
        var parents = new Dictionary<int, int> { [500] = 400, [400] = 300, [300] = 0 };
        var starts = new Dictionary<int, DateTime> { [300] = T0, [400] = T0.AddMinutes(1), [500] = T0.AddMinutes(2) };

        NativeProcessWrapper.FindParent(500, parents, StartTimes(starts)).Should().Be(400);
    }

    [Fact]
    public void FindParent_OfAParentThatStartedAfterTheChild_IsNull_BecauseItsPidWasReused()
    {
        var parents = new Dictionary<int, int> { [500] = 400, [400] = 0 };
        var starts = new Dictionary<int, DateTime> { [400] = T0.AddHours(1), [500] = T0 };

        NativeProcessWrapper.FindParent(500, parents, StartTimes(starts)).Should().BeNull();
    }

    [Fact]
    public void FindParent_OfAParentThatIsNotRunning_IsNull()
    {
        var parents = new Dictionary<int, int> { [500] = 400 };

        NativeProcessWrapper.FindParent(500, parents, _ => null).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public void FindParent_OfTheIdleProcessOrItself_IsNull(int parent)
    {
        var parents = new Dictionary<int, int> { [500] = parent, [0] = 0 };

        NativeProcessWrapper.FindParent(500, parents, _ => null).Should().BeNull();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void FindParent_WhenAStartTimeIsUnknown_IsNull_ThoughFindAncestorsTrustsTheParent(bool childKnown, bool parentKnown)
    {
        // Arrange - unknown start times cannot rule out a reused PID; the parent here did start after the child
        var parents = new Dictionary<int, int> { [500] = 400, [400] = 0 };
        var starts = new Dictionary<int, DateTime>();
        if (childKnown)
        {
            starts[500] = T0;
        }

        if (parentKnown)
        {
            starts[400] = T0.AddHours(1);
        }

        // Act & Assert - a parent is named only when both start times show it started first; the kill checks'
        // walk keeps trusting it
        NativeProcessWrapper.FindParent(500, parents, StartTimes(starts)).Should().BeNull();
        NativeProcessWrapper.FindAncestors(500, parents, StartTimes(starts)).Should().Equal(400);
    }

    [Fact]
    public void FindParent_ThatStartedAtTheSameTimeAsTheChild_IsTheParent()
    {
        var parents = new Dictionary<int, int> { [500] = 400, [400] = 0 };
        var starts = new Dictionary<int, DateTime> { [400] = T0, [500] = T0 };

        NativeProcessWrapper.FindParent(500, parents, StartTimes(starts)).Should().Be(400);
    }

    [Fact]
    public void FindParent_ReadsOnlyTheStartTimesOfTheProcessAndItsParent()
    {
        // Arrange - a long chain; the grandparents' start times are not needed for the parent
        var parents = new Dictionary<int, int> { [500] = 400, [400] = 300, [300] = 200, [200] = 0 };
        var read = new List<int>();

        // Act
        var parent = NativeProcessWrapper.FindParent(500, parents, pid =>
        {
            read.Add(pid);
            return T0;
        });

        // Assert
        parent.Should().Be(400);
        read.Should().BeEquivalentTo([500, 400]);
    }

    [Fact]
    public void ListRunningProcesses_ListsThisTestProcess_WithItsNameAndWorkingSet()
    {
        // Act - reads the system's process list only
        var processes = new NativeProcessWrapper().ListRunningProcesses();

        // Assert
        processes.Should().NotBeNull();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var me = processes!.Should().ContainSingle(p => p.ProcessId == Environment.ProcessId).Subject;
        me.Name.Should().Be(self.ProcessName);
        me.WorkingSetBytes.Should().BeGreaterThan(0);
        me.SessionId.Should().Be(self.SessionId);
    }

    [Fact]
    public void ReadProcessDetails_OfThisTestProcess_ReadsItsPathAndStartTime()
    {
        // Act
        var details = new NativeProcessWrapper().ReadProcessDetails(Environment.ProcessId);

        // Assert - the same start time as .NET reads, which has no sub-millisecond precision on every runtime
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        details.Should().NotBeNull();
        details!.ImagePath.Should().BeEquivalentTo(Environment.ProcessPath);
        details.StartTime.Should().NotBeNull();
        details.StartTime!.Value.Kind.Should().Be(DateTimeKind.Utc);
        details.StartTime.Value.Should().BeCloseTo(self.StartTime.ToUniversalTime(), TimeSpan.FromMilliseconds(1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue - 2)] // process IDs are multiples of 4, so this one is never a process's
    public void ReadProcessDetails_OfNoRunningProcess_IsNull(int processId)
    {
        new NativeProcessWrapper().ReadProcessDetails(processId).Should().BeNull();
    }

    [Fact]
    public void GetProcessList_OutsideAScope_TakesASnapshotEachTime()
    {
        // Arrange
        var (wrapper, snapshots) = Counting();

        // Act
        wrapper.GetProcessList();
        wrapper.GetProcessList();

        // Assert
        snapshots().Should().Be(2);
    }

    [Fact]
    public void GetProcessList_InAScope_TakesOneSnapshot_ThatEveryReadShares()
    {
        // Arrange
        var (wrapper, snapshots) = Counting();

        // Act
        using var scope = ProcessListScope.Begin();
        var first = wrapper.GetProcessList();
        var second = wrapper.GetProcessList();

        // Assert
        snapshots().Should().Be(1);
        second.Should().BeSameAs(first);
    }

    [Fact]
    public async Task GetProcessList_InAScope_IsShared_WithTheTasksAndThreadsItStarts()
    {
        // Arrange
        var (wrapper, snapshots) = Counting();
        using var scope = ProcessListScope.Begin();

        // Act - a part of a read on the thread pool, and one on a thread of its own (as the UI Automation walk runs)
        await Task.Run(() => wrapper.GetProcessList());
        var thread = new Thread(() => wrapper.GetProcessList());
        thread.Start();
        thread.Join();

        // Assert
        snapshots().Should().Be(1);
    }

    [Fact]
    public void GetProcessList_AfterTheScopeEnds_TakesANewSnapshot()
    {
        // Arrange
        var (wrapper, snapshots) = Counting();
        using (ProcessListScope.Begin())
        {
            wrapper.GetProcessList();
        }

        // Act
        wrapper.GetProcessList();

        // Assert
        snapshots().Should().Be(2);
    }

    [Fact]
    public void GetProcessList_OfTwoWrappers_InOneScope_TakesASnapshotForEach()
    {
        // Arrange
        var (one, oneSnapshots) = Counting();
        var (other, otherSnapshots) = Counting();

        // Act
        using var scope = ProcessListScope.Begin();
        one.GetProcessList();
        other.GetProcessList();

        // Assert
        oneSnapshots().Should().Be(1);
        otherSnapshots().Should().Be(1);
    }

    [Fact]
    public void GetProcessList_InAScope_DoesNotKeepAFailedSnapshot()
    {
        // Arrange - the first snapshot cannot be read, the second can
        var count = 0;
        var wrapper = new NativeProcessWrapper(snapshot: () => Interlocked.Increment(ref count) == 1
            ? null
            : new Dictionary<int, (int ParentProcessId, string ImageName)> { [500] = (400, "app.exe") });

        // Act
        using var scope = ProcessListScope.Begin();
        var failed = wrapper.GetProcessList();
        var next = wrapper.GetProcessList();
        var shared = wrapper.GetProcessList();

        // Assert - the next part of the read tries again, and the list it gets is then shared
        failed.Should().BeNull();
        next.Should().NotBeNull();
        shared.Should().BeSameAs(next);
        count.Should().Be(2);
    }

    [Fact]
    public void GetProcessList_InAScope_DoesNotKeepASnapshotThatThrew()
    {
        // Arrange - the first snapshot throws, the second reads
        var count = 0;
        var wrapper = new NativeProcessWrapper(snapshot: () => Interlocked.Increment(ref count) == 1
            ? throw new InvalidOperationException("snapshot failed")
            : new Dictionary<int, (int ParentProcessId, string ImageName)> { [500] = (400, "app.exe") });

        // Act
        using var scope = ProcessListScope.Begin();
        var failed = wrapper.Invoking(w => w.GetProcessList());
        failed.Should().Throw<InvalidOperationException>();
        var next = wrapper.GetProcessList();
        var shared = wrapper.GetProcessList();

        // Assert - the exception is not kept: the next part of the read tries again, and shares the list it gets
        next.Should().NotBeNull();
        shared.Should().BeSameAs(next);
        count.Should().Be(2);
    }

    /// <summary>A wrapper whose process list is a fixed list, and the number of snapshots it took.</summary>
    private static (NativeProcessWrapper Wrapper, Func<int> Snapshots) Counting()
    {
        var count = 0;
        var wrapper = new NativeProcessWrapper(snapshot: () =>
        {
            Interlocked.Increment(ref count);
            return new Dictionary<int, (int ParentProcessId, string ImageName)> { [500] = (400, "app.exe") };
        });
        return (wrapper, () => Volatile.Read(ref count));
    }
}
