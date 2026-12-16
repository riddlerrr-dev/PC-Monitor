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
internal sealed partial class AgentJson : JsonSerializerContext;
