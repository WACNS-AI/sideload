using System.Text.RegularExpressions;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// Source visibility and private feeds in the admin UI agree with the server: the visibility names
/// (SourceVisibilities.All), the installers (InstallerKeys.All), the rights rule the "answers 404" note mirrors
/// (PublicationPolicy.SourceMeetsRightsRule) and the add links the panel accepts (PrivateFeedRoutes.AddLink).
/// </summary>
public partial class AdminContractParityTests
{
    private static readonly string SourcesScript = AdminUiFiles.Read("js/pages/sources.js");

    [Fact]
    public void Ui_source_visibilities_equal_the_contract_constant_and_the_enum()
    {
        Assert.Equal(SourceVisibilities.All.ToArray(), JsList("sourceVisibilities"));
        Assert.Equal(Enum.GetNames<SourceVisibility>().Order(), JsList("sourceVisibilities").Order());
        // The pages fall back to the same list when an older contract.js is cached.
        Assert.Contains("C.sourceVisibilities || ['Listed', 'Unlisted']", AdminUiFiles.Read("js/pages/discovery.js"), StringComparison.Ordinal);
        Assert.Contains("var visibilities = C.sourceVisibilities || [LISTED, UNLISTED];", SourcesScript, StringComparison.Ordinal);
        Assert.Contains("var LISTED = 'Listed';", SourcesScript, StringComparison.Ordinal);
        Assert.Contains("var UNLISTED = 'Unlisted';", SourcesScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Ui_installers_equal_the_installer_keys_in_order_and_each_has_a_name()
    {
        Assert.Equal(InstallerKeys.All.ToArray(), JsList("installerKeys"));
        Assert.Equal(InstallerKeys.All.Order(), JsMapKeys("installerNames").Order());

        // sources.js falls back to the same names while an older contract.js without installerNames is cached.
        var names = Regex.Matches(JsBlock("installerNames"), @"(\w+): '([^']+)'").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var fallback = Regex.Match(SourcesScript, @"var installerNames = C\.installerNames \|\| \{(?<body>[^}]*)\};");
        Assert.True(fallback.Success, "sources.js has no installer name fallback");
        var fallbackNames = Regex.Matches(fallback.Groups["body"].Value, @"(\w+): '([^']+)'").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.Equal(names.OrderBy(p => p.Key), fallbackNames.OrderBy(p => p.Key));
    }

    [Fact]
    public void Ui_rights_rule_equals_the_publication_policy_for_every_combination()
    {
        var statuses = JsList("rightsRuleStatuses");
        var excluded = JsList("rightsRuleExcludedTrust");
        var permitted = JsString("rightsRulePermitted");
        foreach (var status in Enum.GetValues<SourceStatus>())
        foreach (var trust in Enum.GetValues<TrustState>())
        foreach (var rights in Enum.GetValues<RightsState>())
        {
            var ui = statuses.Contains(status.ToString()) && !excluded.Contains(trust.ToString()) && rights.ToString() == permitted;
            Assert.True(ui == PublicationPolicy.SourceMeetsRightsRule(status, trust, rights), $"{status}/{trust}/{rights}");
        }

        // The fallbacks used with an older contract.js are the same lists.
        Assert.Contains("var ruleStatuses = C.rightsRuleStatuses || [" + Quoted(statuses) + "];", SourcesScript, StringComparison.Ordinal);
        Assert.Contains("var ruleExcludedTrust = C.rightsRuleExcludedTrust || [" + Quoted(excluded) + "];", SourcesScript, StringComparison.Ordinal);
        Assert.Contains("var rulePermitted = C.rightsRulePermitted || '" + permitted + "';", SourcesScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Ui_add_link_starts_match_the_add_links_the_server_builds()
    {
        var block = Regex.Match(SourcesScript, @"var addLinkStarts = \{(?<body>[^}]*)\};");
        Assert.True(block.Success, "sources.js has no addLinkStarts");
        var starts = Regex.Matches(block.Groups["body"].Value, @"(\w+): '([^']+)'").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var token = PrivateFeedToken.Generate().Token;
        foreach (var installer in InstallerKeys.All)
        {
            var link = PrivateFeedRoutes.AddLink(installer, PrivateFeedRoutes.Url("https://hub.test", token, installer));
            if (link is null)
            {
                Assert.False(starts.ContainsKey(installer), installer + " has no add link, so the panel must not accept one");
                continue;
            }

            Assert.True(starts.TryGetValue(installer, out var start), installer + " has an add link the panel would refuse");
            Assert.StartsWith(start, link, StringComparison.Ordinal);
        }

        Assert.Equal(starts.Keys.Order(), InstallerKeys.All.Where(i => PrivateFeedRoutes.AddLink(i, "https://hub.test/x.json") is not null).Order());
    }

    private static string Quoted(IEnumerable<string> values) => string.Join(", ", values.Select(v => "'" + v + "'"));
}
