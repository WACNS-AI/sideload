using System.Security.Cryptography;
using System.Text.RegularExpressions;
using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Icons;

/// <summary>Icon files under <c>{Storage:Root}/icons</c>, named by the SHA-256 of their content and served from
/// <c>/icons/{hash}.png</c>.</summary>
public sealed partial class AppIconFiles(IOptions<StorageOptions> options)
{
    private readonly string _root = Path.GetFullPath(Path.Combine(options.Value.Root, "icons"));

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex Hash();

    public async Task<string> SaveAsync(byte[] png, CancellationToken ct)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(png));
        if (Find(hash) is not null) return hash;
        var path = PathOf(hash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllBytesAsync(temporary, png, ct);
        File.Move(temporary, path, overwrite: true);
        return hash;
    }

    /// <summary>The full path of the icon, or null when there is none (or <paramref name="hash"/> is not a hash).</summary>
    public string? Find(string hash) => Hash().IsMatch(hash) && PathOf(hash) is var path && File.Exists(path) ? path : null;

    private string PathOf(string hash) => Path.Combine(_root, hash[..2], hash + ".png");
}
