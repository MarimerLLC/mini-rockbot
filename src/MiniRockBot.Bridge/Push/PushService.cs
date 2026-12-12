using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace MiniRockBot.Bridge.Push;

/// <summary>Where push notifications go: an ntfy server and topic. The token is a credential, so it lives here.</summary>
public sealed class PushSettings
{
    /// <summary>The ntfy server, such as <c>https://ntfy.sh</c> or a self-hosted one. Without it, nothing is pushed.</summary>
    public string? Url { get; set; }

    /// <summary>An ntfy access token, when the topic needs one.</summary>
    public string? Token { get; set; }

    /// <summary>The topic <c>notify_user</c> posts to.</summary>
    public string? Topic { get; set; }

    /// <summary>The topic approvals and rule proposals post to. Default: <see cref="Topic"/>.</summary>
    public string? ApprovalTopic { get; set; }

    /// <summary>
    /// Whether an approval's push shows the call's arguments (secret-looking ones hidden). Off by
    /// default: the push server sees what it carries, and the CLI shows the arguments in full.
    /// </summary>
    public bool IncludeArguments { get; set; }

    /// <summary>Most <c>notify_user</c> pushes in an hour, so a runaway agent can't flood the phone.</summary>
    public int NotifyPerHour { get; set; } = 20;
}

/// <summary>Body of <c>POST /push/notify</c>.</summary>
public sealed record NotifyRequest(string? Message, string? Title = null, string? Priority = null, string? Session = null);

/// <summary>Whether the notification went out, and what to tell the model.</summary>
public sealed record NotifyResponse(bool Sent, string Message);

/// <summary>
/// Push to the user's phone through ntfy: approvals waiting, rules proposed, and the agent's own
/// <c>notify_user</c>. A push that fails is logged; it never fails what caused it.
/// </summary>
internal sealed class PushService(IHttpClientFactory clients, IOptionsMonitor<BridgeOptions> options, TimeProvider time, ILogger<PushService> logger)
{
    public const string HttpClientName = "push";

    private readonly Lock _gate = new();
    private readonly Queue<DateTimeOffset> _recent = new();

    private PushSettings Settings => options.CurrentValue.Push;

    /// <summary>Tells the user a call waits for them.</summary>
    public Task ApprovalAsync(string id, string server, string tool, string effect, string? session,
        IReadOnlyDictionary<string, object?> shownArguments, CancellationToken ct)
    {
        var text = $"{server}/{tool} ({effect}) waits for your approval{(session is null ? "" : $", from session {session}")}.";
        if (Settings.IncludeArguments)
        {
            var arguments = JsonSerializer.Serialize(shownArguments);
            text += $"\n{(arguments.Length > 1500 ? arguments[..1500] + "…" : arguments)}";
        }
        text += $"\nminirockbot approve {id}  ·  minirockbot reject {id}";
        return TrySendAsync(ApprovalTopic, $"Approve {server}/{tool}?", text, 4, ["lock"], ct);
    }

    /// <summary>Tells the user the bridge proposes a rule; they decide whether to add it.</summary>
    public Task ProposalAsync(string server, string tool, int approvals, string ruleJson, CancellationToken ct) =>
        TrySendAsync(ApprovalTopic, $"Rule proposed for {server}/{tool}",
            $"You approved this {approvals} times. To let such calls run without asking, add this rule to Bridge:Autonomy:\n{ruleJson}",
            3, ["bulb"], ct);

    /// <summary>The agent's <c>notify_user</c>: rate-limited, and the outcome said in words for the model.</summary>
    public async Task<NotifyResponse> NotifyAsync(NotifyRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return new NotifyResponse(false, "A notification needs a message.");
        if (string.IsNullOrWhiteSpace(Settings.Url) || string.IsNullOrWhiteSpace(Settings.Topic))
            return new NotifyResponse(false, "No push channel is configured, so the user can't be notified this way. Say it in your reply instead.");

        var limit = Math.Max(1, Settings.NotifyPerHour);
        lock (_gate)
        {
            var now = time.GetUtcNow();
            while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromHours(1))
                _recent.Dequeue();
            if (_recent.Count >= limit)
                return new NotifyResponse(false, $"Not sent: {limit} notifications have gone out in the last hour, the most allowed. Say it in your reply instead.");
            _recent.Enqueue(now);
        }

        var priority = request.Priority?.Trim().ToLowerInvariant() switch
        {
            "low" => 2,
            "high" => 4,
            "urgent" => 5,
            _ => 3,
        };
        var message = request.Message.Trim();
        var sent = await TrySendAsync(Settings.Topic, string.IsNullOrWhiteSpace(request.Title) ? "mini-rockbot" : request.Title.Trim(),
            message.Length > 4000 ? message[..4000] + "…" : message, priority, [], ct);
        if (sent)
            logger.LogInformation("notify_user from session {Session}: sent", request.Session);
        return sent
            ? new NotifyResponse(true, "Sent to the user's phone.")
            : new NotifyResponse(false, "The push server could not be reached, so it was not sent. Say it in your reply instead.");
    }

    private string? ApprovalTopic => string.IsNullOrWhiteSpace(Settings.ApprovalTopic) ? Settings.Topic : Settings.ApprovalTopic;

    /// <summary>One ntfy publish (JSON, so titles need no header encoding). False when it didn't go out.</summary>
    private async Task<bool> TrySendAsync(string? topic, string title, string message, int priority, string[] tags, CancellationToken ct)
    {
        var settings = Settings;
        if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(topic))
            return false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url.TrimEnd('/') + "/")
            {
                Content = JsonContent.Create(new { topic = topic.Trim(), title, message, priority, tags }),
            };
            if (!string.IsNullOrWhiteSpace(settings.Token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return true;
            logger.LogWarning("Push to topic {Topic} failed: HTTP {Status}", topic, (int)response.StatusCode);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Anything: a push is sent without waiting, so nothing else would see the failure.
            logger.LogWarning("Push to topic {Topic} failed: {Error}", topic, ex.Message);
        }
        return false;
    }

}

/// <summary>The agent's push endpoint; the Host's token only (scripts can't page the user).</summary>
public static class PushEndpoints
{
    public static IEndpointRouteBuilder MapPushEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/push/notify", async (NotifyRequest request, PushService push, CancellationToken ct) =>
            Results.Ok(await push.NotifyAsync(request, ct))).RequireHostToken();
        return app;
    }
}
