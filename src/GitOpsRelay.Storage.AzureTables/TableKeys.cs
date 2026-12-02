using System.Security.Cryptography;
using System.Text;

namespace GitOpsRelay.Storage.AzureTables;

internal static class TableKeys
{
    /// <summary>
    /// Table keys can't contain '/', '#', '?' or control characters, which repository IDs and ref
    /// names can; a SHA-256 hex digest is a safe, fixed-length key. The original value is stored in a column.
    /// </summary>
    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
