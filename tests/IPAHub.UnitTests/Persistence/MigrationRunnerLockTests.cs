using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.Persistence;

/// <summary>Regression: the migration lock was one server-wide name, so separate databases on one MySQL server waited
/// for each other's migrations, and the 300 s GET_LOCK wait outlived the 60 s command timeout.</summary>
public sealed class MigrationRunnerLockTests
{
    [Fact]
    public void Lock_name_is_scoped_to_the_database()
    {
        Assert.Equal("ipahub_migrations:ipahub", MigrationRunner.LockNameFor("ipahub"));
        Assert.NotEqual(MigrationRunner.LockNameFor("kingshot_test_ipahub_a1"), MigrationRunner.LockNameFor("kingshot_test_ipahub_b2"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Without_a_default_database_the_plain_prefix_is_used(string? database) =>
        Assert.Equal(MigrationRunner.LockPrefix, MigrationRunner.LockNameFor(database));

    [Fact]
    public void Long_database_names_are_hashed_within_the_mysql_limit()
    {
        var longA = new string('a', 64);
        var longB = new string('a', 63) + "b";
        var a = MigrationRunner.LockNameFor(longA);
        var b = MigrationRunner.LockNameFor(longB);
        Assert.True(a.Length <= MigrationRunner.MaxLockNameLength, a);
        Assert.Equal(MigrationRunner.MaxLockNameLength, a.Length);
        Assert.StartsWith("ipahub_migrations:#", a, StringComparison.Ordinal);
        Assert.NotEqual(a, b);
        Assert.Equal(a, MigrationRunner.LockNameFor(longA)); // stable across processes
    }

    [Fact]
    public void Name_that_just_fits_is_kept_verbatim()
    {
        var db = new string('x', MigrationRunner.MaxLockNameLength - "ipahub_migrations:".Length);
        Assert.Equal("ipahub_migrations:" + db, MigrationRunner.LockNameFor(db));
        Assert.StartsWith("ipahub_migrations:#", MigrationRunner.LockNameFor(db + "x"), StringComparison.Ordinal);
    }

    [Fact]
    public void Lock_wait_ends_before_the_command_times_out() =>
        Assert.True(MigrationRunner.LockCommandTimeoutSeconds > MigrationRunner.LockWaitSeconds);
}
