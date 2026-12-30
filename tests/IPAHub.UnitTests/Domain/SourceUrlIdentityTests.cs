using IPAHub.Domain;

namespace IPAHub.UnitTests.Domain;

public sealed class SourceUrlIdentityTests
{
    [Theory]
    [InlineData("https://raw.githubusercontent.com/Owner/Repo/main/a/apps.json", "https://raw.githubusercontent.com/owner/repo/refs/heads/main/a/apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://github.com/o/r/raw/main/apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://github.com/o/r/raw/refs/heads/main/apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://github.com/o/r/blob/main/apps.json?raw=true")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://cdn.jsdelivr.net/gh/o/r@main/apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/my%2Bapps.json", "https://raw.githubusercontent.com/o/r/main/my+apps.json")]
    [InlineData("https://api.github.com/repos/O/R/releases", "https://api.github.com/repos/o/r/releases/latest")]
    [InlineData("https://github.com/O/R/releases/latest/download/apps.json", "https://github.com/o/r/releases/latest/download/apps.json")]
    [InlineData("https://apps.example.com/altstore/", "https://apps.example.com/altstore")]
    public void Equivalent_addresses_are_one_source(string a, string b) => Assert.True(SourceUrlIdentity.Same(a, b));

    [Theory]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://raw.githubusercontent.com/o/r/dev/apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://raw.githubusercontent.com/o/r/main/Apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://raw.githubusercontent.com/o/fork/main/apps.json")]
    [InlineData("https://raw.githubusercontent.com/o/r/main/apps.json", "https://github.com/o/r/blob/main/apps.json")]
    [InlineData("https://api.github.com/repos/o/r/releases", "https://api.github.com/repos/o/r/releases/tags/v1")]
    [InlineData("https://apps.example.com/repo?id=1", "https://apps.example.com/repo?id=2")]
    [InlineData("https://apps.example.com/A.json", "https://apps.example.com/a.json")]
    public void Different_documents_stay_different(string a, string b) => Assert.False(SourceUrlIdentity.Same(a, b));
}
