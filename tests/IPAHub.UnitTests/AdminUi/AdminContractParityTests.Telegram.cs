using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Settings;
using IPAHub.Infrastructure.Telegram;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>The Telegram part of contract.js against TelegramContracts.cs.</summary>
public partial class AdminContractParityTests
{
    [Fact]
    public void Telegram_values_equal_the_server_rules()
    {
        Assert.Equal("/admin/telegram", JsString("telegram"));
        Assert.Equal(TelegramSignInSteps.All, JsList("telegramSignInSteps"));
        Assert.Equal(TelegramJoinResults.All, JsList("telegramJoinResults"));
        Assert.Equal(TelegramFileStates.All, JsList("telegramFileStates"));
        Assert.Equal(TelegramPaces.All, JsList("telegramPaces"));
        Assert.Equal(TelegramStorageModes.All, JsList("telegramStorageModes"));
        Assert.Equal(SettingDefinitions.KeyOf(TelegramOptions.Section, (TelegramOptions o) => o.Storage), JsString("telegramStorageSetting"));
        Assert.Equal(TelegramLimits.SecretMax, JsInt("telegramSecretMaxLength"));
        Assert.Equal(TelegramLimits.ApiHashPattern, JsRegex("telegramApiHashPattern").ToString());
        Assert.Equal(TelegramLimits.AccountIdPattern, JsRegex("telegramAccountIdPattern").ToString());
        Assert.Equal(TelegramLimits.BucketPattern, JsRegex("telegramBucketPattern").ToString());
        Assert.Equal(TelegramLimits.KeyPattern, JsRegex("telegramKeyPattern").ToString());
    }
}
