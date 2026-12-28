using RePlate.Core.Plates;
using Xunit;

namespace RePlate.Core.Tests;

public class ReviewLogTests
{
    private readonly ReviewLog log = new();
    private readonly Guid plate = Guid.NewGuid();
    private readonly Guid other = Guid.NewGuid();

    [Fact]
    public void ASavedPartIsDoneAndTheRestoreGoesOn()
    {
        log.Begin(plate, "portrait", "old");
        Assert.True(log.Continues(plate));
        Assert.Equal((plate, "portrait"), Assert.Single(log.Waiting));
        Assert.True(log.IsWaiting(plate, "portrait"));
        Assert.False(log.Changed(plate, "portrait", "old"));
        Assert.True(log.Changed(plate, "portrait", "new, touched up by hand"));

        Assert.True(log.Settle(plate, "portrait", "new, touched up by hand"));

        Assert.Empty(log.Waiting);
        Assert.False(log.IsWaiting(plate, "portrait"));
        Assert.True(log.Continues(plate));
        Assert.True(log.IsDone(plate, "portrait", "new, touched up by hand"));
        Assert.False(log.IsDone(plate, "design", "new, touched up by hand"));
    }

    [Fact]
    public void ACancelledPartIsForgotten()
    {
        log.Begin(plate, "portrait", "old");

        Assert.False(log.Settle(plate, "portrait", "old"));

        Assert.False(log.Continues(plate));
        // Something else saved later on isn't mistaken for this one having been saved.
        Assert.False(log.Settle(plate, "portrait", "another plate"));
        Assert.False(log.IsDone(plate, "portrait", "another plate"));
    }

    [Fact]
    public void ASavedPartNoLongerCountsOnceThePlateChangesAgain()
    {
        log.Begin(plate, "portrait", "old");
        log.Settle(plate, "portrait", "saved");
        Assert.False(log.IsDone(plate, "portrait", "changed since"));

        log.DropOutdated("design", "changed since");
        Assert.True(log.Continues(plate));
        log.DropOutdated("portrait", "changed since");
        Assert.False(log.Continues(plate));
    }

    [Fact]
    public void SavingTheLastPartFinishesTheRestore()
    {
        log.Begin(plate, "portrait", "old");
        log.Settle(plate, "portrait", "saved");
        log.Begin(plate, "design", "old", last: true);

        Assert.False(log.Settle(plate, "design", "old"));
        Assert.True(log.Continues(plate));

        log.Begin(plate, "design", "old", last: true);
        Assert.True(log.Settle(plate, "design", "saved"));
        Assert.False(log.Continues(plate));
    }

    [Fact]
    public void AnUnsettledPartIsntDroppedAsOutdated()
    {
        log.Begin(plate, "portrait", "old");
        log.DropOutdated("portrait", "anything");
        Assert.True(log.Continues(plate));
        Assert.False(log.Continues(other));
    }
}
