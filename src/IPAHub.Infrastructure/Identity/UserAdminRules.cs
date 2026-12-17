using IPAHub.Domain;

namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// Guard rails for user administration (spec §12): there must always be at least one enabled Owner, and an owner
/// cannot disable their own account (they would lock themselves out mid-session).
/// </summary>
public static class UserAdminRules
{
    /// <param name="target">The user being changed, as stored now.</param>
    /// <param name="enabledOwnerIds">Ids of every enabled user holding the Owner role, including the target if it is one.</param>
    /// <param name="change">The requested change.</param>
    /// <param name="actingUserId">The signed-in owner making the change, when known.</param>
    public static UserUpdateStatus Check(UserRecord target, IReadOnlyCollection<long> enabledOwnerIds, UserChange change, long? actingUserId)
    {
        if (change.Disabled == true && !target.IsDisabled && actingUserId == target.Id) return UserUpdateStatus.SelfDisable;

        var isEnabledOwner = !target.IsDisabled && target.Roles.Contains(Role.Owner);
        if (!isEnabledOwner) return UserUpdateStatus.Updated;

        var staysOwner = change.Roles?.Contains(Role.Owner) ?? true;
        var staysEnabled = !(change.Disabled ?? false);
        if (staysOwner && staysEnabled) return UserUpdateStatus.Updated;

        var others = enabledOwnerIds.Count(id => id != target.Id);
        return others == 0 ? UserUpdateStatus.LastOwner : UserUpdateStatus.Updated;
    }

    /// <summary>Parses role names (case-insensitive, one exact name per entry). Returns false with the offending name
    /// on an unknown role. <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> is deliberately not used: it
    /// accepts numbers and ORs comma-joined names ("Operator,Moderator" would become Auditor).</summary>
    public static bool TryParseRoles(IEnumerable<string>? names, out IReadOnlyList<Role> roles, out string? invalid)
    {
        var list = new List<Role>();
        invalid = null;
        foreach (var raw in names ?? [])
        {
            var name = raw?.Trim() ?? "";
            var match = Enum.GetNames<Role>().FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                invalid = name;
                roles = [];
                return false;
            }

            var role = Enum.Parse<Role>(match);
            if (!list.Contains(role)) list.Add(role);
        }

        roles = list;
        return true;
    }
}
