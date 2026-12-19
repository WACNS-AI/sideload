using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Notifications;

namespace IPAHub.UnitTests.Notifications;

/// <summary>The rules enforce the shared <see cref="NotificationLimits"/> that the admin UI also uses.</summary>
public sealed class NotificationChannelRulesLimitsTests
{
    [Fact]
    public void Name_at_the_shared_limit_is_accepted_and_one_more_character_is_rejected()
    {
        Assert.Null(NotificationChannelRules.CheckName(new string('n', NotificationLimits.NameMax)));
        Assert.NotNull(NotificationChannelRules.CheckName(new string('n', NotificationLimits.NameMax + 1)));
    }

    [Fact]
    public void Secret_longer_than_the_shared_limit_is_rejected()
    {
        var error = NotificationChannelRules.CheckSecret(NotificationChannelKinds.Telegram, new string('s', NotificationLimits.SecretMax + 1));
        Assert.Equal($"The secret must be at most {NotificationLimits.SecretMax} characters.", error);
    }
}
