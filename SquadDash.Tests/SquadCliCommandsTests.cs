using System;
using System.Linq;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadCliCommandsTests {
    [TestCase(CliRuntimeType.NodeScript)]
    [TestCase(CliRuntimeType.NativeExecutable)]
    public void Casting_UsesSelectedExecutableAndArgumentTokens(CliRuntimeType type) {
        var candidate = CreateCandidate(type, @"C:\selected\cli.exe", @"C:\selected\cli-entry.js");
        var arguments = SquadCliCommands.BuildCastingArguments(new(SquadCastingAction.Add,
            "Bob Smith", "Backend Engineer", Confirmed: true));
        var start = SquadCliCommands.BuildCommandStartInfo(candidate, @"D:\workspace", arguments);
        Assert.Multiple(() => {
            Assert.That(start.FileName, Is.EqualTo(candidate.ExecutablePath));
            Assert.That(start.Arguments, Is.Empty);
            Assert.That(start.ArgumentList.Skip(type == CliRuntimeType.NodeScript ? 1 : 0), Is.EqualTo(arguments));
            Assert.That(start.Environment.ContainsKey("SQUAD_TEAM_ROOT"), Is.False);
            Assert.That(start.ArgumentList, Does.Not.Contain("--force").And.Not.Contain("--dry-run"));
        });
    }

    [TestCase(SquadCastingAction.Restore)]
    [TestCase(SquadCastingAction.Deactivate)]
    [TestCase(SquadCastingAction.Retire)]
    public void CastingBuilderCannotConstructUnsupportedLifecycle(SquadCastingAction action) =>
        Assert.Throws<ArgumentException>(() =>
            SquadCliCommands.BuildCastingArguments(new(action, "Alice", Confirmed: true)));

    [TestCase("cast")]
    [TestCase("roster")]
    [NonParallelizable]
    public void CastingCommandsRemoveInheritedTeamRoot(string command) {
        var original = Environment.GetEnvironmentVariable("SQUAD_TEAM_ROOT");
        try {
            Environment.SetEnvironmentVariable("SQUAD_TEAM_ROOT", @"C:\unrelated-team");
            var candidate = CreateCandidate(CliRuntimeType.NpmShim, @"C:\selected\squad.cmd");
            var start = SquadCliCommands.BuildCommandStartInfo(candidate, @"D:\workspace", command);
            Assert.That(start.Environment.ContainsKey("SQUAD_TEAM_ROOT"), Is.False);
            Assert.That(start.ArgumentList[3], Does.Contain("selected").And.Contain(command));
        } finally {
            Environment.SetEnvironmentVariable("SQUAD_TEAM_ROOT", original);
        }
    }

    [Test]
    public void InstallLocalCli_HasCmdExeFileName() {
        Assert.That(SquadCliCommands.InstallLocalCli.FileName, Is.EqualTo("cmd.exe"));
    }

    [Test]
    public void InstallLocalCli_ArgumentsContainNpmInstall() {
        Assert.That(SquadCliCommands.InstallLocalCli.Arguments, Does.Contain("npm install"));
    }

    [Test]
    public void InstallLocalCli_HasNonEmptyDisplayName() {
        Assert.That(SquadCliCommands.InstallLocalCli.DisplayName, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void InstallLocalCliWithNode_BindsExactExecutableAndQuotedScriptWithoutShell() {
        var command = SquadCliCommands.InstallLocalCliWithNode(
            @"C:\Node Tools\node.exe", @"D:\npm & tools\node_modules\npm\bin\npm-cli.js");

        Assert.Multiple(() => {
            Assert.That(command.FileName, Is.EqualTo(@"C:\Node Tools\node.exe"));
            Assert.That(command.Arguments, Is.EqualTo(
                "\"D:\\npm & tools\\node_modules\\npm\\bin\\npm-cli.js\" install --save-dev --save-exact --registry=https://registry.npmjs.org --@bradygaster:registry=https://registry.npmjs.org @bradygaster/squad-cli@2.0.0"));
            Assert.That(command.DisplayName, Is.EqualTo(SquadCliCommands.InstallLocalCli.DisplayName));
        });
    }

    [Test]
    public void Init_HasNodeFileName() {
        Assert.That(SquadCliCommands.Init.FileName, Is.EqualTo("node"));
    }

    [Test]
    public void Init_ArgumentsUseLocalCliEntryAndInit() {
        Assert.That(
            SquadCliCommands.Init.Arguments,
            Does.Contain(SquadCliCommands.LocalCliEntryPath)
                .And.Contain("init")
                .And.Not.Contain("npx"));
    }

    [Test]
    public void Init_HasNonEmptyDisplayName() {
        Assert.That(SquadCliCommands.Init.DisplayName, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void Doctor_UsesExistingNodeRuntime() {
        Assert.That(SquadCliCommands.Doctor.FileName, Is.EqualTo("node"));
    }

    [Test]
    public void Doctor_DoesNotImplicitlyAcquireCli() {
        Assert.That(SquadCliCommands.Doctor.Arguments,
            Does.Contain(SquadCliCommands.LocalCliEntryPath).And.Contain("doctor").And.Not.Contain("npx"));
    }

    [Test]
    public void Acquisition_UsesSourceEvidencedNpmPinAndBlocksUnevidencedWinget() {
        Assert.Multiple(() => {
            Assert.That(SquadCliCommands.InstallLocalCli.Arguments,
                Is.EqualTo("/d /c npm install --save-dev --save-exact --registry=https://registry.npmjs.org --@bradygaster:registry=https://registry.npmjs.org @bradygaster/squad-cli@2.0.0"));
            Assert.That(SquadAcquisitionPolicy.NativeBlocker,
                Does.Contain("no bradygaster.Squad version has qualified native acquisition evidence").And.Contain("WinGet will not be invoked"));
            Assert.That(SquadCliCommands.LegacyWingetPackageId, Is.EqualTo("BradyGaster.SquadCLI"));
        });
    }

    [TestCase(false, false, "2.0.0")]
    [TestCase(true, false, null)]
    [TestCase(true, true, null)]
    public void NewGlobalAcquisition_IsPinnedAndNeverReplacesExistingInstall(
        bool present, bool usable, string? expected) {
        var candidate = CreateCandidate(CliRuntimeType.NpmShim, @"C:\npm\squad.cmd") with {
            IsPresent = present, IsAvailable = usable, Version = "2.0.0-preview.1",
            UpdateInstruction = new CliUpdateInstruction("npm install -g @bradygaster/squad-cli@2.0.0-preview.2",
                true, null, "2.0.0-preview.2")
        };
        Assert.That(SquadCliCommands.GetNewGlobalInstallVersion(candidate), Is.EqualTo(expected));
        Assert.That(SquadCliCommands.GetNewGlobalInstallVersion(null), Is.Null);
    }

    [Test]
    public void Doctor_HasNonEmptyDisplayName() {
        Assert.That(SquadCliCommands.Doctor.DisplayName, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void AllCommands_HaveDistinctArguments() {
        var arguments = new[] {
            SquadCliCommands.InstallLocalCli.Arguments,
            SquadCliCommands.Init.Arguments,
            SquadCliCommands.Doctor.Arguments
        };

        Assert.That(arguments, Is.Unique);
    }

    [Test]
    public void BuildCommandStartInfo_NpmShim_UsesCmdExeAndCanonicalEscapedInvocation() {
        var candidate = CreateCandidate(
            CliRuntimeType.NpmShim,
            executablePath: @"C:\tools\squad shim.cmd");
        var commandArguments = new[] { "watch", "with spaces", "double\"quote", "a&b|c^d", string.Empty };

        var startInfo = SquadCliCommands.BuildCommandStartInfo(candidate, @"C:\workspace", commandArguments);
        var expectedInvocation = string.Join(
            " ",
            new[] { candidate.ExecutablePath }.Concat(commandArguments).Select(CliCmdEscaping.CmdQuoteToken));

        Assert.Multiple(() => {
            Assert.That(startInfo.FileName, Is.EqualTo("cmd.exe"));
            Assert.That(startInfo.WorkingDirectory, Is.EqualTo(@"C:\workspace"));
            Assert.That(startInfo.ArgumentList, Is.EqualTo(new[] { "/d", "/s", "/c", expectedInvocation }));
        });
    }

    [Test]
    public void BuildCommandStartInfo_NodeScript_UsesArgumentListWithEntryScriptFirst() {
        var candidate = CreateCandidate(
            CliRuntimeType.NodeScript,
            executablePath: @"C:\node\node.exe",
            entryScriptPath: @"D:\workspace\node_modules\@bradygaster\squad-cli\dist\cli-entry.js");

        var startInfo = SquadCliCommands.BuildCommandStartInfo(
            candidate,
            @"D:\workspace",
            "watch",
            "--health");

        Assert.Multiple(() => {
            Assert.That(startInfo.FileName, Is.EqualTo(candidate.ExecutablePath));
            Assert.That(startInfo.WorkingDirectory, Is.EqualTo(@"D:\workspace"));
            Assert.That(startInfo.ArgumentList, Is.EqualTo(new[] { candidate.EntryScriptPath!, "watch", "--health" }));
        });
    }

    [Test]
    public void BuildCommandStartInfo_NativeExecutable_UsesArgumentListTokens() {
        var candidate = CreateCandidate(
            CliRuntimeType.NativeExecutable,
            executablePath: @"C:\tools\squad.exe");

        var startInfo = SquadCliCommands.BuildCommandStartInfo(
            candidate,
            @"D:\workspace",
            "doctor",
            "--json");

        Assert.Multiple(() => {
            Assert.That(startInfo.FileName, Is.EqualTo(candidate.ExecutablePath));
            Assert.That(startInfo.WorkingDirectory, Is.EqualTo(@"D:\workspace"));
            Assert.That(startInfo.ArgumentList, Is.EqualTo(new[] { "doctor", "--json" }));
        });
    }

    [Test]
    [TestCase("simple")]
    [TestCase("with spaces")]
    [TestCase("double\"quote")]
    [TestCase("a&b|c^d")]
    [TestCase("")]
    public void BuildCommandStartInfo_NpmShim_CmdEscapingMatchesCanonicalHelper(string token) {
        var candidate = CreateCandidate(
            CliRuntimeType.NpmShim,
            executablePath: @"C:\tools\squad.cmd");

        var startInfo = SquadCliCommands.BuildCommandStartInfo(
            candidate,
            @"C:\workspace",
            "watch",
            token);

        var expectedInvocation = string.Join(
            " ",
            new[] { candidate.ExecutablePath, "watch", token }.Select(CliCmdEscaping.CmdQuoteToken));

        Assert.That(startInfo.ArgumentList[3], Is.EqualTo(expectedInvocation));
    }

    private static ResolvedCliCandidate CreateCandidate(
        CliRuntimeType runtimeType,
        string executablePath,
        string? entryScriptPath = null) {
        return new ResolvedCliCandidate(
            SelectionMode: CliSelectionMode.Auto,
            DetectedSource: CliInstallSource.Unknown,
            RuntimeType: runtimeType,
            ExecutablePath: executablePath,
            EntryScriptPath: entryScriptPath,
            Version: null,
            IsAvailable: true,
            AgentCmdSupport: CliCapabilityStatus.Unknown,
            ProbeError: null,
            UpdateInstruction: new CliUpdateInstruction(null, false, null, null));
    }
}
