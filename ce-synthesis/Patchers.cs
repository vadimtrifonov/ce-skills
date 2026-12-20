using System.Security.Cryptography;
using System.Text;
using LibGit2Sharp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Synthesis.Bethesda.CLI.Services.Common;
using Synthesis.Bethesda.Execution;
using Synthesis.Bethesda.Execution.Settings;
using Synthesis.Bethesda.Execution.Settings.V2;

static class Patchers
{
    public static void Edit(string directory, string profile, string[] command)
    {
        var path = Path.GetFullPath(Path.Combine(directory, "PipelineSettings.json"));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, $"ce-synthesis-{key}");
        try { mutex.WaitOne(); }
        catch (AbandonedMutexException)
        {
            // We own the lock now. Atomic replacement left the old or new file intact.
        }

        try { EditLocked(path, profile, command); }
        finally { mutex.ReleaseMutex(); }
    }

    static void EditLocked(string path, string profile, string[] command)
    {
        var original = JObject.Parse(File.ReadAllText(path));
        var serializer = JsonSerializer.Create(Constants.JsonSettings);
        var pipeline = original.ToObject<PipelineSettings>(serializer)!;
        if (!JToken.DeepEquals(original, JObject.FromObject(pipeline, serializer)))
            throw new NotSupportedException("Synthesis 0.37.1 would rewrite unrelated pipeline settings.");

        var groups = new ProfileRetriever().GetProfile(pipeline.Profiles, path, profile).Groups;
        var result = command switch
        {
            ["add", var url, var project, var name] when name != "--into" =>
                Add(groups, url, project, name, join: false),
            ["add", var url, var project, "--into", var name] =>
                Add(groups, url, project, name, join: true),
            ["remove", var nickname] => Remove(groups, Find(groups, nickname)),
            ["update", var nickname] => Update(Find(groups, nickname)),
            _ => throw new ArgumentException("Expected add <repo> <project> [--into] <group>, remove <nickname> or update <nickname>.")
        };

        var edited = JObject.FromObject(pipeline, serializer);
        if (!JToken.DeepEquals(original, edited))
        {
            var temp = $"{path}.{Path.GetRandomFileName()}";
            try
            {
                File.WriteAllText(temp, edited.ToString(Formatting.Indented));
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        Console.WriteLine(result);
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    static GithubPatcherSettings Find(List<PatcherGroupSettings> groups, string nickname) =>
        groups.SelectMany(g => g.Patchers).OfType<GithubPatcherSettings>()
            .SingleOrDefault(p => Same(p.Nickname, nickname))
        ?? throw new ArgumentException($"Git patcher not found: {nickname}");

    static string Add(List<PatcherGroupSettings> groups, string url, string project, string name, bool join)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Path.GetExtension(name).ToLowerInvariant() is ".esp" or ".esm" or ".esl")
            throw new ArgumentException("Use a group name without a path or plugin extension.");
        var group = groups.SingleOrDefault(g => Same(g.Name, name));
        if (join && group == null) throw new ArgumentException($"Group not found: {name}");
        if (!join && group != null) throw new ArgumentException($"Group already exists: {name}");

        if (!Uri.TryCreate(url, UriKind.Absolute, out var repo) || repo.Scheme != "https")
            throw new ArgumentException("Expected an HTTPS Git repository URL.");
        project = project.Replace('/', '\\');
        if (Path.IsPathRooted(project) || project.Split('\\').Contains("..") ||
            !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a repository-relative .csproj path.");

        var nickname = Path.GetFileName(repo.AbsolutePath.TrimEnd('/'));
        if (nickname.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) nickname = nickname[..^4];
        if (groups.SelectMany(g => g.Patchers).Any(p => Same(p.Nickname, nickname)))
            throw new ArgumentException($"Patcher already exists: {nickname}");

        if (group == null)
        {
            group = new PatcherGroupSettings { Name = name, On = true, Expanded = true };
            groups.Add(group);
        }
        var patcher = new GithubPatcherSettings
        {
            On = true, ID = Path.GetRandomFileName(), Nickname = nickname,
            RemoteRepoPath = url, SelectedProjectSubpath = project
        };
        Update(patcher);
        group.Patchers.Add(patcher);
        return $"Configured {nickname} in {group.Name}.";
    }

    static string Remove(List<PatcherGroupSettings> groups, GithubPatcherSettings patcher)
    {
        var group = groups.Single(g => g.Patchers.Contains(patcher));
        group.Patchers.Remove(patcher);
        if (group.Patchers.Count == 0) groups.Remove(group);
        return $"Removed {patcher.Nickname} from {group.Name}.";
    }

    static string Update(GithubPatcherSettings patcher)
    {
        if (patcher.PatcherVersioning != PatcherVersioningEnum.Branch)
            throw new NotSupportedException("Update requires a patcher in Branch mode.");

        var refs = Repository.ListRemoteReferences(patcher.RemoteRepoPath)
            .ToDictionary(r => r.CanonicalName, r => r.TargetIdentifier);
        const string prefix = "refs/heads/";
        var head = patcher.FollowDefaultBranch ? refs["HEAD"] : prefix + patcher.TargetBranch;
        if (!head.StartsWith(prefix, StringComparison.Ordinal) || !refs.TryGetValue(head, out var revision))
            throw new ArgumentException($"Branch not found: {head} in {patcher.RemoteRepoPath}");

        var before = patcher.TargetCommit;
        patcher.TargetBranch = head[prefix.Length..];
        patcher.TargetCommit = revision;
        var change = before == revision ? "current" : $"{before} -> {revision}";
        return $"{patcher.Nickname} ({patcher.TargetBranch}): {change}";
    }
}
