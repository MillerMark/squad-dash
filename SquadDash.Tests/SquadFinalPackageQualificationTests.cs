using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SquadDash.Tests;

[TestFixture, NonParallelizable]
[Explicit("Requires the final Release package via SQUADCOMPAT_011_PACKAGE; never builds or installs it.")]
internal sealed class SquadFinalPackageQualificationTests {
    private static string Package => Environment.GetEnvironmentVariable("SQUADCOMPAT_011_PACKAGE")
        ?? throw new InvalidOperationException("SQUADCOMPAT_011_PACKAGE is required.");

    [Test]
    public async Task FinalReleasePackage_ContainsExactDefaultAndUnchangedPatchedSdk() {
        var result = await Inspect(Package);
        Assert.That(result.ExitCode, Is.Zero, result.Output);
        using var report = JsonDocument.Parse(result.Output);
        Assert.Multiple(() => {
            Assert.That(report.RootElement.GetProperty("qualified").GetBoolean(), Is.True);
            Assert.That(report.RootElement.GetProperty("configuration").GetString(), Is.EqualTo("Release"));
            Assert.That(report.RootElement.GetProperty("acquisitionVersion").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(report.RootElement.GetProperty("embeddedSdkVersion").GetString(), Is.EqualTo("0.9.5-insider.1"));
        });
    }

    [TestCase("debug-assembly", "Release application assembly")]
    [TestCase("sdk-version", "embedded SDK must remain")]
    [TestCase("missing-patch", "unexpected patch set")]
    [TestCase("modified-patch", "Package mismatch: patch")]
    public async Task PackageMismatch_BlocksFinalQualification(string mismatch, string diagnostic) {
        using var fixture = new TestWorkspace();
        var assembly = Path.Combine("publish", "app", "SquadDash.App.dll");
        var files = new[] {
            assembly, @"publish\sdk\package.json", @"publish\sdk\package-lock.json",
            @"publish\sdk\node_modules\@bradygaster\squad-sdk\package.json",
            @"publish\sdk\patches\@bradygaster+squad-sdk+0.9.5-insider.1.patch",
            @"publish\sdk\patches\@github+copilot-sdk+0.1.32.patch"
        };
        foreach (var file in files) {
            var destination = fixture.GetPath(file);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(Package, file), destination);
        }
        switch (mismatch) {
            case "debug-assembly":
                File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "SquadDash.App.dll"),
                    fixture.GetPath(assembly), overwrite: true);
                break;
            case "sdk-version":
                var manifestPath = fixture.GetPath(@"publish\sdk\package.json");
                var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
                manifest["dependencies"]!["@bradygaster/squad-sdk"] = "2.0.0";
                File.WriteAllText(manifestPath, manifest.ToJsonString());
                break;
            case "missing-patch":
                File.Delete(fixture.GetPath(files[^1]));
                break;
            case "modified-patch":
                File.AppendAllText(fixture.GetPath(files[^1]), "\nUnqualified patch change\n");
                break;
        }
        var result = await Inspect(fixture.RootPath);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output, Does.Contain(diagnostic));
    }

    private static async Task<(int ExitCode, string Output)> Inspect(string package) {
        var start = new ProcessStartInfo("pwsh") {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File",
            Path.Combine(SquadComposedRuntimeContractTests.RepositoryRoot, "tools", "Test-SquadDefaultPackage.ps1"),
            "-PackageDirectory", package })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        } catch (TimeoutException) {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await output + await error);
    }
}
