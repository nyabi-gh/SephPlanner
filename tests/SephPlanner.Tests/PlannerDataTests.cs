using SephPlanner.Core.Runtime;

namespace SephPlanner.Tests;

public sealed class PlannerDataTests
{
    [Fact]
    public void MacOSUsesTheSameFolderAsTheGamesMono()
    {
        Assert.Equal(Path.Combine("/Users/a", ".local", "share"),
            PlannerData.DataRoot(true, null, "/Users/a", "/Users/a/Library/Application Support"));
        Assert.Equal("/x/data", PlannerData.DataRoot(true, "/x/data", "/Users/a", "/Users/a/Library/Application Support"));
    }

    [Fact]
    public void OtherSystemsKeepLocalApplicationData()
    {
        Assert.Equal(@"C:\Users\a\AppData\Local", PlannerData.DataRoot(false, "/x/data", @"C:\Users\a", @"C:\Users\a\AppData\Local"));
    }
}
