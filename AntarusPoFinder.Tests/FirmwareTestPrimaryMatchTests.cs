using System;
using System.IO;
using AntarusPoFinder.Core.Domain;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareTestPrimaryMatchTests
{
    private static readonly FirmwareTestContentMatch.Scope Scope = new(13, 4, 1321, false, "", "", "", "");

    [Theory]
    [InlineData("second.psl", false)]
    [InlineData("common.lfs", true)]
    public void MultiplePossibleFilesNeverConfirmAStatus(string extra, bool inRoot)
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-primary-ambiguous-" + Guid.NewGuid().ToString("N"));
        var old = Path.Combine(root, "old"); var mirror = Path.Combine(root, "new");
        Directory.CreateDirectory(Path.Combine(old, "Прошивка")); Directory.CreateDirectory(Path.Combine(mirror, "Прошивка"));
        try
        {
            File.WriteAllText(Path.Combine(old, "Прошивка", "a.psl"), "same");
            File.WriteAllText(Path.Combine(mirror, "Прошивка", "a.psl"), "same");
            File.WriteAllText(Path.Combine(inRoot ? mirror : Path.Combine(mirror, "Прошивка"), extra), "other");
            var row = new FwVersionRecord { Id = 1, SubtypeId = 13, ControllerId = 4, HwVersion = 1321, Filename = "a.psl", Status = FwStatus.Disabled };
            var found = new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "a.psl", new[] { new FirmwareTestContentMatch.Candidate(row, old, false) });
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, found.Kind);
            Assert.Null(found.Record);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SamePrimaryWithChangedChangelogAndExternalHmiIsNotAFullMatch()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-primary-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "old"); var mirror = Path.Combine(root, "new");
        Directory.CreateDirectory(Path.Combine(source, "Прошивка"));
        Directory.CreateDirectory(Path.Combine(mirror, "Прошивка"));
        try
        {
            File.WriteAllText(Path.Combine(source, "Прошивка", "old.psl"), "same firmware");
            File.WriteAllText(Path.Combine(mirror, "Прошивка", "new.psl"), "same firmware");
            File.WriteAllText(Path.Combine(source, "CHANGELOG.md"), "old log");
            File.WriteAllText(Path.Combine(mirror, "CHANGELOG.md"), "new log");
            var old = new FwVersionRecord { Id = 101, SubtypeId = 13, ControllerId = 4, HwVersion = 1321,
                Filename = "old.psl", Status = FwStatus.Disabled, HmiPath = Path.Combine(root, "external-hmi") };
            var candidates = new[] { new FirmwareTestContentMatch.Candidate(old, source, true) };
            var session = new FirmwareTestContentMatch.Session();
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, session.Find(Scope, mirror, candidates).Kind);
            var partial = session.FindPrimary(Scope, mirror, "new.psl", candidates);
            Assert.Equal(FirmwareTestContentMatch.MatchKind.PrimaryOnly, partial.Kind);
            Assert.Equal(FwStatus.Disabled, partial.Record!.Status);
            Assert.Contains("комплект не подтверждён", partial.Reason);
            // Одинаковая папка или номер не подтверждают разные байты прошивки.
            File.WriteAllText(Path.Combine(source, "Прошивка", "old.psl"), "different firmware");
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown,
                new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "new.psl", candidates).Kind);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DuplicateOrUnreadablePossibleSourcesNeverConfirmIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "finder-primary-" + Guid.NewGuid().ToString("N"));
        var first = Path.Combine(root, "first"); var second = Path.Combine(root, "second"); var mirror = Path.Combine(root, "mirror");
        Directory.CreateDirectory(first); Directory.CreateDirectory(second); Directory.CreateDirectory(mirror);
        try
        {
            File.WriteAllText(Path.Combine(first, "a.psl"), "same"); File.WriteAllText(Path.Combine(second, "b.psl"), "same");
            File.WriteAllText(Path.Combine(mirror, "test.psl"), "same");
            var a = new FwVersionRecord { Id = 1, SubtypeId = 13, ControllerId = 4, HwVersion = 1321, Filename = "a.psl", Status = FwStatus.Disabled };
            var b = new FwVersionRecord { Id = 2, SubtypeId = 13, ControllerId = 4, HwVersion = 1321, Filename = "b.psl", Status = FwStatus.Active };
            var entries = new[] { new FirmwareTestContentMatch.Candidate(a, first, false), new FirmwareTestContentMatch.Candidate(b, second, false) };
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Ambiguous, new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "test.psl", entries).Kind);
            File.Delete(Path.Combine(second, "b.psl"));
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "test.psl", entries).Kind);
            Directory.CreateDirectory(Path.Combine(second, "b.psl"));
            Assert.Equal(FirmwareTestContentMatch.MatchKind.Unknown, new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "test.psl", entries).Kind);
            b.SubtypeId = 14; // Другая область не участвует в сопоставлении.
            Assert.Equal(FirmwareTestContentMatch.MatchKind.PrimaryOnly, new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "test.psl", entries).Kind);
            b.SubtypeId = 13; b.IsOpc = true; b.RequestNum = "123";
            Assert.Equal(FirmwareTestContentMatch.MatchKind.PrimaryOnly, new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "test.psl", entries).Kind);
            b.IsOpc = false; b.RequestNum = ""; b.Execution = "исполнение 2";
            Assert.Equal(FirmwareTestContentMatch.MatchKind.PrimaryOnly, new FirmwareTestContentMatch.Session().FindPrimary(Scope, mirror, "test.psl", entries).Kind);
        }
        finally { Directory.Delete(root, true); }
    }
}
