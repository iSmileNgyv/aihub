using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace AiHub.Modules.Runners.Crypto;

/// <summary>Ed25519 (pure) with standard padded Base64 keys and signatures, as required by runner PROTOCOL.md.</summary>
internal static class Ed25519
{
    public const int KeyLength = 32;

    public static (string PrivateKey, string PublicKey) Generate()
    {
        var seed = new byte[KeyLength];
        new SecureRandom().NextBytes(seed);
        var publicKey = new Ed25519PrivateKeyParameters(seed).GeneratePublicKey().GetEncoded();
        return (Convert.ToBase64String(seed), Convert.ToBase64String(publicKey));
    }

    public static string Sign(string privateKey, byte[] payload)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(Convert.FromBase64String(privateKey)));
        signer.BlockUpdate(payload, 0, payload.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    public static bool Verify(string publicKey, byte[] payload, string signature)
    {
        try
        {
            var key = Convert.FromBase64String(publicKey);
            var sig = Convert.FromBase64String(signature);
            if (key.Length != KeyLength || sig.Length != 64)
            {
                return false;
            }

            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(key));
            verifier.BlockUpdate(payload, 0, payload.Length);
            return verifier.VerifySignature(sig);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool IsValidPublicKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(value).Length == KeyLength;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
