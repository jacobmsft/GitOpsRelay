using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Queues.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace GitOpsRelay.Server;

/// <summary>A pull API subscription: a queue name and a bearer token allowed to read it.</summary>
public sealed record PullSubscription(string Name, string Token);

/// <summary>
/// HTTP pull API over the SQLite queue, so workers on other machines can receive signals without
/// direct database access. Each request must carry a bearer token configured for that subscription.
/// </summary>
public static class PullApiEndpoints
{
    public static void MapPullApi(this IEndpointRouteBuilder endpoints, SqliteSignalQueue queue,
        IReadOnlyList<PullSubscription> subscriptions)
    {
        // Compare fixed-length hashes in constant time so a wrong token leaks neither content nor length.
        var tokens = subscriptions.Select(s => (s.Name, Hash: SHA256.HashData(Encoding.UTF8.GetBytes(s.Token)))).ToArray();
        var group = endpoints.MapGroup("/v1/subscriptions/{name}");
        group.AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            var header = request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return Results.Unauthorized();
            var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header["Bearer ".Length..]));
            var allowed = tokens.Where(t => CryptographicOperations.FixedTimeEquals(t.Hash, presented)).Select(t => t.Name).ToArray();
            if (allowed.Length == 0) return Results.Unauthorized();
            if (!allowed.Contains(request.RouteValues["name"] as string, StringComparer.Ordinal)) return Results.StatusCode(403);
            return await next(context);
        });

        group.MapPost("/lease", async (int? maxMessages, double? waitSeconds, CancellationToken token) =>
        {
            var max = maxMessages ?? 1;
            var wait = waitSeconds ?? 0;
            if (max is < 1 or > SignalQueueProviders.MaxReceiveBatch || wait is < 0 or > PullApiLimits.MaxWaitSeconds)
            {
                return Results.BadRequest(
                    $"maxMessages must be 1-{SignalQueueProviders.MaxReceiveBatch} and waitSeconds 0-{PullApiLimits.MaxWaitSeconds}.");
            }
            var leases = await queue.ReceiveLeasesAsync(max, TimeSpan.FromSeconds(wait), token);
            return Results.Ok(leases.Select(lease => new PulledSignal(lease.MessageId, lease.Receipt, lease.DeliveryCount,
                lease.EnqueuedAt, lease.LockedUntil, JsonSerializer.Deserialize<JsonElement>(lease.RawPayload.Span))).ToArray());
        });
        group.MapPost("/messages/{messageId}/complete", (string messageId, PullSettleRequest body, CancellationToken token) =>
            SettleAsync(() => queue.CompleteAsync(messageId, body.Receipt, token)));
        group.MapPost("/messages/{messageId}/abandon", (string messageId, PullSettleRequest body, CancellationToken token) =>
            SettleAsync(() => queue.AbandonAsync(messageId, body.Receipt, TimeSpan.FromSeconds(body.RetryDelaySeconds ?? 0), token)));
        group.MapPost("/messages/{messageId}/deadletter", (string messageId, PullSettleRequest body, CancellationToken token) =>
            SettleAsync(() => queue.DeadLetterAsync(messageId, body.Receipt, body.Reason!, body.Description, token)));
        group.MapPost("/messages/{messageId}/renew", async (string messageId, PullSettleRequest body, CancellationToken token) =>
        {
            try { return Results.Ok(new PullRenewResponse(await queue.RenewAsync(messageId, body.Receipt, token))); }
            catch (InvalidOperationException) { return LeaseLost(); }
            catch (ArgumentException) { return Results.BadRequest("A receipt is required."); }
        });
    }

    private static async Task<IResult> SettleAsync(Func<Task> settle)
    {
        try
        {
            await settle();
            return Results.NoContent();
        }
        catch (InvalidOperationException) { return LeaseLost(); }
        catch (ArgumentException) { return Results.BadRequest("A receipt is required; dead-lettering also needs a reason, and retry delays can't be negative."); }
    }

    private static IResult LeaseLost() =>
        Results.Conflict("The message lease expired and another consumer received the message.");
}
