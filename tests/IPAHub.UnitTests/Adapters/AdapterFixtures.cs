using System.Text.Json;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;

namespace IPAHub.UnitTests.Adapters;

internal static class AdapterFixtures
{
    public static string Text(string folder, string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", folder, name));

    public static JsonDocument Load(string folder, string name) => JsonDocument.Parse(Text(folder, name));

    public static JsonDocument Json(string json) => JsonDocument.Parse(json);

    public static ISourceAdapter[] All() => [new AltStoreAdapter(), new ESignAdapter(), new ScarletAdapter(), new GitHubReleasesAdapter(), new GitLabReleasesAdapter()];

    public static AdapterRegistry Registry() => new(All());

    public static AdapterContext GitHubContext => new()
    {
        BundleId = "org.example.sampleapp",
        Name = "Sample App",
        Developer = "Example Org",
        IconUrl = "https://example.org/icon.png",
    };
}
