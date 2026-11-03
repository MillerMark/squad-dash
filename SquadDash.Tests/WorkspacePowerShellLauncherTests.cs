namespace SquadDash.Tests;

[TestFixture]
internal sealed class WorkspacePowerShellLauncherTests
{
    [Test]
    public void CreateStartInfo_UsesInteractivePowerShell7InRequestedWorkspace()
    {
        const string workspace = @"D:\Drive\Source\Example Workspace";

        var startInfo = WorkspacePowerShellLauncher.CreateStartInfo(workspace);

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.FileName, Is.EqualTo("pwsh.exe"));
            Assert.That(startInfo.Arguments, Is.EqualTo("-NoExit"));
            Assert.That(startInfo.WorkingDirectory, Is.EqualTo(workspace));
            Assert.That(startInfo.UseShellExecute, Is.True);
        });
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void CreateStartInfo_RejectsMissingWorkspace(string? workspace)
    {
        Assert.That(
            () => WorkspacePowerShellLauncher.CreateStartInfo(workspace!),
            Throws.InstanceOf<ArgumentException>());
    }
}
