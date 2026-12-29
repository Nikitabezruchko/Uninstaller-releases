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

    /// <summary>P-105: the copy of several rules that share a name. A single rule is still written as <see cref="Schema"/>.</summary>
    public const int GroupSchema = 2;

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

    /// <summary>P-105: one rule as <see cref="Encode(FirewallRuleData)"/>; several in a canonical order (the order of a pass is not stable).</summary>
    public static byte[] EncodeAll(IReadOnlyList<FirewallRuleData> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return rules.Count == 1
            ? Encode(rules[0])
            : JsonSerializer.SerializeToUtf8Bytes(new GroupEnvelope(GroupSchema, [.. rules.OrderBy(Key, StringComparer.Ordinal)]), Options);
    }

    /// <summary>One rule (schema 1) or a group (schema 2: 2 to the limit, one name, exactly); null otherwise.</summary>
    public static FirewallRuleData[]? DecodeAll(ReadOnlySpan<byte> content)
    {
        if (Decode(content) is { } single)
        {
            return [single];
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<GroupEnvelope>(content, Options);
            return envelope is { Schema: GroupSchema, Rules: { Length: >= 2 and <= FirewallRuleDetailsRead.MaxRulesPerName } rules }
                && rules.All(r => r is { Name.Length: > 0, Interfaces: not null })
                && rules.All(r => string.Equals(r.Name, rules[0].Name, StringComparison.Ordinal))
                    ? rules : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The identity of a rule: every parameter (rules are compared by it, never by record equality). An empty text and no
    /// text are the same: a rule is created without its empty texts.</summary>
    public static string Key(FirewallRuleData data) => Convert.ToBase64String(Encode(Canonical(data)));

    private static FirewallRuleData Canonical(FirewallRuleData data)
    {
        static string? Text(string? value) => string.IsNullOrEmpty(value) ? null : value;
        return data with
        {
            Description = Text(data.Description), ApplicationName = Text(data.ApplicationName), ServiceName = Text(data.ServiceName),
            LocalPorts = Text(data.LocalPorts), RemotePorts = Text(data.RemotePorts), LocalAddresses = Text(data.LocalAddresses),
            RemoteAddresses = Text(data.RemoteAddresses), IcmpTypesAndCodes = Text(data.IcmpTypesAndCodes),
            InterfaceTypes = Text(data.InterfaceTypes), Grouping = Text(data.Grouping), LocalAppPackageId = Text(data.LocalAppPackageId),
            LocalUserOwner = Text(data.LocalUserOwner), LocalUserAuthorizedList = Text(data.LocalUserAuthorizedList),
            RemoteUserAuthorizedList = Text(data.RemoteUserAuthorizedList),
            RemoteMachineAuthorizedList = Text(data.RemoteMachineAuthorizedList),
        };
    }

    /// <summary>The rules of <paramref name="copy"/> that are not among <paramref name="live"/> (as multisets); <paramref name="foreign"/> —
    /// a live rule that is not of the copy exists.</summary>
    public static IReadOnlyList<FirewallRuleData> Missing(IReadOnlyList<FirewallRuleData> copy, IEnumerable<FirewallRuleData> live, out bool foreign)
    {
        var rest = copy.Select(r => (Key: Key(r), Rule: r)).ToList();
        foreign = false;
        foreach (var rule in live)
        {
            var key = Key(rule);
            var index = rest.FindIndex(r => r.Key == key);
            if (index < 0)
            {
                foreign = true;
            }
            else
            {
                rest.RemoveAt(index);
            }
        }

        return [.. rest.Select(r => r.Rule)];
    }

    /// <summary>The copy is exactly what was written for <paramref name="expected"/>: reads, is of this schema, encodes to the same bytes.</summary>
    public static bool Matches(ReadOnlySpan<byte> content, FirewallRuleData expected) => Matches(content, [expected]);

    public static bool Matches(ReadOnlySpan<byte> content, IReadOnlyList<FirewallRuleData> expected) =>
        DecodeAll(content) is { } read && EncodeAll(read).AsSpan().SequenceEqual(EncodeAll(expected));

    /// <summary>The parameters that differ between the copy and the rule as it is now (FR-5); empty when they are the same.</summary>
    public static IReadOnlyList<string> Differences(FirewallRuleData copy, FirewallRuleData actual)
    {
        var before = JsonSerializer.SerializeToNode(Canonical(copy), Options)!.AsObject();
        var after = JsonSerializer.SerializeToNode(Canonical(actual), Options)!.AsObject();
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

    private sealed record GroupEnvelope(int Schema, FirewallRuleData[]? Rules);
}
