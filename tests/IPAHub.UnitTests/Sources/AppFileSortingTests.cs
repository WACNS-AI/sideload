using IPAHub.Application.Sources.Releases;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Sources;

/// <summary>The app ID inside a file decides which app it is; names only choose and stand in (ADR 0017).</summary>
public class AppFileSortingTests
{
    private static readonly (string, string) Own = ("org.example.App", "My App");

    private static AppFile File(string name, int release = 0, bool matches = false) =>
        new($"{release}/{name}", name, $"https://github.com/o/r/releases/download/v{release}/{name}", 1, $"v{release}", null, release, matches);

    private static IReadOnlyList<SortedFile> Sort(IReadOnlyList<AppFile> files, Dictionary<string, AppFileFacts> facts, string? pattern = "App.ipa",
        Func<string, AppVerdict>? verdict = null) =>
        AppFileSorting.Sort(files, f => facts.GetValueOrDefault(f.Key, AppFileFacts.Unknown), Own, pattern, verdict ?? (_ => new AppVerdict(AppFileState.Listed)));

    private static AppFileFacts Opened(string bundle, string name, string? doubt = null) => new(true, bundle, name, doubt);

    [Fact]
    public void A_renamed_file_is_the_same_app_and_another_app_is_an_app_of_its_own()
    {
        var sorted = Sort([File("Renamed.ipa"), File("Ultra.ipa")],
            new() { ["0/Renamed.ipa"] = Opened("org.example.app", "App"), ["0/Ultra.ipa"] = Opened("org.example.ultra", "Ultra") });

        Assert.Equal(new ListedApp("org.example.App", "My App", true, "org.example.App"), sorted[0].App);
        Assert.Equal(new ListedApp("org.example.ultra", "Ultra", false, "org.example.ultra"), sorted[1].App);
    }

    [Fact]
    public void One_file_per_app_and_release_is_listed_the_expected_name_or_the_closest()
    {
        var facts = new Dictionary<string, AppFileFacts>
        {
            ["0/App-debug.ipa"] = Opened("org.example.app", "App"), ["0/App.ipa"] = Opened("org.example.app", "App"),
            ["1/New-debug.ipa"] = Opened("org.example.app", "App"), ["1/New-ios-unsigned.ipa"] = Opened("org.example.app", "App"),
        };
        var sorted = Sort([File("App-debug.ipa"), File("App.ipa", matches: true), File("New-debug.ipa", 1), File("New-ios-unsigned.ipa", 1)], facts, "App-*-ios-unsigned.ipa");
        Assert.Equal([AppFileState.SameApp, AppFileState.Listed, AppFileState.SameApp, AppFileState.Listed], sorted.Select(s => s.State));
        Assert.Contains("App.ipa", sorted[0].Reason);
    }

    [Fact]
    public void The_iphone_build_comes_before_one_for_another_device()
    {
        var tv = AppDoubts.InPlatforms(["AppleTVOS"]);
        var facts = new Dictionary<string, AppFileFacts>
        {
            ["0/App-tv.ipa"] = Opened("org.example.app", "App", tv), ["0/App-ios.ipa"] = Opened("org.example.app", "App"),
            ["1/App-tv.ipa"] = Opened("org.example.app", "App", tv), ["2/App-tv.ipa"] = Opened("org.example.app", "App", tv),
        };
        // Also when the settings expect the other build, and when the iPhone build of an older release was not opened.
        var sorted = Sort([File("App-tv.ipa", matches: true), File("App-ios.ipa"), File("App-tv.ipa", 1), File("App-ios.ipa", 1, matches: true), File("App-tv.ipa", 2)], facts);
        Assert.Equal([AppFileState.SameApp, AppFileState.Listed, AppFileState.SameApp, AppFileState.Listed, AppFileState.Listed], sorted.Select(s => s.State));
    }

    [Fact]
    public void Editions_that_share_an_app_id_stay_apart_in_every_release()
    {
        var facts = new Dictionary<string, AppFileFacts>
        {
            ["0/Gold.ipa"] = Opened("org.example.app", "Gold"),
            ["1/App.ipa"] = Opened("org.example.app", "App"), ["1/Gold.ipa"] = Opened("org.example.app", "Gold"),
        };
        var sorted = Sort([File("Gold.ipa"), File("App.ipa", 1, matches: true), File("Gold.ipa", 1)], facts);
        Assert.Equal(["Gold", "My App", "Gold"], sorted.Select(s => s.App!.Name));
        Assert.Equal(sorted[0].App, sorted[2].App);
    }

    [Fact]
    public void Doubtful_rejected_unreadable_and_unopened_files_are_kept_but_not_listed()
    {
        var facts = new Dictionary<string, AppFileFacts>
        {
            ["0/Tweak.ipa"] = Opened("org.example.tweak", "Tweak", "contains a tweak"), ["0/No.ipa"] = Opened("org.example.no", "No"),
            ["0/Broken.ipa"] = new(true), ["0/App.ipa"] = Opened("org.example.app", "App"),
        };
        var sorted = Sort([File("Tweak.ipa"), File("No.ipa"), File("Broken.ipa"), File("Later.ipa"), File("App.ipa", matches: true)], facts,
            verdict: id => new AppVerdict(id == "org.example.no" ? AppFileState.Rejected : AppFileState.Listed));
        Assert.Equal([AppFileState.Quarantined, AppFileState.Rejected, AppFileState.Unreadable, AppFileState.Waiting, AppFileState.Listed], sorted.Select(s => s.State));
        Assert.All(sorted.Take(4), s => Assert.Null(s.App));

        // An administrator who approved the app has seen the doubt.
        Assert.Equal(AppFileState.Listed, Sort([File("Tweak.ipa")], facts, verdict: _ => new AppVerdict(AppFileState.Listed, Approved: true))[0].State);
    }

