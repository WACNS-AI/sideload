using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Runs the public site's real scripts under Node with the harness in Web/js/site-harness.js (a small in-memory DOM and
/// jQuery subset) and returns what the scenario observed. Node is on every CI runner; locally the tests skip without it,
/// but on CI (CI=true) a missing Node fails them instead of hiding them.
/// </summary>
internal static class SiteScripts
{
    private static readonly Lazy<bool> NodeFound = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("node", "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (p is null) return false;
            if (!p.WaitForExit(15_000)) { p.Kill(); return false; }
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    });

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool Available => NodeFound.Value;

    public static bool Required => string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPAHub.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("IPAHub.slnx not found above " + AppContext.BaseDirectory);
    }

    public static JsonNode Run(string scenario, object? input = null)
    {
        var root = RepoRoot();
        var harness = Path.Combine(root, "tests", "IPAHub.UnitTests", "Web", "js", "site-harness.js");
        var wwwroot = Path.Combine(root, "src", "IPAHub.Host", "wwwroot");
        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add(harness);
        psi.ArgumentList.Add(wwwroot);
        psi.ArgumentList.Add(scenario);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("node did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using (var stdin = new StreamWriter(p.StandardInput.BaseStream, new System.Text.UTF8Encoding(false)))
            stdin.Write(input is null ? "{}" : JsonSerializer.Serialize(input, Json));
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"site harness scenario '{scenario}' did not finish in 60 s");
        }

        Assert.True(p.ExitCode == 0, $"site harness scenario '{scenario}' failed:\n{stderr.Result}");
        return JsonNode.Parse(stdout.Result) ?? throw new InvalidOperationException("empty harness output");
    }
}

/// <summary>A fact that needs Node (see <see cref="SiteScripts"/>).</summary>
public sealed class NodeFactAttribute : FactAttribute
{
    public NodeFactAttribute()
    {
        if (!SiteScripts.Available && !SiteScripts.Required) Skip = "node is not on PATH (required on CI).";
    }
}

/// <summary>A theory that needs Node (see <see cref="SiteScripts"/>).</summary>
public sealed class NodeTheoryAttribute : TheoryAttribute
{
    public NodeTheoryAttribute()
    {
        if (!SiteScripts.Available && !SiteScripts.Required) Skip = "node is not on PATH (required on CI).";
    }
}
