using IPAHub.Application.Ingestion;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Settings;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>The suspicious-shrink values of contract.js against the ingestion and acceptance code that defines them.</summary>
public partial class AdminContractParityTests
{
    [Fact]
    public void Shrink_error_code_is_the_ingestion_constant()
    {
        Assert.Equal(IngestionService.SuspiciousShrink, JsString("shrinkErrorCode"));
        Assert.Equal(IngestionStateStore.ShrinkErrorCode, JsString("shrinkErrorCode"));
    }

    [Fact]
    public void Content_hash_length_is_the_one_the_acceptance_service_requires() =>
        Assert.Equal(ShrinkAcceptanceService.ContentHashLength, JsInt("contentHashLength"));
}
