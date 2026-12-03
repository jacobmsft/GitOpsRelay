using System.Diagnostics;
using System.Text;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;

namespace GitOpsRelay.Polling.Git;

public sealed class GitCliRefReader : IGitRefReader
{
    private const string SymrefPrefix = "ref: ";

    public async Task<GitRemoteRefs> ReadAsync(string repository, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            // --symref adds "ref: refs/heads/main<TAB>HEAD", naming the default branch.
            ArgumentList = { "ls-remote", "--symref", "--", repository, "HEAD", "refs/heads/*", "refs/tags/*" }
        };
        startInfo.Environment["GIT_ALLOW_PROTOCOL"] = "file:ssh";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(startInfo)
            ?? throw new IOException("Unable to start git ls-remote.");
        try
        {
            // Drain both streams; stderr can contain repository credentials.
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new IOException($"git ls-remote failed (exit code {process.ExitCode}).");
            }

            var refs = new Dictionary<string, string>(StringComparer.Ordinal);
            string? defaultBranch = null;
            using var lines = new StringReader(await output.ConfigureAwait(false));
            while (lines.ReadLine() is { } line)
            {
                var separator = line.IndexOf('\t');
                if (separator <= 0 || separator == line.Length - 1 || line.LastIndexOf('\t') != separator)
                {
                    throw new InvalidDataException("Malformed Git ref advertisement.");
                }

                var name = line[(separator + 1)..];
                if (line.StartsWith(SymrefPrefix, StringComparison.Ordinal))
                {
                    var target = line[SymrefPrefix.Length..separator];
                    if (name == "HEAD" && GitRefTypes.Of(target) == "branch") defaultBranch = target;
                    continue;
                }

                // Skip HEAD itself, peeled tags (v1^{}) and other refs the HEAD pattern matches, such as
                // refs/remotes/origin/HEAD in a non-bare repository.
                if (name.EndsWith("^{}", StringComparison.Ordinal) || GitRefTypes.Of(name) is null)
                {
                    continue;
                }

                var oid = GitSignalNormalizer.NormalizeObjectId(line[..separator]);
                if (oid is null || !refs.TryAdd(name, oid))
                {
                    throw new InvalidDataException("Invalid or duplicate advertised ref.");
                }
            }
            return new(refs, defaultBranch);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }
}
