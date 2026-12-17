using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Api;

/// <summary>A theory that is skipped when no test MySQL server is configured.</summary>
public sealed class MySqlTheoryAttribute : TheoryAttribute
{
    public MySqlTheoryAttribute()
    {
        if (!MySqlFixture.Available) Skip = "IPAHUB_TEST_MYSQL is not set.";
    }
}
