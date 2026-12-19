using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Notifications;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The notification channel length limits in contract.js and notifications.js against the server rules, so the name box
/// stops at the 100 characters the column holds instead of the general 200-character admin name limit.
/// </summary>
public partial class AdminContractParityTests
{
    [Fact]
    public void Notification_limits_in_the_contract_equal_the_server_rules()
    {
        Assert.Equal(NotificationLimits.NameMax, JsInt("notificationNameMaxLength"));
        Assert.Equal(NotificationLimits.NameMax, NotificationChannelRules.NameMax);
        Assert.Equal(100, NotificationLimits.NameMax);

        Assert.Equal(NotificationLimits.SecretMax, JsInt("notificationSecretMaxLength"));
        Assert.Equal(NotificationLimits.SecretMax, NotificationChannelRules.SecretMax);

        Assert.Equal(NotificationLimits.TargetMax, JsInt("notificationTargetMaxLength"));
        Assert.Equal(NotificationLimits.TargetMax, NotificationChannelRules.TargetMax);

        Assert.True(NotificationLimits.NameMax < AdminLimits.NameMax);
    }

    [Fact]
    public void Notification_name_and_target_boxes_use_the_notification_limits()
    {
        var page = AdminUiFiles.Read("js/pages/notifications.js");
        Assert.DoesNotContain("C.nameMaxLength", page, StringComparison.Ordinal);

        var nameFields = Regex.Matches(page, @"\{ name: 'name', label: 'Name'[^}]*\}");
        Assert.Equal(2, nameFields.Count); // add and edit
        Assert.All(nameFields, f => Assert.Contains("maxLength: C.notificationNameMaxLength,", f.Value, StringComparison.Ordinal));

        var targetFields = Regex.Matches(page, @"\{ name: 'target', label: 'Chat id'[^}]*\}");
        Assert.Equal(2, targetFields.Count); // add and edit
        Assert.All(targetFields, f => Assert.Contains("maxLength: C.notificationTargetMaxLength,", f.Value, StringComparison.Ordinal));
    }
}
