using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Azure;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Core.State;
using GitOpsRelay.Polling.Git;
using GitOpsRelay.Providers.GitHub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;

namespace GitOpsRelay.Server;

/// <summary>
/// HTTP endpoint for GitHub deliveries. It verifies the signature, lets <see cref="GitHubWebhookParser"/>
/// interpret the payload, and sends each change through the same publish-then-save path as polling, so a
/// change reported by more than one delivery (or by polling) is published once.
/// </summary>
public static class GitHubWebhookEndpoint
{
    private const int BodyLimit = 2 * 1024 * 1024;

    public static void MapGitHubWebhooks(this IEndpointRouteBuilder endpoints, RelayRepositories repos,
        string secret, IRefSnapshotStore store, RefTransitionWriter writer, GitSignalNormalizer normalizer, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        var key = Encoding.UTF8.GetBytes(secret);
        endpoints.MapPost("/webhooks/github", async (HttpContext context, CancellationToken token) =>
        {
            var request = context.Request;
            if (await ReadBodyAsync(context, token) is not { } body) return Results.StatusCode(413);
            if (!GitHubWebhookSignature.Verify(key, body.Span, request.Headers["X-Hub-Signature-256"]))
                return Results.Unauthorized();

            GitHubEvent? evt;
            try { evt = GitHubWebhookParser.Parse(request.Headers["X-GitHub-Event"].ToString(), body.Span); }
            catch (FormatException ex) { return Results.BadRequest(ex.Message); }
            if (evt is null) return Results.NoContent();
            var delivery = request.Headers["X-GitHub-Delivery"].ToString();
            if (!Guid.TryParse(delivery, out _)) return Results.BadRequest("Expected a GitHub delivery ID.");

            RelayRepository? target;
            try { target = repos.Find(CanonicalRepositoryId.FromRemote(evt.RepositoryCloneUrl)); }
            catch (ArgumentException) { return Results.BadRequest("Invalid repository URL."); }
            if (target is null) return Results.StatusCode(403);

            var ingestion = new IngestionInfo { Mode = "webhook", RawDeliveryId = delivery, ObservedAt = clock.GetUtcNow() };
            try
            {
                switch (evt)
                {
                    case GitHubPushEvent push:
                        return await PushAsync(push, target, ingestion, store, writer, normalizer, token);
                    case GitHubRefEvent changed:
                        await target.Cycle.ReconcileRefAsync(changed.Ref, ingestion, token);
                        return Results.NoContent();
                    case GitHubPullRequestEvent pr:
                        var signal = normalizer.CreatePullRequestSignal(target.Reference, ingestion,
                            pr.PullRequest, eventType: pr.SignalType);
                        // Scope by delivery ID: GitHub redeliveries reuse it, but a close-then-reopen is a new
                        // delivery with the same PR state as the original open and must still be published.
                        await writer.PublishOnceAsync(signal, scope: delivery, token);
                        return Results.NoContent();
                    default:
                        // Not an InvalidOperationException, so a missing case surfaces as a 500, not a retryable 409.
                        throw new UnreachableException($"Unhandled GitHub event {evt.GetType().Name}.");
                }
            }
            catch (ArgumentException) { return Results.BadRequest("Invalid ref or pull request data."); }
            catch (InvalidOperationException) { return Results.Conflict("Saved state changed concurrently; redeliver to retry."); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or DbException or RequestFailedException)
            {
                // Git, the queue or the state store is unavailable; GitHub can redeliver once it recovers.
                return Results.StatusCode(503);
            }
        });
    }

    // A push carries both commits, so check it follows the saved state instead of re-reading Git.
    private static async Task<IResult> PushAsync(GitHubPushEvent push, RelayRepository target, IngestionInfo ingestion,
        IRefSnapshotStore store, RefTransitionWriter writer, GitSignalNormalizer normalizer, CancellationToken token)
    {
        var tracked = target.Cycle.TrackedRefs;
        if (tracked == TrackedRefs.DefaultBranch && push.DefaultBranch is null)
        {
            // The payload doesn't name the default branch, so let Git decide, as polling does.
            await target.Cycle.ReconcileRefAsync(push.Ref, ingestion, token);
            return Results.NoContent();
        }
        if (!tracked.Includes(push.Ref, push.DefaultBranch)) return Results.NoContent();

        var repository = target.Reference with { DefaultBranch = push.DefaultBranch };
        var signals = normalizer.CreateRefTransitionSignals(repository, ingestion, push.Ref,
            push.RefType, push.Before, push.After, push.Forced);
        var change = signals[0].Data.Change!;
        var previous = await store.ReadRefAsync(target.Id, push.Ref, token);
        if (previous is not null && previous.ObjectId == change.AfterSha) return Results.NoContent();
        if (previous is not null && previous.ObjectId != change.BeforeSha)
            return Results.Conflict("Push does not follow the saved ref; reconcile before redelivery.");
        await writer.WriteAsync(target.Id, push.Ref, previous?.Version, change.AfterSha, signals, token);
        return Results.NoContent();
    }

    /// <summary>Reads the raw body (signatures cover exact bytes), or returns null if it exceeds the limit.</summary>
    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpContext context, CancellationToken token)
    {
        if (context.Request.ContentLength > BodyLimit) return null;
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = BodyLimit;
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > BodyLimit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
