using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;

namespace GitOpsRelay.Polling.Git;

public sealed class GitHttpRefReader(HttpClient client) : IGitRefReader
{
    private const string MediaType = "application/x-git-upload-pack-advertisement";
    private const string HeadSymref = "symref=HEAD:";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public async Task<GitRemoteRefs> ReadAsync(string repository, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(repository, UriKind.Absolute, out var remote)
            || remote.Scheme is not ("https" or "http") || remote.UserInfo.Length != 0
            || remote.Query.Length != 0 || remote.Fragment.Length != 0)
        {
            throw new ArgumentException("Expected an HTTP(S) repository URL without credentials, query, or fragment.", nameof(repository));
        }

        var uri = new Uri(remote.AbsoluteUri.TrimEnd('/') + "/info/refs?service=git-upload-pack");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaType));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, MediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Expected a complete Git smart HTTP advertisement.");
        }

        using var stream = new BufferedStream(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        var header = new byte[4];
        async ValueTask<string?> PacketAsync()
        {
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            if (!int.TryParse(Encoding.ASCII.GetString(header), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var size) || (size != 0 && size is < 5 or > 65520))
            {
                throw new InvalidDataException("Invalid Git packet length.");
            }
            if (size == 0) return null;
            var bytes = new byte[size - 4];
            await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            return Utf8.GetString(bytes).TrimEnd('\n');
        }

        if (await PacketAsync() != "# service=git-upload-pack" || await PacketAsync() is not null)
            throw new InvalidDataException("Invalid Git service announcement.");

        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        string? defaultBranch = null;
        var first = true;
        while (await PacketAsync() is { } packet)
        {
            // In protocol v0 the first advertised ref may carry a NUL and server capabilities.
            var nul = packet.IndexOf('\0');
            if (first && nul >= 0)
            {
                defaultBranch = DefaultBranchFrom(packet[(nul + 1)..]);
                packet = packet[..nul];
            }
            var space = packet.IndexOf(' ');
            if (space <= 0 || space == packet.Length - 1 || packet[(space + 1)..].Any(c => c <= ' '))
                throw new InvalidDataException("Invalid Git ref advertisement.");
            var oid = GitSignalNormalizer.NormalizeObjectId(packet[..space]);
            var name = packet[(space + 1)..];
            if (oid is null && !(first && name == "capabilities^{}"))
                throw new InvalidDataException("Unexpected zero Git object ID.");
            first = false;
            if (oid is not null && !name.EndsWith("^{}", StringComparison.Ordinal) && GitRefTypes.Of(name) is not null
                && !refs.TryAdd(name, oid))
                throw new InvalidDataException("Duplicate Git ref advertisement.");
        }
        return new(refs, defaultBranch);
    }

    // The capabilities name the default branch as "symref=HEAD:refs/heads/main".
    private static string? DefaultBranchFrom(string capabilities) =>
        capabilities.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(capability => capability.StartsWith(HeadSymref, StringComparison.Ordinal))
            .Select(capability => capability[HeadSymref.Length..])
            .FirstOrDefault(target => GitRefTypes.Of(target) == "branch");
}
