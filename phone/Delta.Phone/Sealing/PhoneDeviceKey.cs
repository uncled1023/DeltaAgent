using Delta.Sealing;
#if ANDROID
using Android.Security.Keystore;
using Java.Security;
using Java.Security.Spec;
using Javax.Crypto;
#endif

namespace Delta.Phone.Sealing;

/// <summary>
/// This phone's sealing keys (docs/sealing.md), in the Android Keystore: an ECDH P-256 key that opens workspace content and
/// an ECDSA P-256 key that signs approvals. The private keys never leave the Keystore (hardware-backed where the phone has
/// it); not even this app can read them. Key agreement in the Keystore needs Android 12 (API 31).
/// </summary>
public sealed class PhoneDeviceKey : IDeviceKey
{
    private const string AgreeName = "delta-seal-agree";
    private const string SignName = "delta-seal-sign";

    /// <summary>
    /// The keys' names before they were in kebab case. A key can't leave the Keystore or be renamed, and new ones would have
    /// to be approved again on every workspace, so a phone that made its keys under these names keeps using them.
    /// </summary>
    private const string OldAgreeName = "delta_seal_agree";
    private const string OldSignName = "delta_seal_sign";

    private static string AgreeAlias = AgreeName;
    private static string SignAlias = SignName;

    public string AgreePub { get; }
    public string SignPub { get; }
    public string KeyId { get; }

    private PhoneDeviceKey(string agreePub, string signPub)
    {
        AgreePub = agreePub;
        SignPub = signPub;
        KeyId = SealFormat.KeyId(agreePub, signPub);
    }

    [System.Runtime.Versioning.SupportedOSPlatformGuard("android31.0")]
    public static bool Supported => OperatingSystem.IsAndroidVersionAtLeast(31);

    private static PhoneDeviceKey? _current;

    /// <summary>The phone's keys, made the first time.</summary>
    public static PhoneDeviceKey Get()
    {
#if ANDROID
        if (!Supported)
        {
            throw new PlatformNotSupportedException("Workspace content needs Android 12 or later on the phone.");
        }
        if (_current is not null)
        {
            return _current;
        }
        var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        (AgreeAlias, SignAlias) = store.ContainsAlias(OldAgreeName) && store.ContainsAlias(OldSignName)
            ? (OldAgreeName, OldSignName) : (AgreeName, SignName);
        if (!store.ContainsAlias(AgreeAlias) || !store.ContainsAlias(SignAlias))
        {
            store.DeleteEntry(AgreeAlias);
            store.DeleteEntry(SignAlias);
            Generate(AgreeAlias, KeyStorePurpose.AgreeKey, digests: false);
            Generate(SignAlias, KeyStorePurpose.Sign | KeyStorePurpose.Verify, digests: true);
        }
        var agree = store.GetCertificate(AgreeAlias)!.PublicKey!.GetEncoded()!;
        var sign = store.GetCertificate(SignAlias)!.PublicKey!.GetEncoded()!;
        return _current = new PhoneDeviceKey(SealFormat.B64u(agree), SealFormat.B64u(sign));
#else
        throw new PlatformNotSupportedException();
#endif
    }

#if ANDROID
    [System.Runtime.Versioning.SupportedOSPlatform("android31.0")]
    private static void Generate(string alias, KeyStorePurpose purpose, bool digests)
    {
        var builder = new KeyGenParameterSpec.Builder(alias, purpose).SetAlgorithmParameterSpec(new ECGenParameterSpec("secp256r1"))!;
        if (digests)
        {
            builder = builder.SetDigests(KeyProperties.DigestSha256)!;
        }
        var generator = KeyPairGenerator.GetInstance(KeyProperties.KeyAlgorithmEc, "AndroidKeyStore")!;
        generator.Initialize(builder.Build()!);
        generator.GenerateKeyPair();
    }

    private static IPrivateKey Private(string alias)
    {
        var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        // A C# cast doesn't work on a Java object handed back as another interface: JavaCast asks Java.
        return Android.Runtime.Extensions.JavaCast<IPrivateKey>(store.GetKey(alias, null))!;
    }
#endif

    public byte[] Agree(byte[] peerSpki)
    {
#if ANDROID
        var peer = KeyFactory.GetInstance("EC")!.GeneratePublic(new X509EncodedKeySpec(peerSpki))!;
        var agreement = KeyAgreement.GetInstance("ECDH", "AndroidKeyStore")!;
        agreement.Init(Private(AgreeAlias));
        agreement.DoPhase(peer, true);
        return agreement.GenerateSecret()!;
#else
        throw new PlatformNotSupportedException();
#endif
    }

    public byte[] Sign(byte[] data)
    {
#if ANDROID
        var signature = Java.Security.Signature.GetInstance("SHA256withECDSA")!;
        signature.InitSign(Private(SignAlias));
        signature.Update(data);
        return SealFormat.DerToP1363(signature.Sign()!);  // Android signs as DER; statements use r‖s
#else
        throw new PlatformNotSupportedException();
#endif
    }

    /// <summary>Removes the keys (a new pair is made next time, and has to be approved again).</summary>
    public static void Forget()
    {
#if ANDROID
        var store = KeyStore.GetInstance("AndroidKeyStore")!;
        store.Load(null);
        foreach (var alias in new[] { AgreeName, SignName, OldAgreeName, OldSignName })
        {
            store.DeleteEntry(alias);
        }
        (AgreeAlias, SignAlias) = (AgreeName, SignName);
#endif
        _current = null;
    }
}
