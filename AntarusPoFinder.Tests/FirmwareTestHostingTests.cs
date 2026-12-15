using AntarusPoFinder.App;
using AntarusPoFinder.Core.Services;
using Xunit;

namespace AntarusPoFinder.Tests;

public class FirmwareTestHostingTests
{
    [Theory]
    [InlineData("", "new/PO/doc.pdf")]
    [InlineData("company", "company/new/PO/doc.pdf")]
    [InlineData("company/team/", "company/team/new/PO/doc.pdf")]
    public void TestObjectsStayUnderSeparatePrefix(string prefix, string expected)
    {
        var source = new S3Settings("https://example.com", "bucket", "region", prefix, "key", "secret", "https://example.com", true);
        var test = FirmwareTestHosting.ForProfile(source, true);
        Assert.Equal(expected, test.KeyFor("PO/doc.pdf"));
        Assert.False(S3Client.SandboxWriteAllowed(test, expected, true));
        Assert.False(S3Client.SandboxWriteAllowed(test, "company/PO/doc.pdf", true));
        Assert.False(S3Client.SandboxWriteAllowed(source, source.KeyFor("PO/doc.pdf"), true));
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "finder-test-root");
        var path = System.IO.Path.Combine(root, "PO", "doc.pdf");
        var baseUrl = test.WebUrl.TrimEnd('/') + "/" + test.KeyFor("").TrimEnd('/');
        Assert.Equal(S3Client.PublicUrl(test, expected), LabelLinkBuilder.BuildUrl(baseUrl, root, path, test.Translit));
        Assert.Equal(prefix, source.Prefix);
        Assert.Equal(source, FirmwareTestHosting.ForProfile(source, false));
    }
}
