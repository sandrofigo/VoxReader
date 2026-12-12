using System.Text.Json;
using NuGet.Versioning;

[Entry(nameof(Test))]
partial class Build
{
    [Parameter("Configuration to build - Default is 'Debug' (local) or 'Release' (CI)")]
    Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;

    [Parameter("NuGet API Key")]
    string? NuGetApiKey;

    [Parameter]
    Solution Solution;

    AbsolutePath PublishDirectory => RootDirectory / "publish";

    Project VoxReaderProject => Solution.GetProject("VoxReader");

    Step Validate => _ => _
        .Executes(() =>
        {
            ChangelogRelease latestChangelogRelease = Changelog.Read().Releases
                .OrderByDescending(r => SemanticVersion.Parse(r.Version))
                .First();
            SemanticVersion latestChangelogReleaseVersion = SemanticVersion.Parse(latestChangelogRelease.Version);

            SemanticVersion versionInUnityPackageFile = GetVersionFromUnityPackageFile(VoxReaderProject.Directory / "package.json");

            Assert.True(latestChangelogReleaseVersion == versionInUnityPackageFile,
                $"The latest version '{latestChangelogReleaseVersion}' in the changelog file does not match the version '{versionInUnityPackageFile}' in the Unity package file!");

            if (GetVersionTagOnCurrentCommit() is { } versionTag)
            {
                Assert.True(latestChangelogReleaseVersion == versionTag,
                    $"Latest version '{latestChangelogReleaseVersion}' in the changelog file does not match the version tag '{versionTag}'!");

                Assert.True(versionInUnityPackageFile == versionTag,
                    $"The version '{versionInUnityPackageFile}' in the Unity package file does not match the latest version tag '{versionTag}'!");
            }

            // Verify that all files and directories have a Unity meta file (if the meta file is missing the file will be ignored when imported into Unity)
            AbsolutePath directory = VoxReaderProject.Directory;
            AssertThatUnityMetaFilesExist(directory, p =>
                p.ToString().StartsWith(directory / "bin")
                || p.ToString().StartsWith(directory / "obj")
            );
        });

    Step Clean => _ => _
        .DependsOn(Validate)
        .Executes(() =>
        {
            PublishDirectory.CreateOrCleanDirectory();
            DotNet.Clean(s => s.Solution(Solution));
        });

    Step Restore => _ => _
        .DependsOn(Clean)
        .Executes(() =>
        {
            DotNet.Restore(s => s.Solution(Solution));
        });

    Step Compile => _ => _
        .DependsOn(Restore)
        .Executes(() =>
        {
            var settings = new DotNetBuildSettings()
                .Solution(Solution)
                .Configuration(Configuration)
                .NoRestore();

            if (IsCIBuild)
                settings = settings.ContinuousIntegrationBuild();

            if (GetVersionTagOnCurrentCommit() is { } version)
            {
                settings = settings
                    .Version(version.ToString())
                    .AssemblyVersion($"{version.Major}.0.0.0") // See https://learn.microsoft.com/en-us/dotnet/standard/library-guidance/versioning
                    .InformationalVersion(version.ToString())
                    .FileVersion(version.ToString())
                    .Copyright($"Copyright {DateTime.UtcNow.Year} (c) Sandro Figo");
            }

            DotNet.Build(settings);
        });

    Step Test => _ => _
        .DependsOn(Compile)
        .Executes(() =>
        {
            DotNet.Test(s => s
                .Configuration(Configuration)
                .NoRestore()
                .NoBuild()
                .WithArguments(Solution, "--logger", "trx;logfilename=test-results.trx"));
        });

    Step Pack => _ => _
        .DependsOn(Test)
        .OnlyWhen(() => GetVersionTagOnCurrentCommit() is not null)
        .Executes(() =>
        {
            SemanticVersion version = GetVersionTagOnCurrentCommit()!;

            Log.Information("Version: {Version}", version);

            DotNet.Pack(s => s
                .Project(VoxReaderProject)
                .Configuration(Configuration)
                .Output(PublishDirectory)
                .Version(version.ToString())
                .NoRestore()
                .NoBuild());
        });

