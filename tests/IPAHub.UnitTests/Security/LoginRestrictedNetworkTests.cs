using IPAHub.Infrastructure.Identity;

namespace IPAHub.UnitTests.Security;

/// <summary>
/// Sign-in while the account is restricted (account-wide soft limit) from a network that failed recently and is not
/// known: the server never answers "code needed" there, so the admin sign-in form always offers the optional code field
/// and sends password and code in one request. These tests pin the server side of that contract.
/// </summary>
public sealed partial class LoginServiceTests
{
    private async Task<UserRecord> RestrictedMfaUserWithFailedTravelNetworkAsync(byte[] secret)
    {
        var u = AddUser(totp: secret);
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.True(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
        // One evaluated wrong guess makes Travel a network with a recent failure.
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, "bad-password-x"));
        return u;
    }

    [Fact]
    public async Task Restricted_password_only_attempt_with_the_right_password_is_invalid_credentials_not_mfa_required_and_not_counted()
    {
        var u = await RestrictedMfaUserWithFailedTravelNetworkAsync(Totp.NewSecret());
        var accountFailures = _store.Get(u.Id).FailedLogins;
        var travel = _store.Throttle(u.Id, LoginNetwork.Of(Travel));

        _client.RemoteAddress = Travel;
        foreach (var code in new string?[] { null, "", "   " })
        {
            var result = await _login.LoginAsync("alice", Password, code, default);
            Assert.Equal(LoginStatus.InvalidCredentials, result.Status);
            Assert.Null(result.User);
        }

        Assert.Equal(accountFailures, _store.Get(u.Id).FailedLogins);
        Assert.Equal(travel, _store.Throttle(u.Id, LoginNetwork.Of(Travel)));
        Assert.Null(_store.Get(u.Id).TotpLastStep);
        Assert.True(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
    }

    [Fact]
    public async Task Restricted_network_signs_in_with_password_and_code_in_one_request()
    {
        var secret = Totp.NewSecret();
        var u = await RestrictedMfaUserWithFailedTravelNetworkAsync(secret);
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, Password));

        var step = Totp.StepAt(_clock.GetUtcNow());
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Travel, Password, Totp.Compute(secret, step)));
        Assert.Equal(step, _store.Get(u.Id).TotpLastStep);
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
        Assert.False(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(_clock.GetUtcNow(), _store.Throttle(u.Id, LoginNetwork.Of(Travel)).LastSuccessAt);
    }

    [Fact]
    public async Task A_code_sent_for_an_account_without_mfa_is_ignored_on_a_normal_network()
    {
        var u = AddUser();
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Home, Password, "123456"));
        Assert.Null(_store.Get(u.Id).TotpLastStep);
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
    }

    [Fact]
    public async Task A_code_does_not_let_an_account_without_mfa_through_from_a_restricted_network()
    {
        var u = AddUser();
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, "bad-password-x"));
        var travelFailures = _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins;

        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, Password, "123456"));
        Assert.Equal(travelFailures, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);
    }
}