    [Fact]
    public void A_file_that_cannot_be_opened_is_listed_by_its_name_unless_names_proved_wrong()
    {
        var files = new[] { File("App.ipa", matches: true), File("App.ipa", 1, matches: true) };
        var sorted = Sort(files, new() { ["0/App.ipa"] = new(true) });
        Assert.All(sorted, s => Assert.Equal((AppFileState.Listed, AppFileSorting.ByName, true), (s.State, s.Reason, s.App!.Own)));

        sorted = Sort(files, new() { ["0/App.ipa"] = Opened("org.example.other", "Other") });
        Assert.Equal((AppFileState.Listed, false), (sorted[0].State, sorted[0].App!.Own));
        Assert.Equal(AppFileState.Waiting, sorted[1].State);
    }

    [Fact]
    public void An_app_whose_id_changed_is_known_as_the_successor_of_the_sources_app()
    {
        var facts = new Dictionary<string, AppFileFacts>
        {
            ["0/App.ipa"] = Opened("org.example.app2", "App"), ["1/App.ipa"] = Opened("org.example.app", "App"), ["1/Tool.ipa"] = Opened("org.example.tool", "Tool"),
        };
        var sorted = Sort([File("App.ipa", 0, true), File("App.ipa", 1, true), File("Tool.ipa", 1)], facts);
        Assert.Equal([(false, true), (true, false), (false, false)], sorted.Select(s => (s.App!.Own, s.App.Successor)));
    }

    [Fact]
    public void Older_files_with_the_expected_name_are_opened_only_when_names_proved_wrong()
    {
        var files = new[] { File("App.ipa", 0, true), File("B.ipa"), File("App.ipa", 1, true), File("B.ipa", 1) };
        string[] Open(Dictionary<string, AppFileFacts> facts) =>
            AppFileSorting.ToOpen(files, f => facts.GetValueOrDefault(f.Key, AppFileFacts.Unknown), "org.example.app").Select(f => f.Key).ToArray();

        Assert.Equal(["0/B.ipa", "0/App.ipa", "1/B.ipa"], Open([]));
        Assert.Equal(["0/B.ipa", "1/B.ipa", "1/App.ipa"], Open(new() { ["0/App.ipa"] = Opened("org.example.other", "Other") }));
    }

    [Theory]
    [InlineData("iTunesMetadata.plist", true)]
    [InlineData("Payload/A.app/SC_Info/A.sinf", true)]
    [InlineData("Payload/A.app/Frameworks/CydiaSubstrate.framework/CydiaSubstrate", true)]
    [InlineData("Payload/A.app/Frameworks/libMoltenVK.dylib", false)]
    [InlineData("Payload/A.app/iTunesMetadata.plist", false)]
    [InlineData("Payload/A.app/Frameworks/blatantsPatch.dylib", true)]
    [InlineData("Payload/A.app/zxPluginsInject.dylib", true)]
    [InlineData("Payload/A.app/SignedByEsign", true)]
    [InlineData("Payload/A.app/cyan.entitlements", true)]
    [InlineData("Payload/A.app/games/one.nes", true)]
    [InlineData("Payload/A.app/game.ios", true)]
    [InlineData("Payload/A.app/Frameworks/libdispatch.dylib", false)]
    [InlineData("Payload/A.app/gl/libMoltenVK_patched.dylib", false)]
    [InlineData("Payload/A.app/Frameworks/TweakLoader.dylib", false)]
    [InlineData("Payload/A.app/__preview.dylib", false)]
    [InlineData("Payload/A.app/iso.png", false)]
    public void Signs_of_a_copied_or_modified_file(string entry, bool doubtful) => Assert.Equal(doubtful, AppDoubts.InFile([entry]) is not null);

    [Theory]
    [InlineData("AppleTVOS", true)]
    [InlineData("WatchOS", true)]
    [InlineData("iPhoneOS", false)]
    [InlineData("AppleTVOS iPhoneOS", false)]
    [InlineData("", false)]
    public void Apps_for_other_devices(string platforms, bool doubtful) =>
        Assert.Equal(doubtful, AppDoubts.InPlatforms(platforms.Split(' ', StringSplitOptions.RemoveEmptyEntries)) is not null);

    [Theory]
    [InlineData("YouTube Plus", true)]
    [InlineData("Spotify++", true)]
    [InlineData("Game (Modded)", true)]
    [InlineData("Marble Blast Ultra", false)]
    [InlineData("Uberschrift", false)]
    [InlineData("Xcode Notes", false)]
    public void Names_of_copied_or_modified_apps(string name, bool doubtful) => Assert.Equal(doubtful, AppDoubts.InName(name) is not null);

    [Theory]
    [InlineData("com.acme.one", "com.acme.two", true)]
    [InlineData("vanko.goat", "vanko.sheep", true)]
    [InlineData("com.acme.one", "com.other.two", false)]
    [InlineData("com.example.one", "com.example.two", false)]
    [InlineData("com.one", "com.two", false)]
    public void Same_developer(string a, string b, bool same) => Assert.Equal(same, AppDoubts.SameDeveloper(a, b));
}
