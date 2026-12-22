using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Updates;

/// <summary>
/// One published build of something Delta keeps up to date (docs/updates.md): the desktop app, the workspace for another
/// computer, the phone app. Signed with the key Delta's install made for itself, which only an administrator on Delta's
/// server can use (never the Delta service): a device takes a build only when its manifest is signed with the key it
/// remembered when it paired, the file is the one the manifest names (its SHA-256), and the version is newer than its own.
/// This file is shared, as is, by Delta, the desktop app and the phone app.
/// </summary>
public sealed record UpdateManifest(string Component, string Version, string File, long Size, string Sha256, DateTimeOffset Published)
{
    /// <summary>What can be updated: the desktop app (Delta.exe), the workspace for another computer, the phone app.</summary>
    public static readonly string[] Components = ["desktop", "workspace", "phone", "setup"];

    public string ToJson() => new JsonObject
    {
        ["component"] = Component, ["version"] = Version, ["file"] = File, ["size"] = Size, ["sha256"] = Sha256,
        ["published"] = Published.ToString("o"),
    }.ToJsonString();

    public static UpdateManifest? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject o && (string?)o["component"] is { } component && (string?)o["version"] is { } version
                && System.Version.TryParse(version, out _) && (string?)o["file"] is { } file && (long?)o["size"] is { } size
                && (string?)o["sha256"] is { Length: 64 } sha && DateTimeOffset.TryParse((string?)o["published"], out var published)
                ? new UpdateManifest(component, version, file, size, sha.ToLowerInvariant(), published) : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether this is newer than <paramref name="have"/> ("1.0.4").</summary>
    public bool NewerThan(string have) =>
        System.Version.TryParse(Version, out var v) && (!System.Version.TryParse(have, out var h) || Normal(v) > Normal(h));

    private static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    /// <summary>
    /// The manifest Delta served (its exact text and signature), if it's signed with <paramref name="publicKey"/> (base64
    /// SubjectPublicKeyInfo, P-256) and is for <paramref name="component"/>; else null with why.
    /// </summary>
    public static UpdateManifest? Verify(string text, string signature, string publicKey, string component, out string? why)
    {
        why = null;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            if (!key.VerifyData(Encoding.UTF8.GetBytes(text), Convert.FromBase64String(signature), HashAlgorithmName.SHA256))
            {
                why = "Its signature isn't Delta's update key.";
                return null;
            }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            why = "Its signature can't be read.";
            return null;
        }
        if (Parse(text) is not { } manifest || manifest.Component != component)
        {
            why = "It isn't a build of this.";
            return null;
        }
        return manifest;
    }

    /// <summary>Whether the file downloaded is the one the manifest names.</summary>
    public bool Matches(string path)
    {
        using var stream = System.IO.File.OpenRead(path);
        return stream.Length == Size && Convert.ToHexStringLower(SHA256.HashData(stream)) == Sha256;
    }
}

/// <summary>Delta's update key: made once by its install, used by an administrator to sign what's published.</summary>
public static class UpdateKey
{
    /// <summary>A new key: the private part (PKCS#8) and the public part (SubjectPublicKeyInfo), both base64.</summary>
    public static (string Private, string Public) Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(key.ExportPkcs8PrivateKey()), Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));
    }

    public static string Sign(string text, string privateKey)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey), out _);
        return Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256));
    }
}
