using System;
using System.IO;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareSandboxIdentityTests
{
    [Fact]
    public void IdentityStableAcrossCopiesAndDistinctAcrossOpcOrExecution()
    {
        var root1 = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "finder-root-one", "ПО"));
        var root2 = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "finder-root-two", "ПО"));
        var path1 = Path.Combine(root1, "КНС", "SMH4", "1.0");
        var path2 = Path.Combine(root2, "КНС", "SMH4", "1.0");
        var first = FirmwareSandboxIdentity.SandboxId(root1, path1, false, "", "");
        Assert.Equal(first, FirmwareSandboxIdentity.SandboxId(root2, path2, false, "", ""));
        Assert.NotEqual(first, FirmwareSandboxIdentity.SandboxId(root1, path1, true, "", ""));
        Assert.NotEqual(first, FirmwareSandboxIdentity.SandboxId(root1, path1, false, "2 насоса", ""));
        Assert.Throws<ArgumentException>(() => FirmwareSandboxIdentity.SandboxId(root1, Path.Combine(root1, "..", "outside"), false, "", ""));
    }
}
