#:package Synthesis.Bethesda.CLI@0.37.1
#:property TargetFramework=net11.0-windows
#:property RuntimeIdentifier=win-x64
#:property PublishAot=false
#:property UseAppHost=false
#:property NoWarn=CS0436;CA2266
#:include Patchers.cs

using System.Diagnostics;
using System.IO.Abstractions;
using Autofac;
using Synthesis.Bethesda.CLI.RunPipeline;
using Synthesis.Bethesda.Execution.Commands;
using Synthesis.Bethesda.Execution.Modules;
using Synthesis.Bethesda.Execution.Profile.Services;
using Synthesis.Bethesda.Execution.Running.Runner;
using Synthesis.Bethesda.Execution.Settings;
using Synthesis.Bethesda.Execution.Utility;

if (args is ["--patch", var directory, var name, var data, var plugins])
{
    // MO2 does not relay the child exit code. Publish Output only on success.
    var work = Environment.CurrentDirectory;
    using var log = new StreamWriter(Path.Combine(work, "run.log")) { AutoFlush = true };
    Console.SetOut(log);
    Console.SetError(log);
    try
    {
        var pending = Path.Combine(work, "Pending");
        await RunPipeline(directory, name, data, plugins, pending);
        Directory.Move(pending, Path.Combine(work, "Output"));
        return 0;
    }
    catch (Exception e)
    {
        log.WriteLine(e);
        return 1;
    }
}

if (args is not [var synthesis, var pipeline, .. var command] ||
    command is not (["add" or "remove" or "update", ..] or ["run", _, _, _]))
{
    Console.Error.WriteLine("Usage: ce-synthesis <Synthesis folder> <Synthesis profile> <add|remove|update|run> ...");
    return 2;
}

try
{
    if (Process.GetProcessesByName("Synthesis").Length != 0)
        throw new InvalidOperationException("Close Synthesis first.");
    if (command is not ["run", var root, var profile, var gameData])
    {
        Patchers.Edit(synthesis, pipeline, command);
        return 0;
    }
    if (Process.GetProcessesByName("ModOrganizer").Length != 0)
        throw new InvalidOperationException("Close MO2 before starting a run.");

    root = Path.GetFullPath(root);
    gameData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameData));
    synthesis = Path.TrimEndingDirectorySeparator(Path.GetFullPath(synthesis));
    var listings = Path.Combine(root, "profiles", profile, "plugins.txt");
    if (!File.Exists(listings)) throw new FileNotFoundException(listings);
    if (!Directory.Exists(gameData)) throw new DirectoryNotFoundException(gameData);

    await RunPipeline(synthesis, pipeline, gameData, listings, output: null);

    var job = Directory.CreateTempSubdirectory("ce-synthesis-").FullName;
    var dll = typeof(Program).Assembly.Location;
    var arguments = $"\"{dll}\" --patch \"{synthesis}\" \"{pipeline}\" \"{gameData}\" \"{listings}\"";
    var start = new ProcessStartInfo(Path.Combine(root, "ModOrganizer.exe"))
    {
        WorkingDirectory = root,
        ArgumentList = { "-p", profile, "run", "-c", job, "-a", arguments, Environment.ProcessPath! }
    };
    using var mo2 = Process.Start(start)!;
    await mo2.WaitForExitAsync();
    if (mo2.ExitCode != 0 || !Directory.Exists(Path.Combine(job, "Output")))
        throw new InvalidOperationException($"No confirmed result. Check {job} and MO2's launch log.");
    Console.WriteLine(job);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static async Task RunPipeline(string directory, string profile, string data, string plugins, string? output)
{
    Directory.SetCurrentDirectory(directory);
    var command = new RunPatcherPipelineCommand
    {
        PipelineSettingsPath = Path.Combine(directory, "PipelineSettings.json"),
        ProfileIdentifier = profile,
        DataFolderPath = data,
        LoadOrderFilePath = plugins,
        ExtraDataFolder = Path.Combine(directory, "Data"),
        OutputDirectory = output ?? "",
        TargetRuntime = "win-x64",
        BlockBuildingWithinMo2 = true
    };
    var builder = new ContainerBuilder();
    builder.RegisterModule(new RunPipelineModule(new FileSystem(), command));
    using var container = builder.Build();
    if (container.Resolve<IMo2EnvironmentDetector>().IsRunningInsideMo2() != (output != null))
        throw new InvalidOperationException("Prepare outside MO2 and patch inside its virtual filesystem.");

    var settings = container.Resolve<ProfileProvider>().Profile.Value;
    if (settings.FormIdPersistence != PersistenceMode.None)
        throw new NotSupportedException("Persistent FormIDs require an allocation file.");

    // PrepForRun includes disabled patchers unless we filter the in-memory profile.
    foreach (var group in settings.Groups)
        group.Patchers.RemoveAll(p => !p.On);
    settings.Groups.RemoveAll(g => !g.On || g.Patchers.Count == 0);
    if (settings.Groups.Count == 0) throw new InvalidOperationException("No enabled Synthesis patchers.");
    foreach (var group in settings.Groups)
        if (group.Patchers.Any(p => p is not GithubPatcherSettings))
            throw new NotSupportedException($"Only Git patchers are supported in {group.Name}.");

    foreach (var task in container.Resolve<IStartupTask[]>()) task.Start();
    using var scope = container.BeginLifetimeScope(LifetimeScopes.ProfileNickname);
    var cancel = CancellationToken.None;
    if (output is null)
    {
        await scope.Resolve<PrepForRun>().Prep(cancel);
        return;
    }

    // The CLI's combined run repeats dotnet restore under USVFS.
    using var run = scope.BeginLifetimeScope(LifetimeScopes.RunNickname);
    var groups = scope.Resolve<IGetGroupRunners>().Get(cancel);
    if (!settings.IgnoreMissingMods)
    {
        var missing = scope.Resolve<IProfileLoadOrderProvider>().Get()
            .Where(entry => entry.Enabled)
            .Select(entry => entry.ModKey)
            .Except(groups.Select(group => group.ModKey))
            .Where(key => !File.Exists(Path.Combine(data, key.ToString())))
            .ToArray();
        if (missing.Length > 0)
            throw new FileNotFoundException($"Enabled plugins missing from {data}: {string.Join(", ", missing)}");
    }

    var parameters = new RunParameters(
        settings.TargetLanguage, settings.Localize, settings.UseUtf8ForEmbeddedStrings,
        settings.HeaderVersionOverride, settings.FormIDRangeMode, settings.FormIdPersistence,
        PersistencePath: null, settings.ExportAsMasterFiles, settings.MasterStyleFallbackEnabled,
        settings.MasterStyle, settings.SplitIfMaxMastersExceeded, UpdateLoadOrderAfterRun: false);
    await run.Resolve<IExecuteRun>().Run(groups, cancel, output, parameters);
    foreach (var group in groups)
        if (!File.Exists(Path.Combine(output, group.ModKey.ToString())))
            throw new InvalidOperationException($"Missing output: {group.ModKey}");
}
