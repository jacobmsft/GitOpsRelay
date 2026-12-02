using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Queues;

namespace GitOpsRelay.Client;

/// <summary>
/// Receives signals from a relay's HTTP pull API. The <see cref="HttpClient"/> must have the relay as its
/// <see cref="HttpClient.BaseAddress"/> and send the subscription's bearer token. Use HTTPS except on loopback.
/// </summary>
public sealed class HttpSignalQueueConsumer : ISignalQueueConsumer
{
    private readonly HttpClient _http;
    private readonly string _path;

    public HttpSignalQueueConsumer(HttpClient http, string subscription)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        if (http.BaseAddress is not { IsAbsoluteUri: true } baseAddress)
            throw new ArgumentException("Set the HttpClient's BaseAddress to the relay.", nameof(http));
        if (baseAddress.Scheme != Uri.UriSchemeHttps && !(baseAddress.Scheme == Uri.UriSchemeHttp && baseAddress.IsLoopback))
            throw new ArgumentException("Use HTTPS so the bearer token isn't sent in clear text.", nameof(http));
        _http = http;
        _path = $"v1/subscriptions/{Uri.EscapeDataString(subscription)}";
    }

    public SignalQueueCapabilities Capabilities =>
        SignalQueueCapabilities.DelayedRetry | SignalQueueCapabilities.DeadLetter | SignalQueueCapabilities.LeaseRenewal;

    public async ValueTask<IReadOnlyList<ISignalMessageLease>> ReceiveAsync(int maximumMessages,
        TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default)
    {
        if (maximumMessages is < 1 or > SignalQueueProviders.MaxReceiveBatch) throw new ArgumentOutOfRangeException(nameof(maximumMessages));
        var wait = maxWaitTime ?? TimeSpan.Zero;
        if (wait < TimeSpan.Zero || wait > TimeSpan.FromSeconds(PullApiLimits.MaxWaitSeconds))
            throw new ArgumentOutOfRangeException(nameof(maxWaitTime));
        var seconds = wait.TotalSeconds.ToString(CultureInfo.InvariantCulture);
        using var response = await _http.PostAsync($"{_path}/lease?maxMessages={maximumMessages}&waitSeconds={seconds}",
            content: null, cancellationToken);
        response.EnsureSuccessStatusCode();
        var messages = await response.Content.ReadFromJsonAsync<PulledSignal[]>(JsonSerializerOptions.Web, cancellationToken) ?? [];
        return messages.Select(message => (ISignalMessageLease)new Lease(this, message)).ToArray();
    }

    private async Task<HttpResponseMessage> SendAsync(string messageId, string action, PullSettleRequest body,
        CancellationToken cancellationToken)
    {
        var response = await _http.PostAsJsonAsync($"{_path}/messages/{Uri.EscapeDataString(messageId)}/{action}", body,
            JsonSerializerOptions.Web, cancellationToken);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Conflict)
                throw new InvalidOperationException("The message lease expired and another consumer received it.");
            response.EnsureSuccessStatusCode();
            return response;
        }
    }

    private sealed class Lease : SignalMessageLease
    {
        private readonly HttpSignalQueueConsumer _owner;
        private readonly PulledSignal _message;
        private readonly byte[] _body;

        public Lease(HttpSignalQueueConsumer owner, PulledSignal message)
        {
            _owner = owner;
            _message = message;
            _body = Encoding.UTF8.GetBytes(message.Signal.GetRawText());
            LockedUntil = message.LockedUntil;
        }

        public override string MessageId => _message.MessageId;
        public override DateTimeOffset EnqueuedAt => _message.EnqueuedAt;
        public override ReadOnlyMemory<byte> RawPayload => _body;
        public override int DeliveryCount => _message.DeliveryCount;

        protected override Task CompleteCoreAsync(CancellationToken cancellationToken) =>
            SendAsync("complete", new(_message.Receipt), cancellationToken);

        protected override Task AbandonCoreAsync(TimeSpan retryDelay, CancellationToken cancellationToken) =>
            SendAsync("abandon", new(_message.Receipt, retryDelay.TotalSeconds), cancellationToken);

        protected override Task DeadLetterCoreAsync(string reason, string? description, CancellationToken cancellationToken) =>
            SendAsync("deadletter", new(_message.Receipt, Reason: reason, Description: description), cancellationToken);

        protected override async Task<DateTimeOffset?> RenewCoreAsync(CancellationToken cancellationToken)
        {
            using var response = await _owner.SendAsync(MessageId, "renew", new(_message.Receipt), cancellationToken);
            var renewed = await response.Content.ReadFromJsonAsync<PullRenewResponse>(JsonSerializerOptions.Web, cancellationToken)
                ?? throw new InvalidDataException("The relay returned an empty renewal.");
            return renewed.LockedUntil;
        }

        // Unreachable also counts: the lease expires on its own and the message is delivered again.
        protected override bool IsLeaseLost(Exception exception) =>
            exception is InvalidOperationException or HttpRequestException;

        private async Task SendAsync(string action, PullSettleRequest body, CancellationToken cancellationToken) =>
            (await _owner.SendAsync(MessageId, action, body, cancellationToken)).Dispose();
    }
}
