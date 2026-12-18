using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Sealing;
using Xunit;

namespace Delta.Tests;

/// <summary>
/// The website's seal-core.js (WebCrypto, run under Node) and .NET's SealFormat read each other: a browser opens what a
/// workspace sealed in .NET, and .NET accepts the browser's keys, approvals, registrations and recovery key. Needs Node on
/// the PATH; without it there's nothing to run.
/// </summary>
public sealed class SealingInteropTests
{
    private static string? RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    [Fact]
    public void TheWebsiteAndDotNetReadEachOther()
    {
        var core = RepoFile(Path.Combine("delta", "Delta.Agent", "wwwroot", "js", "seal-core.js"));
        var script = RepoFile(Path.Combine("delta", "Delta.Tests", "js", "seal-interop.mjs"));
        Assert.NotNull(core);
        Assert.NotNull(script);

        using var workspace = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var wsPub = SealFormat.B64u(workspace.ExportSubjectPublicKeyInfo());
        using var wsAgree = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var wsAgreePub = SealFormat.B64u(wsAgree.ExportSubjectPublicKeyInfo());
        var wsAgreeSig = SealFormat.B64u(workspace.SignData(SealFormat.WorkspaceAgreeStatement("work", wsAgreePub), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        using var browser = new SealingTests.TestDevice("Browser");
        using var phone = new SealingTests.TestDevice("Phone");
        var (ownerPub, recovery, owner) = SealFormat.NewOwner();
        using var _ = owner;

        const string text = """{"title":"Design review","body":"Three things are yours. ünïcödé ✓"}""";
        var envelope = SealFormat.Seal("work:M4", "work", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), Encoding.UTF8.GetBytes(text),
            [(browser.KeyId, browser.AgreePub), (phone.KeyId, phone.AgreePub)],
            data => workspace.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var at = "2026-12-14T00:00:00.0000000Z";
        var matchKey = RandomNumberGenerator.GetBytes(32);
        var phoneEntry = phone.Entry(new KeySignature(SealFormat.Owner, at,
            SealFormat.SignWith(owner, SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner))));
        var browserEntry = browser.Entry(phone.Approve(browser.Entry()));
        using var stranger = new SealingTests.TestDevice("Stranger");
        var strangerEntry = stranger.Entry(stranger.Approve(stranger.Entry()));  // approved by itself only

        var dir = Path.Combine(Path.GetTempPath(), "delta-interop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var input = Path.Combine(dir, "in.json");
            var output = Path.Combine(dir, "out.json");
            var camel = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            File.WriteAllText(input, JsonSerializer.Serialize(new
            {
                envelope,
                wsPub,
                keyId = browser.KeyId,
                agreePkcs8 = SealFormat.B64u(browser.AgreeKey.ExportPkcs8PrivateKey()),
                ownerPub,
                recovery,
                keys = new[] { phoneEntry, browserEntry, strangerEntry },
                inboundWs = new { name = "work", signPub = wsPub, agreePub = wsAgreePub, agreeSig = wsAgreeSig },
                matchKey = SealFormat.B64u(matchKey),
                matchRecipients = new[] { new { keyId = phone.KeyId, agreePub = phone.AgreePub }, new { keyId = browser.KeyId, agreePub = browser.AgreePub } },
            }, camel));

            ProcessStartInfo start;
            try
            {
                start = new ProcessStartInfo("node", [script!, core!, input, output]) { RedirectStandardError = true, RedirectStandardOutput = true };
                using var probe = Process.Start(new ProcessStartInfo("node", "--version") { RedirectStandardOutput = true });
                probe!.WaitForExit();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return;  // no Node here
            }
            using (var node = Process.Start(start)!)
            {
                var errors = node.StandardError.ReadToEnd();
                node.WaitForExit(60_000);
                Assert.True(node.ExitCode == 0, errors);
            }

            var result = JsonNode.Parse(File.ReadAllText(output))!;
            Assert.Equal(text, (string?)result["opened"]);
            Assert.False((bool)result["tamperedOpened"]!);
            Assert.Equal(new[] { phone.KeyId, browser.KeyId }.Order(), result["validIds"]!.AsArray().Select(n => (string)n!).Order());
            Assert.True((bool)result["csRecoveryOk"]!);
            Assert.False((bool)result["csRecoveryTypoOk"]!);
            Assert.Equal(SealFormat.OwnerFingerprint(ownerPub), (string?)result["ownerFingerprint"]);
            // The owner check a browser adds to a workspace's pairing code is the one the workspace works out, and so is the
            // version it gives the settings it signs.
            Assert.Equal(SealFormat.OwnerCheck(ownerPub, "work"), (string?)result["ownerCheck"]);
            var epoch = DateTimeOffset.FromUnixTimeSeconds(1000);
            Assert.Equal(new[] { SealFormat.NextSettingsVersion(5, epoch), SealFormat.NextSettingsVersion(2000, epoch), SealFormat.NextSettingsVersion(0, epoch) },
                result["nextVersions"]!.AsArray().Select(n => (long)n!));

            // What the website makes, as .NET sees it.
            var js = result["jsDevice"]!;
            var (agreePub, signPub) = ((string)js["agreePub"]!, (string)js["signPub"]!);
            Assert.Equal(SealFormat.KeyId(agreePub, signPub), (string?)js["keyId"]);
            Assert.Equal(SealFormat.Fingerprint(agreePub, signPub), (string?)js["fingerprint"]);

            var jsOwnerPub = (string)result["jsOwner"]!["ownerPub"]!;
            using var back = SealFormat.FromRecovery((string)result["jsOwner"]!["recovery"]!, jsOwnerPub);
            Assert.NotNull(back);

            var approval = result["approval"].Deserialize<KeySignature>(camel)!;
            var entry = new DirectoryKey((string)js["keyId"]!, "Node", agreePub, signPub, approval, null);
            Assert.Single(SealFormat.ValidKeys([entry], jsOwnerPub));

            var register = result["register"]!;
            Assert.True(SealFormat.Verify(signPub, SealFormat.RegisterStatement((string)js["keyId"]!, 5, (string)register["at"]!), (string)register["proof"]!));

            // A request for Delta Host the browser signed: Host takes it as signed by that (approved) device.
            var host = result["host"]!;
            var hostSignature = host["signature"].Deserialize<KeySignature>(camel)!;
            Assert.Equal((string)js["keyId"]!, Delta.Host.HostRequest.Signer((string)host["json"]!, hostSignature, [entry], jsOwnerPub));
            Assert.Null(Delta.Host.HostRequest.Signer(((string)host["json"]!).Replace("create", "remove"), hostSignature, [entry], jsOwnerPub));

            // A note the browser sealed for a workspace: only the workspace opens it, and only as signed by that device.
            Assert.True((bool)result["agreeOk"]!);
            Assert.False((bool)result["agreeForged"]!);
            var inbound = result["inbound"].Deserialize<InboundEnvelope>()!;
            var receiving = new ReceivingKey(wsAgree, SealFormat.WorkspaceKeyId("work"));
            var content = SealFormat.OpenInbound(inbound, signPub, receiving);
            Assert.NotNull(content);
            var note = JsonNode.Parse(content)!;
            Assert.Equal("Board meeting ✓", (string?)note["title"]);
            var file = SealFormat.DecryptInboundFile(inbound.Ref, SealFormat.FromB64u((string)note["fileKey"]!), SealFormat.FromB64u((string)note["fileNonce"]!),
                SealFormat.FromB64u((string)result["inboundFile"]!));
            Assert.Equal("WEBVTT\n\nPat: the budget passed", Encoding.UTF8.GetString(file!));
            Assert.Null(SealFormat.DecryptInboundFile(inbound.Ref + "x", SealFormat.FromB64u((string)note["fileKey"]!),
                SealFormat.FromB64u((string)note["fileNonce"]!), SealFormat.FromB64u((string)result["inboundFile"]!)));
            Assert.Null(SealFormat.OpenInbound(inbound, phone.SignPub, receiving));  // not signed by that device
            Assert.Null(SealFormat.OpenInbound(inbound with { Created = "2020-01-01T00:00:00.0000000Z" }, signPub, receiving));

            // The match key the browser sealed for every device: the phone opens it, and both agree on its id.
            var match = result["match"]!;
            var matchEnvelope = match["envelope"].Deserialize<SealedEnvelope>()!;
            Assert.Equal(matchKey, SealFormat.Open(matchEnvelope, signPub, phone));
            Assert.Equal(matchKey, SealFormat.Open(matchEnvelope, signPub, browser));
            Assert.Null(SealFormat.Open(matchEnvelope, signPub, stranger));
            Assert.Null(SealFormat.Open(matchEnvelope with { Workspace = "work" }, signPub, phone));
            Assert.Equal(SealFormat.MatchKeyId(matchKey), (string?)match["id"]);

            // A browser-made device can open what .NET seals for it (the ephemeral-key path the other way round is the
            // same code: the browser only ever opens).
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

/// <summary>A workspace's receiving key, as the workspace holds it.</summary>
internal sealed class ReceivingKey(ECDiffieHellman key, string keyId) : IDeviceKey
{
    public string KeyId => keyId;

    public byte[] Agree(byte[] peerSpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
        return key.DeriveRawSecretAgreement(peer.PublicKey);
    }

    public byte[] Sign(byte[] data) => throw new NotSupportedException();
}