    Step PublishGitHubRelease => _ => _
        .DependsOn(PublishPackageToGithub, PublishPackageToNuGet)
        .Executes(() =>
        {
            SemanticVersion? version = GetVersionTagOnCurrentCommit();
            Assert.NotNull(version, "The current commit has no valid version tag!");

            ChangelogRelease? changelogRelease = Changelog.Read().Releases.FirstOrDefault(r => r.Version == version!.ToString());
            Assert.NotNull(changelogRelease, "Could not find a changelog release that matches the version tag!");

            var release = new GitHubRelease
                {
                    Tag = $"v{version}",
                    Name = $"v{version}",
                    Prerelease = version!.IsPrerelease,
                    Notes = changelogRelease!.Notes
                }
                .AddAssets(PublishDirectory.GlobFiles("*.nupkg"));

            GitHubReleases.CreateOrUpdate(release);

            Log.Information("Released {Url}", release.Url);
        });

    Step PublishPackageToGithub => _ => _
        .DependsOn(Pack)
        .Executes(() =>
        {
            foreach (AbsolutePath file in PublishDirectory.GlobFiles("*.nupkg"))
            {
                DotNet.NuGetPush(file, s => s
                    .Source($"https://nuget.pkg.github.com/{GitHubActions.RepositoryOwner}/index.json")
                    .ApiKey(GitHubActions.Token!)
                    .SkipDuplicate());
            }
        });

    Step PublishPackageToNuGet => _ => _
        .DependsOn(Pack)
        .Requires(() => NuGetApiKey)
        .Executes(() =>
        {
            foreach (AbsolutePath file in PublishDirectory.GlobFiles("*.nupkg"))
            {
                DotNet.NuGetPush(file, s => s
                    .Source("https://api.nuget.org/v3/index.json")
                    .ApiKey(NuGetApiKey!)
                    .SkipDuplicate());
            }
        });

    /// <summary>
    /// Returns the highest semantic version tag (e.g. v1.2.3) on the current commit, or null if there is none.
    /// </summary>
    static SemanticVersion? GetVersionTagOnCurrentCommit()
    {
        return Git.GetCurrentTags()
            .Select(t => SemanticVersion.TryParse(t.TrimStart('v'), out SemanticVersion? v) ? v : null)
            .OfType<SemanticVersion>()
            .OrderByDescending(v => v)
            .FirstOrDefault();
    }

    static SemanticVersion GetVersionFromUnityPackageFile(AbsolutePath file)
    {
        using JsonDocument packageFile = JsonDocument.Parse(file.ReadAllText());
        return SemanticVersion.Parse(packageFile.RootElement.GetProperty("version").GetString()!);
    }

    /// <summary>
    /// Checks recursively if all files and folders have a Unity meta file.
    /// </summary>
    /// <param name="directory">The directory to check.</param>
    /// <param name="excludePredicate">All paths to check are passed to this function. Return TRUE to exclude the current path.</param>
    static void AssertThatUnityMetaFilesExist(AbsolutePath directory, Func<AbsolutePath, bool>? excludePredicate = null)
    {
        Log.Information("Checking if all necessary Unity .meta files exist...");

        var directories = directory.GlobDirectories("**").Where(d => d != directory);

        foreach (AbsolutePath d in directories)
        {
            if (excludePredicate != null && excludePredicate(d))
                continue;

            Assert.True((d.Parent! / (d.Name + ".meta")).FileExists, $"The directory '{d}' does not have a Unity meta file!");
        }

        var files = directory.GlobFiles("**/*").Where(f => !f.ToString().EndsWith(".meta"));

        foreach (AbsolutePath f in files)
        {
            if (excludePredicate != null && excludePredicate(f))
                continue;

            Assert.True((f.Parent! / (f.Name + ".meta")).FileExists, $"The file '{f}' does not have a Unity meta file!");
        }
    }
}
