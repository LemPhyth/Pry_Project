using Pry.Core.Narrative;
using Xunit;

namespace Pry.Core.Tests;

public sealed class DataDirectoryPathContractTests
{
    [Fact]
    public void Filesystem_paths_do_not_inherit_the_narrative_identifier_length_limit()
    {
        var path = "C:/隔离目录/" + new string('x', NarrativeBounds.MaxIdentifierLength) + "/data";
        var observation = new DataDirectoryObservation(path, false, false, false, 0);
        var gate = new DataDirectoryWriteGate();
        var grant = gate.TryAcquire(new(WriteLeaseCredentialKind.ExclusiveWriteLock, "host", 0), observation);
        Assert.True(grant.Accepted);
        Assert.Equal(NarrativeContractReason.None, gate.CheckConditionalWriteAllowed(grant.Lease!));
        Assert.Equal(NarrativeContractReason.WriteLockHeldByOther,
            gate.FenceAndReacquire("other", observation with { ExclusiveWriteLockHeldByAnotherProcess = true }).Reason);

        // This is a path-specific correction, not a larger allowance for message IDs.
        Assert.Throws<NarrativeContractException>(() =>
            new InputRef(1, new string('i', NarrativeBounds.MaxIdentifierLength + 1), "room").Validate());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Missing_path_still_fails_closed(string path)
    {
        var error = Assert.Throws<NarrativeContractException>(() =>
            new DataDirectoryObservation(path, false, false, false, 0).Validate());
        Assert.Equal(NarrativeContractReason.WriteLockStateUnknown, error.Reason);
    }
}
