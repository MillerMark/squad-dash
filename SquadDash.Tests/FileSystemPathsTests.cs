namespace SquadDash.Tests;

[TestFixture]
internal sealed class FileSystemPathsTests {
    [TestCase(@"C:\", @"C:\")]
    [TestCase(@"\\?\C:\", @"C:\")]
    [TestCase(@"C:\state\child\..\", @"C:\state")]
    [TestCase(@"\\?\C:\state\", @"C:\state")]
    [TestCase(@"\\server\share\state\", @"\\server\share\state")]
    [TestCase(@"\\?\UNC\server\share\state\", @"\\server\share\state")]
    [TestCase(@"\\?\unc\server\share\state\", @"\\server\share\state")]
    [TestCase(@"\\?\UNC\server\share", @"\\server\share")]
    [TestCase(@"\\?\Volume{12345678-1234-1234-1234-123456789abc}\state\",
        @"\\?\Volume{12345678-1234-1234-1234-123456789abc}\state")]
    [TestCase(@"\\.\C:\state\", @"\\.\C:\state")]
    [TestCase(@"\\?\C:\state.\child\", @"\\?\C:\state.\child")]
    [TestCase(@"\\?\C:\state \child\", @"\\?\C:\state \child")]
    [TestCase(@"\\?\C:\state\..\child\", @"\\?\C:\state\..\child")]
    [TestCase(@"\\?\C:\state\.\child\", @"\\?\C:\state\.\child")]
    [TestCase(@"\\?\UNC\server\share\state.\child\", @"\\?\UNC\server\share\state.\child")]
    [TestCase(@"\\?\UNC\server\share\state \child\", @"\\?\UNC\server\share\state \child")]
    [TestCase(@"\\?\C:\NUL.txt\child\", @"\\?\C:\NUL.txt\child")]
    [TestCase(@"\\?\C:\COM1\child\", @"\\?\C:\COM1\child")]
    [TestCase(@"\\?\C:\LPT9.txt\child\", @"\\?\C:\LPT9.txt\child")]
    [TestCase(@"\\?\C:\state/child", @"\\?\C:\state/child")]
    public void Normalize_PreservesRootsAndNamespaces(string path, string expected) {
        var normalized = FileSystemPaths.Normalize(path);
        Assert.Multiple(() => {
            Assert.That(normalized, Is.EqualTo(expected));
            Assert.That(Path.IsPathFullyQualified(normalized), Is.True);
            Assert.That(FileSystemPaths.Normalize(normalized), Is.EqualTo(normalized));
        });
    }

    [Test]
    public void Normalize_ResolvesRelativePath() {
        Assert.That(FileSystemPaths.Normalize(@"state\child\..\"),
            Is.EqualTo(Path.GetFullPath("state")));
    }

    [TestCase(@"C:\state", @"\\?\C:\state")]
    [TestCase(@"\\server\share\state", @"\\?\UNC\server\share\state")]
    [TestCase(@"\\?\C:\state.", @"\\?\C:\state.")]
    [TestCase(@"\\?\UNC\server\share\state", @"\\?\UNC\server\share\state")]
    [TestCase(@"\\.\C:\state", @"\\.\C:\state")]
    public void ToExtendedPath_PreservesNamespace(string path, string expected) {
        Assert.That(FileSystemPaths.ToExtendedPath(path), Is.EqualTo(expected));
    }
}
