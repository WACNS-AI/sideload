using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Catalog;

public class Ipv6CanonicalizationTests
{
    [Theory]
    [InlineData("https://[2606:4700::1]/x", "https://[2606:4700::1]/x")]
    [InlineData("https://[2606:4700:0:0:0:0:0:1]/x", "https://[2606:4700::1]/x")]
    [InlineData("https://[2606:4700::0001]:443/x", "https://[2606:4700::1]/x")]
    [InlineData("HTTPS://[2606:4700::ABCD]/x", "https://[2606:4700::abcd]/x")]
    [InlineData("https://[2606:4700::1]:8443/x?b=2&a=1#frag", "https://[2606:4700::1]:8443/x?b=2&a=1")]
    [InlineData("https://[2606:4700::1]", "https://[2606:4700::1]/")]
    public void Ipv6_literal_keeps_its_brackets_in_one_canonical_spelling(string raw, string expected)
    {
        Assert.True(UrlCanonicalizer.TryCanonicalize(raw, out var canonical));
        Assert.Equal(expected, canonical);
        // The canonical form is itself a valid URL that canonicalizes to itself.
        Assert.True(Uri.TryCreate(canonical, UriKind.Absolute, out var uri));
        Assert.Equal(UriHostNameType.IPv6, uri!.HostNameType);
        Assert.Equal(canonical, UrlCanonicalizer.Canonicalize(canonical));
    }

    [Fact]
    public void Equivalent_spellings_share_one_hash()
    {
        var hashes = new[] { "https://[2606:4700::1]/x", "https://[2606:4700:0::1]/x", "https://[2606:4700:0000:0000:0000:0000:0000:0001]:443/x#f" }
            .Select(u => UrlCanonicalizer.Hash(UrlCanonicalizer.Canonicalize(u))).Distinct();
        Assert.Single(hashes);
    }

    [Fact]
    public void Zone_id_is_rejected() => Assert.False(UrlCanonicalizer.TryCanonicalize("https://[fe80::1%25eth0]/x", out _));

    [Fact]
    public void Ipv4_and_dns_hosts_are_unchanged()
    {
        Assert.Equal("https://8.8.8.8/a", UrlCanonicalizer.Canonicalize("https://8.8.8.8/a"));
        Assert.Equal("https://repo.example.com/a", UrlCanonicalizer.Canonicalize("https://Repo.Example.com./a"));
    }
}

public class Ipv6SubmissionTests
{
    private static PublicSubmissions.ValidSubmission Submit(string url) => PublicSubmissions.Validate(new SubmitSourceRequest(url, null, null, true));

    [Theory]
    [InlineData("https://[2606:4700:4700::1111]/repo.json", "https://[2606:4700:4700::1111]/repo.json")]
    [InlineData("https://[2001:4860:4860::8888]/a.json", "https://[2001:4860:4860::8888]/a.json")]
    [InlineData("https://[2606:4700::ABCD]:8443/r.json", "https://[2606:4700::abcd]:8443/r.json")]
    public void Public_ipv6_literal_is_accepted(string url, string canonical)
    {
        var s = Submit(url);
        Assert.Equal(canonical, s.CanonicalUrl);
        Assert.Equal(UrlCanonicalizer.Hash(canonical), s.UrlHash);
    }

    [Theory]
    [InlineData("https://[::1]/a.json")]                  // loopback
    [InlineData("https://[::]/a.json")]                   // unspecified
    [InlineData("https://[fe80::1]/a.json")]              // link-local
    [InlineData("https://[fe80::1%25eth0]/a.json")]       // zone id
    [InlineData("https://[fd00::1]/a.json")]              // unique local
    [InlineData("https://[ff02::1]/a.json")]              // multicast
    [InlineData("https://[::ffff:127.0.0.1]/a.json")]     // IPv4-mapped loopback
    [InlineData("https://[::ffff:10.0.0.1]/a.json")]      // IPv4-mapped private
    [InlineData("https://[::ffff:169.254.169.254]/a.json")] // IPv4-mapped metadata service
    [InlineData("https://[64:ff9b::7f00:1]/a.json")]      // NAT64 of 127.0.0.1
    [InlineData("https://[2001:db8::1]/a.json")]          // documentation
    public void Non_public_ipv6_literal_is_rejected(string url) =>
        Assert.Equal("url", Assert.Throws<QueryValidationException>(() => Submit(url)).Parameter);
}
