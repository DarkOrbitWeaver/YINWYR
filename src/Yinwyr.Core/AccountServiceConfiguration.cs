using System.Reflection;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core;

public static class AccountServiceConfiguration
{
    // Only a build-selected, owner-controlled relying party is accepted. A
    // runtime environment variable or untrusted account record cannot replace it.
    public static Uri? Origin { get; } = ReadOrigin();

    public static string? AndroidOrigin { get; } = ReadAndroidOrigin();

    private static readonly (Uri Origin, byte[] Key)? witness = ReadWitness();
    public static bool HasWitnessConfiguration => witness is not null;

    public static HttpFreshnessWitness? CreateWitness() =>
        witness is { } configuration ? new HttpFreshnessWitness(configuration.Origin, configuration.Key) : null;

    private static (Uri Origin, byte[] Key)? ReadWitness()
    {
        var metadata = typeof(AccountServiceConfiguration).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        string? address = metadata.SingleOrDefault(a => a.Key == "YinwyrWitnessOrigin")?.Value;
        string? key = metadata.SingleOrDefault(a => a.Key == "YinwyrWitnessPublicKey")?.Value;
        if (string.IsNullOrEmpty(address) && string.IsNullOrEmpty(key)) return null;
        if (Origin is null || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Port != 443 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.IsLoopback ||
            Uri.CheckHostName(uri.IdnHost) != UriHostNameType.Dns ||
            uri.IdnHost.EndsWith(".example", StringComparison.OrdinalIgnoreCase) ||
            uri.IdnHost.Equals(Origin.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            address != uri.GetLeftPart(UriPartial.Authority) || key is null)
            throw new InvalidOperationException("Invalid configured witness origin.");
        byte[] publicKey = Convert.FromBase64String(key);
        if (publicKey.Length != SignaturePrimitives.MlDsa44PublicKeySize ||
            publicKey.All(b => b == 0) || Convert.ToBase64String(publicKey) != key)
            throw new InvalidOperationException("Invalid configured witness key.");
        // Different hostnames do not establish different operators. The build
        // owner must verify independence before enabling the release gates.
        return (uri, publicKey);
    }

    private static string? ReadAndroidOrigin()
    {
        string? value = typeof(AccountServiceConfiguration).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "YinwyrAndroidSigningCertificateHash")?.Value;
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (value.Length != 43 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_') ||
            !"AEIMQUYcgkosw048".Contains(value[^1]))
            throw new InvalidOperationException("Invalid configured Android signing certificate hash.");
        return "android:apk-key-hash:" + value;
    }

    private static Uri? ReadOrigin()
    {
        string? value = typeof(AccountServiceConfiguration).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == "YinwyrServiceOrigin")?.Value;
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 ||
            uri.Port != 443 || uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || Uri.CheckHostName(uri.IdnHost) != UriHostNameType.Dns ||
            uri.IdnHost.EndsWith(".example", StringComparison.OrdinalIgnoreCase) ||
            uri.IsLoopback || value != uri.GetLeftPart(UriPartial.Authority))
            throw new InvalidOperationException("Invalid configured YINWYR service origin.");
        return uri;
    }
}
