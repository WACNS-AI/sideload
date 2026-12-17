namespace IPAHub.IntegrationTests.Infrastructure;

/// <summary>Locates files of the repository checkout (the directory that holds IPAHub.slnx) from the test output.</summary>
public static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    public static string File(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (System.IO.File.Exists(Path.Combine(dir.FullName, "IPAHub.slnx"))) return dir.FullName;
        throw new InvalidOperationException("IPAHub.slnx not found above " + AppContext.BaseDirectory);
    }
}
