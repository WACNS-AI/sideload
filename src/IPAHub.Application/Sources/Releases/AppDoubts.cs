using System.Text.RegularExpressions;

namespace IPAHub.Application.Sources.Releases;

/// <summary>
/// Signs that an app found in a project is not the project's own work, or not for an iPhone. They only ever hold an app back for an
/// administrator: a sign is no proof, and the absence of signs says nothing about rights or safety. Pure.
/// </summary>
public static partial class AppDoubts
{
    [GeneratedRegex(@"^(iTunesMetadata\.plist|Payload/[^/]+\.app/SC_Info/.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex StoreFile();

    [GeneratedRegex(@"(^|/)(CydiaSubstrate|ElleKit|libsubstrate|libsubstitute|libhooker|libellekit|SubstrateLoader)(\.framework/|\.dylib$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Hook();

    // Added libraries that unlock paid parts of an app, or make a copy of it run under another signature. Names a developer uses for
    // work of their own ("TweakLoader", "libMoltenVK_patched", "FilePickerFix") are left out.
    [GeneratedRegex(@"(^|/)[^/]*((?<!dis)patch(?!ed)|bypass|zxplugin|popuprifty|chocorc|keychainfix|revenuecatfix|autorevenuecat|autorc|satella|unlock|crack|stopreview|fixipa|iosgods|blatant|sa1y0miii|破解|解锁)[^/]*\.dylib$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Injected();

    // What the Cyan injector and the ESign signer leave behind.
    [GeneratedRegex(@"(^|/)(cyan\.entitlements|\.cyan|SignedByEsign)(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Repacked();

    // Console games and disc images, and the data of GameMaker and Ren'Py games.
    [GeneratedRegex(@"(\.(xex|xbe|iso|z64|n64|v64|nds|3ds|cia|gba|gbc?|nes|sfc|smc|wbfs|rvz|gcm|rpa)|(^|/)(data\.win|game\.(ios|unx)))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GameData();

    [GeneratedRegex(@"\b(cracked|modded|premium unlocked|unlocked premium|hacked|cheats?|mod menu)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Modified();

    // Apps that are often copied or modified, alone or with the usual additions ("YouTube Plus", "Spotify++").
    [GeneratedRegex(@"^(spotify|you ?tube( music)?|yt music|instagram|tik ?tok|whats ?app( business)?|twitter|x|facebook|messenger|netflix|discord|snapchat|minecraft|roblox|capcut|telegram|reddit|duolingo|pok[eé]mon go|pubg( mobile)?|free fire|clash of clans|clash royale|brawl stars|subway surfers|geometry dash|among us|terraria|stardew valley|wechat|微信|抖音|哔哩哔哩|bilibili|qq|支付宝|alipay|小红书|vk|disney\+?|hulu|prime video|tinder|bumble|grindr|uber|soundcloud|deezer|tidal|procreate|lightroom|picsart|remini|esign|filza|shazam|paypal|revolut|coinbase|metamask|binance|cash app)[\s\-_]*(\+|plus|pro|premium|vip|gold|mod|x)*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KnownApp();

    /// <summary>Why the content of an app file looks copied or modified, or null.</summary>
    public static string? InFile(IEnumerable<string> entryNames)
    {
        foreach (var name in entryNames)
        {
            if (StoreFile().IsMatch(name)) return "The file is a copy of an App Store download.";
            if (Hook().IsMatch(name)) return "The file contains code that changes another app (a tweak).";
            if (Injected().IsMatch(name)) return $"The file contains an added library that is typical of modified apps: {FileName(name)}.";
            if (Repacked().IsMatch(name)) return "The file was repacked with a tool that adds code to apps or signs them again.";
            if (GameData().IsMatch(name)) return $"The file contains a game's data, which may be someone else's: {FileName(name)}.";
        }

        return null;
    }

    private static string FileName(string entry) => entry[(entry.LastIndexOf('/') + 1)..] is var n && n.Length > 100 ? n[..100] : n;

    private const string OtherDevice = "The app is made for ";

    /// <summary>Whether a doubt is that of <see cref="InPlatforms"/>: the file does not run on an iPhone or iPad.</summary>
    public static bool IsOtherDevice(string? doubt) => doubt?.StartsWith(OtherDevice, StringComparison.Ordinal) == true;

    /// <summary>Why an app cannot run on an iPhone or iPad, by the platforms its Info.plist states (none stated: not known), or null.</summary>
    public static string? InPlatforms(IEnumerable<string>? platforms)
    {
        var stated = platforms?.ToList() ?? [];
        if (stated.Count == 0 || stated.Contains("iPhoneOS", StringComparer.OrdinalIgnoreCase)) return null;
        var made = stated[0].ToLowerInvariant() switch
        {
            "appletvos" => "Apple TV",
            "watchos" => "Apple Watch",
            "xros" => "Apple Vision Pro",
            "macosx" => "Mac",
            "iphonesimulator" => "the iPhone simulator",
            _ => "another device",
        };
        return $"{OtherDevice}{made}, not for an iPhone or iPad.";
    }

    /// <summary>Why an app's name suggests a copy or a modified app, or null.</summary>
    public static string? InName(string? appName)
    {
        if (appName is null) return null;
        if (Modified().IsMatch(appName)) return $"The name \"{appName}\" says that the app is modified.";
        return KnownApp().IsMatch(appName.Trim()) ? $"\"{appName}\" is the name of a well-known app." : null;
    }

    private static readonly HashSet<string> SharedPrefixes = new(StringComparer.Ordinal)
        { "com.example", "com.github", "io.github", "com.yourcompany", "com.company", "org.example", "com.google", "com.apple", "com", "org", "net", "io", "app", "dev", "me", "co" };

    /// <summary>Whether two app IDs (canonical) begin with the same developer's prefix, as in com.acme.one and com.acme.two.</summary>
    public static bool SameDeveloper(string a, string b) => Prefix(a) is { } p && p == Prefix(b) && !SharedPrefixes.Contains(p);

    private static string? Prefix(string id)
    {
        var parts = id.Split('.');
        return parts.Length < 2 ? null : string.Join('.', parts.Take(Math.Min(2, parts.Length - 1)));
    }
}
