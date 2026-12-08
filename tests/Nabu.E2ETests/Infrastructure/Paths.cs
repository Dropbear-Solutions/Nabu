namespace Nabu.E2ETests.Infrastructure;

internal static class Paths
{
    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Nabu.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not find the repository root (Nabu.sln).");
    }

    /// <summary>The extension built for tests (npm run build:e2e): a fixed key and host access granted at install.</summary>
    public static string ExtensionBuild()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "extension", "dist", "e2e");
        if (!File.Exists(Path.Combine(path, "manifest.json")))
        {
            throw new InvalidOperationException($"The extension is not built. Run 'npm ci && npm run build:e2e' in src/extension first (looked in {path}).");
        }

        return path;
    }

    /// <summary>CAP-19: the Firefox build for tests (npm run build:e2e), with host access granted at install.</summary>
    public static string FirefoxExtensionBuild()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "extension", "dist", "e2e-firefox");
        if (!File.Exists(Path.Combine(path, "manifest.json")))
        {
            throw new InvalidOperationException($"The extension is not built. Run 'npm ci && npm run build:e2e' in src/extension first (looked in {path}).");
        }

        return path;
    }
}
