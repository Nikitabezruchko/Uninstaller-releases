using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-052 FR-2: the copy of a firewall rule in firewall\&lt;n&gt;.json. Plain JSON of <see cref="FirewallRuleData"/> (every parameter;
/// no secret exists in a rule). The same bytes are produced for the same data, so "the copy reads back" is a byte comparison.
/// </summary>
internal static class FirewallBackup
{
    public const int Schema = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static byte[] Encode(FirewallRuleData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope(Schema, data), Options);
    }

    /// <summary>Null when the content is not a copy of this schema (damaged, other schema, missing parts).</summary>
    public static FirewallRuleData? Decode(ReadOnlySpan<byte> content)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(content, Options);
            return envelope is { Schema: Schema, Rule: { Name.Length: > 0, Interfaces: not null } rule } ? rule : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The copy is exactly what was written for <paramref name="expected"/>: reads, is of this schema, encodes to the same bytes.</summary>
    public static bool Matches(ReadOnlySpan<byte> content, FirewallRuleData expected) =>
        Decode(content) is { } read && Encode(read).AsSpan().SequenceEqual(Encode(expected));

    /// <summary>The parameters that differ between the copy and the rule as it is now (FR-5); empty when they are the same.</summary>
    public static IReadOnlyList<string> Differences(FirewallRuleData copy, FirewallRuleData actual)
    {
        var before = JsonSerializer.SerializeToNode(copy, Options)!.AsObject();
        var after = JsonSerializer.SerializeToNode(actual, Options)!.AsObject();
        return [.. before.Select(p => p.Key).Where(key => !JsonNode.DeepEquals(before[key], after[key]))];
    }

    /// <summary>
    /// "Can the rule be created again exactly as it is?" (FR-1, FR-5): every property was read; no package, owner or authorized users and
    /// machines (they cannot be recreated as they were), no secure flags; a plain name; an application path. Null = yes, else the reason code.
    /// </summary>
    public static string? RestoreRefusal(FirewallRuleData data, IReadOnlyList<string> unreadable)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(unreadable);
        return unreadable.Count > 0
            || !string.IsNullOrEmpty(data.LocalAppPackageId) || !string.IsNullOrEmpty(data.LocalUserOwner)
            || !string.IsNullOrEmpty(data.LocalUserAuthorizedList) || !string.IsNullOrEmpty(data.RemoteUserAuthorizedList)
            || !string.IsNullOrEmpty(data.RemoteMachineAuthorizedList) || data.SecureFlags != 0
            || string.IsNullOrWhiteSpace(data.Name) || data.Name.StartsWith('@') || data.Name != data.Name.Trim()
            || string.IsNullOrWhiteSpace(data.ApplicationName)
                ? "CannotRestoreFully"
                : null;
    }

    private sealed record Envelope(int Schema, FirewallRuleData? Rule);
}
