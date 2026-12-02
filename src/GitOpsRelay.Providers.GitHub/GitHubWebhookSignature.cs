using System.Security.Cryptography;

namespace GitOpsRelay.Providers.GitHub;

public static class GitHubWebhookSignature
{
    public static bool Verify(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> rawBody, string? signature)
    {
        if (secret.IsEmpty) throw new ArgumentException("A webhook signing secret is required.", nameof(secret));
        const string prefix = "sha256=";
        if (signature is null || signature.Length != prefix.Length + 64
            || !signature.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        Span<byte> supplied = stackalloc byte[32];
        if (Convert.FromHexString(signature.AsSpan(prefix.Length), supplied, out _, out var written)
            != System.Buffers.OperationStatus.Done || written != supplied.Length)
            return false;
        Span<byte> calculated = stackalloc byte[32];
        HMACSHA256.HashData(secret, rawBody, calculated);
        return CryptographicOperations.FixedTimeEquals(calculated, supplied);
    }
}
