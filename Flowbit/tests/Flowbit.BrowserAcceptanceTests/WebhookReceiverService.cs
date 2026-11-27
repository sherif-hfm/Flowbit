using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Flowbit.BrowserAcceptanceTests;

/// <summary>
/// One request a webhook endpoint received, with what its checks found. <see cref="VerifiedSecrets"/> holds the
/// one-based positions of the endpoint's secrets that verified the signature, in the order they were added.
/// </summary>
public sealed record ReceivedWebhook(
    int Sequence,
    DateTimeOffset ArrivedAt,
    string WebhookId,
    string Timestamp,
    string Signature,
    byte[] Body,
    string BodySha256,
    IReadOnlyList<int> VerifiedSecrets,
    bool TimestampAccepted,
    bool EventIdMatches,
    bool Duplicate,
    int Status)
{
    public int SignatureCount => Signature.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    public string BodyText => Encoding.UTF8.GetString(Body);
    public bool Accepted => Status is >= 200 and < 300;

    /// <summary>The body's event type, or null when the body is not a lifecycle event.</summary>
    public string? EventType
    {
        get
        {
            try
            {
                using var document = JsonDocument.Parse(Body);
                return document.RootElement.TryGetProperty("type", out var type) ? type.GetString() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}

/// <summary>A held response: <see cref="Entered"/> completes when a request is held, <see cref="Release"/> lets it answer.</summary>
public sealed class WebhookGate : IDisposable
{
    private readonly TaskCompletionSource<ReceivedWebhook> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<ReceivedWebhook> Entered => entered.Task;
    internal Task Released => released.Task;
    public bool IsReleased => released.Task.IsCompleted;

    public void Release() => released.TrySetResult();
    internal void Enter(ReceivedWebhook request) => entered.TrySetResult(request);
    public void Dispose() => Release();
}

/// <summary>
/// One named receiver address, <c>/hooks/{name}</c>. It does what the developer guide asks of a receiver: verifies
/// the raw bytes with every secret it accepts, refuses a timestamp more than five minutes off, checks that the
/// body's eventId equals webhook-id, and deduplicates by webhook-id before its side effect, which is a counter. A
/// test may script its answers: a status for each call in turn, then <see cref="DefaultStatus"/>; a Retry-After
/// value; a delay; or a gate that holds the next response. A held request is recorded and accepted before it is
/// held. Scripting chooses only this receiver's answers; it never changes Flowbit's requests, responses, or rows.
/// </summary>
public sealed class WebhookEndpoint(string name)
{
    private readonly object sync = new();
    private readonly List<byte[]> secrets = [];
    private readonly Queue<int> scriptedStatuses = new();
    private readonly Queue<WebhookGate> gates = new();
    private readonly List<ReceivedWebhook> requests = [];
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private int inFlight;
    private int maxInFlight;
    private int sideEffects;

    public string Name { get; } = name;

    /// <summary>The status every call answers once the scripted statuses are used up.</summary>
    public int DefaultStatus { get; set; } = 200;

    /// <summary>A Retry-After value sent with every answer, or null for none.</summary>
    public string? RetryAfter { get; set; }

    /// <summary>How long each call waits before it answers.</summary>
    public TimeSpan Delay { get; set; }

    public IReadOnlyList<ReceivedWebhook> Requests { get { lock (sync) return [.. requests]; } }

    /// <summary>Accepted distinct webhook-ids: the side effects a deduplicating receiver performed.</summary>
    public int SideEffects { get { lock (sync) return sideEffects; } }

    public int InFlight { get { lock (sync) return inFlight; } }

    /// <summary>The most requests this endpoint ever had in flight at once.</summary>
    public int MaxInFlight { get { lock (sync) return maxInFlight; } }

    /// <summary>Adds a secret this endpoint accepts, as a whsec_ value.</summary>
    public void AddSecret(string secret)
    {
        var key = Convert.FromBase64String(secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret[6..] : secret);
        lock (sync)
        {
            secrets.Add(key);
            secretTexts.Add(secret);
        }
    }

    /// <summary>The secrets this endpoint accepts, in the order they were added, so another endpoint can accept them too.</summary>
    public IReadOnlyList<string> Secrets { get { lock (sync) return [.. secretTexts]; } }

    private readonly List<string> secretTexts = [];

    /// <summary>Answers the next calls with these statuses in turn.</summary>
    public void Script(params int[] statuses)
    {
        lock (sync)
        {
            foreach (var status in statuses) scriptedStatuses.Enqueue(status);
        }
    }

    /// <summary>Holds the response of the next request that arrives until the gate is released.</summary>
    public WebhookGate HoldNext()
    {
        var gate = new WebhookGate();
        lock (sync) gates.Enqueue(gate);
        return gate;
    }

    internal void ReleaseAllGates()
    {
        WebhookGate[] pending;
        lock (sync)
        {
            pending = [.. gates];
            gates.Clear();
            pending = [.. pending, .. heldGates];
        }
        foreach (var gate in pending) gate.Release();
    }

    private readonly List<WebhookGate> heldGates = [];

    internal async Task HandleAsync(HttpContext context)
    {
        var arrivedAt = DateTimeOffset.UtcNow;
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
        var body = buffer.ToArray();
        var id = context.Request.Headers["webhook-id"].ToString();
        var timestamp = context.Request.Headers["webhook-timestamp"].ToString();
        var signature = context.Request.Headers["webhook-signature"].ToString();
        var timestampAccepted = long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds) <= 300;
        var eventIdMatches = EventIdOf(body) is { } eventId && string.Equals(eventId, id, StringComparison.Ordinal);
        var digest = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

        ReceivedWebhook record;
        WebhookGate? gate;
        int status;
        lock (sync)
        {
            var verified = new List<int>();
            for (var i = 0; i < secrets.Count; i++)
            {
                if (Verify(secrets[i], id, timestamp, body, signature)) verified.Add(i + 1);
            }
            var valid = verified.Count > 0 && timestampAccepted && eventIdMatches && id.Length > 0;
            var duplicate = !seen.Add(id);
            if (valid && !duplicate) sideEffects++;
            status = !valid ? StatusCodes.Status401Unauthorized
                : scriptedStatuses.TryDequeue(out var scripted) ? scripted
                : DefaultStatus;
            // A refused or failed answer is not durable acceptance, so a later attempt may still perform the side effect.
            if (valid && !duplicate && status is < 200 or >= 300)
            {
                sideEffects--;
                seen.Remove(id);
            }
            record = new ReceivedWebhook(requests.Count + 1, arrivedAt, id, timestamp, signature, body, digest,
                verified, timestampAccepted, eventIdMatches, duplicate, status);
            requests.Add(record);
            inFlight++;
            maxInFlight = Math.Max(maxInFlight, inFlight);
            gate = gates.TryDequeue(out var next) ? next : null;
            if (gate is not null) heldGates.Add(gate);
        }

        try
        {
            if (gate is not null)
            {
                gate.Enter(record);
                await gate.Released;
            }
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay);
            context.Response.StatusCode = status;
            if (RetryAfter is { } retryAfter) context.Response.Headers.RetryAfter = retryAfter;
        }
        finally
        {
            lock (sync)
            {
                inFlight--;
                if (gate is not null) heldGates.Remove(gate);
            }
        }
    }

    private static string? EventIdOf(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("eventId", out var value) ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Standard Webhooks v1: HMAC-SHA256 over "id.timestamp." and the exact body, compared in constant time with
    // each space-separated entry of the header.
    private static bool Verify(byte[] key, string id, string timestamp, byte[] body, string header)
    {
        var prefix = Encoding.UTF8.GetBytes($"{id}.{timestamp}.");
        var payload = new byte[prefix.Length + body.Length];
        prefix.CopyTo(payload, 0);
        body.CopyTo(payload, prefix.Length);
        var expected = Encoding.ASCII.GetBytes("v1," + Convert.ToBase64String(HMACSHA256.HashData(key, payload)));
        return header.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(entry => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(entry), expected));
    }
}

/// <summary>
/// The webhook acceptance stack's receiver. It listens on an ephemeral loopback port only, ignores ambient host
/// configuration, and serves one address per named endpoint.
/// </summary>
public sealed class WebhookReceiverService : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, WebhookEndpoint> endpoints = new(StringComparer.Ordinal);
    private WebApplication? app;

    public string BaseAddress { get; private set; } = string.Empty;

    /// <summary>The endpoint with this name, created on first use.</summary>
    public WebhookEndpoint Endpoint(string name) => endpoints.GetOrAdd(name, key => new WebhookEndpoint(key));

    public string UrlFor(string name) => $"{BaseAddress}/hooks/{Uri.EscapeDataString(name)}";

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        app = builder.Build();
        app.MapPost("/hooks/{name}", (HttpContext context) =>
            Endpoint((string)context.Request.RouteValues["name"]!).HandleAsync(context));
        await app.StartAsync();
        BaseAddress = app.Urls.Single().TrimEnd('/');
    }

    /// <summary>Lets every held response answer and drops every gate not yet used.</summary>
    public void ReleaseAllGates()
    {
        foreach (var endpoint in endpoints.Values) endpoint.ReleaseAllGates();
    }

    /// <summary>Waits until <paramref name="accepted"/> holds for the endpoint, polling every 100 ms within the budget.</summary>
    public static async Task<T> UntilAsync<T>(Func<T> read, Func<T, bool> accepted, string description, TimeSpan budget)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            var value = read();
            if (accepted(value)) return value;
            if (timer.Elapsed >= budget) throw new TimeoutException($"Timed out after {budget.TotalSeconds:0} s waiting for {description}.");
            await Task.Delay(100);
        }
    }

    public async ValueTask DisposeAsync()
    {
        ReleaseAllGates();
        if (app is not null)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
