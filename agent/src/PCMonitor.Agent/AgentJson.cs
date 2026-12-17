using System.Text.Json.Serialization;

namespace PCMonitor.Agent;

/// <summary>What the agent keeps about its hub, in <c>pairing.json</c>. One file, so re-pairing swaps it in one step.</summary>
internal sealed record Pairing
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string Pin { get; init; }
    public required long AgentId { get; init; }
    public required string Token { get; init; }

    [JsonIgnore]
    public HubAddress Address => new(Host, Port);

    // A record's generated ToString would print the token; this one never does.
    public override string ToString() => $"PC {AgentId} paired with {Host}:{Port}";
}

/// <summary>A request from an administrator, written by <c>pair.ps1</c> (later the installer) into the data folder.</summary>
internal sealed record PairRequest
{
    public required string Id { get; init; }

    /// <summary><c>pair</c> (with a code) or <c>address</c> (change only the hub's address).</summary>
    public required string Action { get; init; }

    public required string Host { get; init; }
    public required int Port { get; init; }
    public string? Code { get; init; }

    public override string ToString() => $"{Action} {Host}:{Port}";
}

/// <summary>The answer to a <see cref="PairRequest"/>, read by <c>pair.ps1</c>. Never holds the token or the code.</summary>
internal sealed record PairResult
{
    public required string Id { get; init; }
    public required bool Ok { get; init; }
    public required string Message { get; init; }
    public string? Fingerprint { get; init; }
}

internal sealed record PairBody(string Code)
{
    public override string ToString() => "pairing request";
}

internal sealed record PairReplyBody
{
    public required long AgentId { get; init; }
    public required string Token { get; init; }

    public override string ToString() => $"PC {AgentId}";
}

internal sealed record CheckinBody(string Version, string Clock);

/// <summary>What the agent knows about the time, in <c>time.json</c> (docs/decisions/0004-agent-enforcement.md).</summary>
internal sealed record TimeState
{
    /// <summary>The trusted time when this was saved, in UTC.</summary>
    public required string Trusted { get; init; }

    /// <summary>The PC's clock was found set back; it counts as not allowed until it reaches the hub.</summary>
    public required bool SetBack { get; init; }

    /// <summary>The backup's time zone, and its offset from UTC at the plan's horizon, for when Windows can't find it.</summary>
    public string? ZoneName { get; init; }

    public int? ZoneOffsetMinutes { get; init; }
}

/// <summary>Something that happened, for the hub. Kept in <c>events.json</c> until the hub has it.</summary>
internal sealed record AgentEvent
{
    public required string Id { get; init; }
    public required string Type { get; init; }

    /// <summary>The trusted time it happened, in UTC.</summary>
    public required string Time { get; init; }

    public required string Message { get; init; }
}

internal sealed record EventFile
{
    public required IReadOnlyList<AgentEvent> Events { get; init; }
}

/// <summary>A message from the hub that was shown (or not), kept until it expires so it is never shown twice.</summary>
internal sealed record ShownCommand
{
    public required long Id { get; init; }

    /// <summary><c>shown</c> or <c>not_shown</c>, as acknowledged to the hub.</summary>
    public required string Result { get; init; }

    public required string ExpiresAt { get; init; }
}

internal sealed record ShownFile
{
    public required IReadOnlyList<ShownCommand> Shown { get; init; }
}

internal sealed record EventsBody(IReadOnlyList<AgentEvent> Events);

internal sealed record EventResult
{
    public required string Id { get; init; }
    public required string Status { get; init; }
}

internal sealed record EventsReplyBody
{
    public required IReadOnlyList<EventResult> Results { get; init; }
}

internal sealed record AckBody(string Result);

/// <summary>
/// JSON for everything the agent reads and writes, generated at build time because Native AOT allows no reflection.
/// Names are snake_case as in the hub's API, unknown fields are ignored, and a null where a value is required is an
/// error rather than a silent default.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Plan))]
[JsonSerializable(typeof(Pairing))]
[JsonSerializable(typeof(PairRequest))]
[JsonSerializable(typeof(PairResult))]
[JsonSerializable(typeof(PairBody))]
[JsonSerializable(typeof(PairReplyBody))]
[JsonSerializable(typeof(CheckinBody))]
[JsonSerializable(typeof(TimeState))]
[JsonSerializable(typeof(EventFile))]
[JsonSerializable(typeof(ShownFile))]
[JsonSerializable(typeof(EventsBody))]
[JsonSerializable(typeof(EventsReplyBody))]
[JsonSerializable(typeof(AckBody))]
internal sealed partial class AgentJson : JsonSerializerContext;
