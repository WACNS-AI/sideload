using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// Runs the real admin pages (HTML, contract.js, admin.js and the page script) under Node with the harness in
/// AdminUi/js/admin-harness.js (a small in-memory DOM, a jQuery subset, Bootstrap stand-ins and a mocked admin API) and
/// returns what the scenario observed. Like the public site's harness, the tests skip locally without Node and fail on
/// CI (CI=true) when it is missing (see <see cref="Web.NodeFactAttribute"/>).
/// </summary>
internal static class AdminUiScripts
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static JsonNode Run(string scenario, object input)
    {
        var harness = Path.Combine(AdminUiFiles.RepoRoot, "tests", "IPAHub.UnitTests", "AdminUi", "js", "admin-harness.js");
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
        psi.ArgumentList.Add(AdminUiFiles.WwwRoot);
        psi.ArgumentList.Add(scenario);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("node did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using (var stdin = new StreamWriter(p.StandardInput.BaseStream, new System.Text.UTF8Encoding(false)))
            stdin.Write(JsonSerializer.Serialize(input, Json));
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException($"admin harness scenario '{scenario}' did not finish in 60 s");
        }

        Assert.True(p.ExitCode == 0, $"admin harness scenario '{scenario}' failed:\n{stderr.Result}");
        var result = JsonNode.Parse(stdout.Result) ?? throw new InvalidOperationException("empty harness output");
        // Every scenario reports what the page scripts threw (handlers, promise callbacks, timers): none is allowed.
        Assert.Empty(result["errors"]!.AsArray());
        return result;
    }

    public static string[] Strings(JsonNode? array) => array!.AsArray().Select(n => n?.GetValue<string>() ?? "<null>").ToArray();
}
