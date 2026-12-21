namespace Delta.Updates;

/// <summary>
/// The builds Delta hands its devices (docs/updates.md), in <c>updates</c> in Delta's folder: per component, a folder per
/// version with the file, its manifest and the manifest's signature. The key that signs them is in <c>updates-private</c>,
/// which only Administrators and SYSTEM may read (install-service.ps1), so the Delta service, the part the internet reaches,
/// can hand builds out but can't make one. Each install makes its own key.
/// </summary>
public sealed class UpdateStore(string dataDirectory)
{
    public string Folder => Path.Combine(dataDirectory, "updates");
    public string PrivateFolder => Path.Combine(dataDirectory, "updates-private");
    private string KeyFile => Path.Combine(PrivateFolder, "update.key");
    private string PublicFile => Path.Combine(Folder, "update.pub");

    /// <summary>The key's public half (base64), or null before the install made one.</summary>
    public string? PublicKey => File.Exists(PublicFile) ? File.ReadAllText(PublicFile).Trim() : null;

    /// <summary>Makes the key if there's none (the install, as an administrator). True when it made one.</summary>
    public bool Init()
    {
        if (File.Exists(KeyFile))
        {
            if (PublicKey is null)
            {
                throw new InvalidOperationException($"{PublicFile} is missing but the key is there: restore it from a backup (a new key would make every device refuse updates until it's paired again).");
            }
            return false;
        }
        Directory.CreateDirectory(PrivateFolder);
        Directory.CreateDirectory(Folder);
        var (privateKey, publicKey) = UpdateKey.Create();
        File.WriteAllText(KeyFile, privateKey);
        File.WriteAllText(PublicFile, publicKey);
        return true;
    }

    /// <summary>Signs a build and puts it where devices get it. Refused unless it's newer than the newest published.</summary>
    public UpdateManifest Publish(string component, string file, string version, DateTimeOffset now)
    {
        if (!UpdateManifest.Components.Contains(component))
        {
            throw new ArgumentException($"Which: {string.Join(", ", UpdateManifest.Components)}.");
        }
        if (!System.Version.TryParse(version, out _))
        {
            throw new ArgumentException($"{version} isn't a version (1.0.4).");
        }
        if (!File.Exists(KeyFile))
        {
            throw new InvalidOperationException("No update key here: run install-service.ps1 (as an administrator) first.");
        }
        if (Latest(component) is { } latest && UpdateManifest.Parse(latest.Manifest)!.Version is var have
            && !new UpdateManifest(component, version, "", 0, "", now).NewerThan(have))
        {
            throw new InvalidOperationException($"{component} {have} is published already: a build needs a newer version than that.");
        }
        var name = Path.GetFileName(file);
        var folder = Path.Combine(Folder, component, version);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, name);
        File.Copy(file, target, overwrite: true);
        string sha;
        using (var stream = File.OpenRead(target))
        {
            sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        }
        var manifest = new UpdateManifest(component, version, name, new FileInfo(target).Length, sha, now);
        var text = manifest.ToJson();
        File.WriteAllText(Path.Combine(folder, "manifest.json"), text);
        File.WriteAllText(Path.Combine(folder, "manifest.sig"), UpdateKey.Sign(text, File.ReadAllText(KeyFile).Trim()));
        // Only the last few are kept.
        foreach (var old in Versions(component).Skip(3))
        {
            Directory.Delete(Path.Combine(Folder, component, old.ToString()), recursive: true);
        }
        return manifest;
    }

    /// <summary>The newest published build: its manifest's text, its signature, and the file.</summary>
    public (string Manifest, string Signature, string File)? Latest(string component)
    {
        foreach (var version in Versions(component))
        {
            var folder = Path.Combine(Folder, component, version.ToString());
            var manifest = Path.Combine(folder, "manifest.json");
            var signature = Path.Combine(folder, "manifest.sig");
            if (File.Exists(manifest) && File.Exists(signature) && UpdateManifest.Parse(File.ReadAllText(manifest)) is { } m
                && File.Exists(Path.Combine(folder, m.File)))
            {
                return (File.ReadAllText(manifest), File.ReadAllText(signature).Trim(), Path.Combine(folder, m.File));
            }
        }
        return null;
    }

    /// <summary>The newest published version string for <paramref name="component"/>, or null if none is published.</summary>
    public string? LatestVersion(string component) =>
        Latest(component) is { } latest ? UpdateManifest.Parse(latest.Manifest)?.Version : null;

    /// <summary>Metadata for all currently published components (for the Web UI download buttons).</summary>
    public IReadOnlyList<UpdateManifest> Available()
    {
        var list = new List<UpdateManifest>();
        foreach (var component in UpdateManifest.Components)
        {
            if (Latest(component) is { } latest && UpdateManifest.Parse(latest.Manifest) is { } m)
            {
                list.Add(m);
            }
        }
        return list;
    }

    private IEnumerable<Version> Versions(string component)
    {
        var dir = Path.Combine(Folder, component);
        return !Directory.Exists(dir) ? [] : Directory.EnumerateDirectories(dir).Select(d => System.Version.TryParse(Path.GetFileName(d), out var v) ? v : null)
            .OfType<Version>().OrderByDescending(v => v).ToList();
    }
}
