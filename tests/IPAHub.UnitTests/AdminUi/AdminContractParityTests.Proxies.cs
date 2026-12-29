using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Http.Proxies;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>The outbound proxy part of contract.js against ProxyContracts.cs and the parser.</summary>
public partial class AdminContractParityTests
{
    [Fact]
    public void Proxy_values_equal_the_server_rules()
    {
        Assert.Equal("/admin/proxies", JsString("proxies"));
        Assert.Equal(ProxySchemes.All, JsList("proxySchemes"));
        Assert.Equal(OutboundProxy.Schemes, ProxySchemes.All);
        Assert.Equal(ProxyRunKinds.All, JsList("proxyRunKinds"));
        Assert.Equal(ProxyLimits.ImportTextMax, JsInt("proxyImportTextMaxLength"));
        Assert.Equal(ProxyLimits.ImportUrlsMax, JsInt("proxyImportUrlsMax"));
    }
}
