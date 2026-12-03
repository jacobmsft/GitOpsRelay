using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GitOpsRelay.Contracts;

namespace GitOpsRelay.Providers.GitHub;

/// <summary>A GitHub delivery reduced to what the relay needs, independent of HTTP and storage.</summary>
public abstract record GitHubEvent(string RepositoryCloneUrl);

/// <summary>
/// A push: GitHub reports both commits. An all-zero commit means the ref was created or deleted.
/// <paramref name="DefaultBranch"/> is the repository's default branch as a full ref, when the payload names it.
/// </summary>
public sealed record GitHubPushEvent(string RepositoryCloneUrl, string Ref, string RefType, string Before, string After,
    bool? Forced, string? DefaultBranch = null) : GitHubEvent(RepositoryCloneUrl);

/// <summary>A branch or tag was created or deleted. GitHub doesn't include the commit; read it from Git.</summary>
public sealed record GitHubRefEvent(string RepositoryCloneUrl, string Ref) : GitHubEvent(RepositoryCloneUrl);

/// <summary>A pull request changed state; <see cref="SignalType"/> is one of the <c>pr.*</c> signal types.</summary>
public sealed record GitHubPullRequestEvent(string RepositoryCloneUrl, string SignalType, PullRequestInfo PullRequest)
    : GitHubEvent(RepositoryCloneUrl);

/// <summary>
/// Translates GitHub webhook payloads into <see cref="GitHubEvent"/>s. Verify the signature first
/// (<see cref="GitHubWebhookSignature"/>); this class only interprets the JSON.
/// </summary>
public static class GitHubWebhookParser
{
    /// <summary>Events the relay accepts. <c>ping</c> needs no action.</summary>
    public static IReadOnlySet<string> SupportedEvents { get; } =
        new HashSet<string>(StringComparer.Ordinal) { "ping", "push", "create", "delete", "pull_request" };

    /// <summary>
    /// Returns null when the delivery needs no action: <c>ping</c>, or a pull request action that doesn't
    /// change its state (labels, reviews, edits to a closed PR). Throws <see cref="FormatException"/> for an
    /// unsupported event or a payload missing required fields.
    /// </summary>
    public static GitHubEvent? Parse(string eventName, ReadOnlySpan<byte> body)
    {
        if (!SupportedEvents.Contains(eventName))
            throw new FormatException("Supported events: " + string.Join(", ", SupportedEvents) + ".");
        if (eventName == "ping") return null;

        Payload payload;
        try { payload = JsonSerializer.Deserialize<Payload>(body) ?? throw new FormatException("Empty payload."); }
        catch (JsonException) { throw new FormatException("Malformed JSON."); }
        if (payload.Repository?.CloneUrl is not { Length: > 0 } cloneUrl) throw new FormatException("Missing repository.");

        return eventName switch
        {
            "push" => Push(payload, cloneUrl),
            "pull_request" => PullRequest(payload, cloneUrl),
            _ => RefChanged(payload, cloneUrl)
        };
    }

    private static GitHubPushEvent Push(Payload push, string cloneUrl)
    {
        if (string.IsNullOrWhiteSpace(push.Ref) || string.IsNullOrWhiteSpace(push.Before) || string.IsNullOrWhiteSpace(push.After))
            throw new FormatException("Missing required push fields.");
        var refType = GitRefTypes.Of(push.Ref) ?? throw new FormatException("Only branch and tag pushes are supported.");
        var defaultBranch = push.Repository?.DefaultBranch is { Length: > 0 } name ? GitRefTypes.BranchPrefix + name : null;
        return new(cloneUrl, push.Ref, refType, push.Before, push.After, push.Forced, defaultBranch);
    }

    // create/delete carry a short ref name ("feature") and ref_type, not the full ref.
    private static GitHubRefEvent RefChanged(Payload payload, string cloneUrl)
    {
        var prefix = payload.RefType switch { "branch" => GitRefTypes.BranchPrefix, "tag" => GitRefTypes.TagPrefix, _ => null };
        if (prefix is null || string.IsNullOrWhiteSpace(payload.Ref)) throw new FormatException("Missing ref or ref_type.");
        return new(cloneUrl, payload.Ref.StartsWith(prefix, StringComparison.Ordinal) ? payload.Ref : prefix + payload.Ref);
    }

    private static GitHubPullRequestEvent? PullRequest(Payload payload, string cloneUrl)
    {
        if (payload.PullRequest is not { Head.Ref: { } source, Head.Sha: { } head, Base.Ref: { } target } pr)
            throw new FormatException("Missing pull request fields.");
        var merged = pr.Merged == true;
        var type = payload.Action switch
        {
            "opened" or "reopened" => GitSignalTypes.PullRequestOpened,
            "synchronize" or "edited" or "ready_for_review" or "converted_to_draft" => GitSignalTypes.PullRequestUpdated,
            "closed" => merged ? GitSignalTypes.PullRequestMerged : GitSignalTypes.PullRequestClosed,
            _ => null
        };
        var status = merged ? "merged" : pr.State;
        if (type is null || type is GitSignalTypes.PullRequestOpened or GitSignalTypes.PullRequestUpdated && status != "open")
            return null;
        return new(cloneUrl, type, new PullRequestInfo
        {
            Id = pr.Id.ToString(CultureInfo.InvariantCulture),
            Number = pr.Number,
            Title = pr.Title ?? "",
            Status = status!,
            IsDraft = pr.Draft == true,
            SourceRef = source,
            TargetRef = target,
            HeadSha = head,
            // On an open PR, merge_commit_sha is a test merge that GitHub recomputes on its own.
            MergeCommitSha = merged ? pr.MergeCommitSha : null
        });
    }

    private sealed record Repo(
        [property: JsonPropertyName("clone_url")] string? CloneUrl,
        [property: JsonPropertyName("default_branch")] string? DefaultBranch);

    private sealed record Branch(
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("sha")] string? Sha);

    private sealed record PullRequestPayload(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("number")] int Number,
        [property: JsonPropertyName("title")] string? Title,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("merged")] bool? Merged,
        [property: JsonPropertyName("merge_commit_sha")] string? MergeCommitSha,
        [property: JsonPropertyName("head")] Branch? Head,
        [property: JsonPropertyName("base")] Branch? Base);

    private sealed record Payload(
        [property: JsonPropertyName("repository")] Repo? Repository,
        [property: JsonPropertyName("ref")] string? Ref,
        [property: JsonPropertyName("before")] string? Before,
        [property: JsonPropertyName("after")] string? After,
        [property: JsonPropertyName("forced")] bool? Forced,
        [property: JsonPropertyName("ref_type")] string? RefType,
        [property: JsonPropertyName("action")] string? Action,
        [property: JsonPropertyName("pull_request")] PullRequestPayload? PullRequest);
}
