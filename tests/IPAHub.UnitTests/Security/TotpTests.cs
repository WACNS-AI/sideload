using System.Security.Cryptography;
using System.Text;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection;

namespace IPAHub.UnitTests.Security;

public sealed class TotpTests
{
    private static readonly byte[] Sha1Key = Encoding.ASCII.GetBytes("12345678901234567890");
    private static readonly byte[] Sha256Key = Encoding.ASCII.GetBytes("12345678901234567890123456789012");
    private static readonly byte[] Sha512Key = Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234");

    // RFC 6238 Appendix B (8-digit test vectors).
    [Theory]
    [InlineData(59L, "94287082", "46119246", "90693936")]
    [InlineData(1111111109L, "07081804", "68084774", "25091201")]
    [InlineData(1111111111L, "14050471", "67062674", "99943326")]
    [InlineData(1234567890L, "89005924", "91819424", "93441116")]
    [InlineData(2000000000L, "69279037", "90698825", "38618901")]
    [InlineData(20000000000L, "65353130", "77737706", "47863826")]
    public void Rfc6238_test_vectors(long unixSeconds, string sha1, string sha256, string sha512)
    {
        var step = Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));
        Assert.Equal(sha1, Totp.Compute(Sha1Key, step, 8, HashAlgorithmName.SHA1));
        Assert.Equal(sha256, Totp.Compute(Sha256Key, step, 8, HashAlgorithmName.SHA256));
        Assert.Equal(sha512, Totp.Compute(Sha512Key, step, 8, HashAlgorithmName.SHA512));
    }

    [Fact]
    public void Six_digit_code_is_the_low_digits_of_the_same_hotp_value()
    {
        var step = Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(59));
        Assert.Equal("287082", Totp.Compute(Sha1Key, step));
    }

    [Fact]
    public void Match_accepts_one_step_of_drift_either_side_and_nothing_further()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var step = Totp.StepAt(now);
        Assert.Equal(step, Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step), now, null));
        Assert.Equal(step - 1, Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step - 1), now, null));
        Assert.Equal(step + 1, Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step + 1), now, null));
        Assert.Null(Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step - 2), now, null));
        Assert.Null(Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step + 2), now, null));
    }

    [Fact]
    public void Match_rejects_replay_of_a_used_or_older_step()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var step = Totp.StepAt(now);
        var code = Totp.Compute(Sha1Key, step);
        Assert.Null(Totp.Match(Sha1Key, code, now, lastUsedStep: step));
        Assert.Null(Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step - 1), now, lastUsedStep: step));
        // A newer step is still accepted after an older one was used.
        Assert.Equal(step + 1, Totp.Match(Sha1Key, Totp.Compute(Sha1Key, step + 1), now, lastUsedStep: step));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("١٢٣٤٥٦")]
    public void Malformed_codes_never_match(string? code)
    {
        Assert.Null(Totp.Match(Sha1Key, code, DateTimeOffset.FromUnixTimeSeconds(59), null));
    }

    [Fact]
    public void Codes_with_spaces_or_dashes_are_normalized()
    {
        Assert.Equal("123456", Totp.Normalize("123 456"));
        Assert.Equal("123456", Totp.Normalize("123-456"));
    }

    [Fact]
    public void Step_is_floor_of_unix_time_over_30()
    {
        Assert.Equal(0, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(29)));
        Assert.Equal(1, Totp.StepAt(DateTimeOffset.FromUnixTimeSeconds(30)));
    }

    // RFC 4648 §10 test vectors (padding omitted on output).
    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")]
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32_rfc4648_vectors(string plain, string encoded)
    {
        Assert.Equal(encoded, Base32.Encode(Encoding.ASCII.GetBytes(plain)));
        Assert.True(Base32.TryDecode(encoded, out var back));
        Assert.Equal(plain, Encoding.ASCII.GetString(back));
    }

    [Fact]
    public void Base32_decoding_ignores_case_spaces_and_padding_and_rejects_bad_characters()
    {
        Assert.True(Base32.TryDecode("mzxw 6ytb oi======", out var data));
        Assert.Equal("foobar", Encoding.ASCII.GetString(data));
        Assert.False(Base32.TryDecode("MZXW1", out _));
        var secret = Totp.NewSecret();
        Assert.Equal(20, secret.Length);
        Assert.True(Base32.TryDecode(Base32.Encode(secret), out var round));
        Assert.Equal(secret, round);
    }

    [Fact]
    public void OtpAuth_uri_carries_issuer_account_and_parameters()
    {
        var uri = Totp.OtpAuthUri("IPAHub", "alice smith", "JBSWY3DPEHPK3PXP");
        Assert.Equal("otpauth://totp/IPAHub:alice%20smith?secret=JBSWY3DPEHPK3PXP&issuer=IPAHub&algorithm=SHA1&digits=6&period=30", uri);
    }

    [Fact]
    public void OtpAuth_uri_escapes_an_issuer_with_spaces()
    {
        // The product issuer ("Sideload by WACNS") must reach authenticator apps intact in both the label and the parameter.
        var uri = Totp.OtpAuthUri("Sideload by WACNS", "op", "JBSWY3DPEHPK3PXP");
        Assert.Equal("otpauth://totp/Sideload%20by%20WACNS:op?secret=JBSWY3DPEHPK3PXP&issuer=Sideload%20by%20WACNS&algorithm=SHA1&digits=6&period=30", uri);
    }

    [Fact]
    public void Secret_protector_round_trips_and_rejects_tampering()
    {
        var protector = new TotpSecretProtector(new EphemeralDataProtectionProvider());
        var secret = Totp.NewSecret();
        var stored = protector.Protect(secret);
        Assert.DoesNotContain(Base32.Encode(secret), stored, StringComparison.Ordinal);
        Assert.Equal(secret, protector.Unprotect(stored));
        Assert.Null(protector.Unprotect(stored[..^4] + "AAAA"));
        Assert.Null(protector.Unprotect("not base64url!"));
        Assert.Null(protector.Unprotect(null));
    }
}
