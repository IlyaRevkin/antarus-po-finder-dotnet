using System;
using System.IO;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareTestContentMatchTests
{
    [Fact]
    public void FullContentAndIdentityAreRequiredForStatus()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-content-match-" + Guid.NewGuid().ToString("N"));
        var a = Path.Combine(root, "a"); var b = Path.Combine(root, "b");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        try
        {
            File.WriteAllText(Path.Combine(a, "main.psl"), "correct");
            File.WriteAllText(Path.Combine(b, "main.psl"), "correct");
            var scope = new FirmwareTestContentMatch.Scope(1, 2, 3, false, "", "", "", "");
            var record = new FwVersionRecord { SubtypeId = 1, ControllerId = 2, HwVersion = 3, Status = FwStatus.Disabled };
            var candidate = new FirmwareTestContentMatch.Candidate(record, b, false);
            var match = FirmwareTestContentMatch.Find(scope, a, new[] { candidate });
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Verified, match.Kind);
            Assert.Equal(FwStatus.Disabled, match.Record!.Status);
            File.WriteAllText(Path.Combine(b, "extra.txt"), "different");
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, FirmwareTestContentMatch.Find(scope, a, new[] { candidate }).Kind);
            File.Delete(Path.Combine(b, "extra.txt"));
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Ambiguous, FirmwareTestContentMatch.Find(scope, a, new[] { candidate, candidate }).Kind);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, FirmwareTestContentMatch.Find(scope, a, new[] { candidate, candidate with { Folder = Path.Combine(root, "missing") } }).Kind);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, FirmwareTestContentMatch.Find(scope, a, new[] { candidate with { HasExternalAttachments = true } }).Kind);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, FirmwareTestContentMatch.Find(scope with { Execution = "other" }, a, new[] { candidate }).Kind);
        }
        finally { Directory.Delete(root, true); }
    }
}
