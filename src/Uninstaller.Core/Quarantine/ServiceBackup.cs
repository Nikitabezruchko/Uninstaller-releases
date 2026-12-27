using System.Text.Json;
using System.Text.Json.Serialization;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-050 FR-2: the copy of a service in services\&lt;n&gt;.json. Plain JSON of <see cref="ServiceDetails"/> (no secret exists in it:
/// the account is a name). The same bytes are produced for the same details, so "the copy reads back" is a byte comparison.
/// </summary>
internal static class ServiceBackup
{
    public const int Schema = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static byte[] Encode(ServiceDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope(Schema, details), Options);
    }

    /// <summary>Null when the content is not a copy of this schema (damaged, other schema, missing parts).</summary>
    public static ServiceDetails? Decode(ReadOnlySpan<byte> content)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(content, Options);
            var service = envelope?.Service;
            return envelope is { Schema: Schema } && service is { Name.Length: > 0, Dependencies: not null, RequiredPrivileges: not null, Unrestorable: not null }
                ? service
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The copy is exactly what was written for <paramref name="expected"/>: reads, is of this schema, encodes to the same bytes.</summary>
    public static bool Matches(ReadOnlySpan<byte> content, ServiceDetails expected) =>
        Decode(content) is { } read && Encode(read).AsSpan().SequenceEqual(Encode(expected));

    /// <summary>Settings (not the run state) that differ; empty when the service is as the copy describes it.</summary>
    public static IReadOnlyList<string> Differences(ServiceDetails copy, ServiceDetails actual)
    {
        var a = Encode(copy with { State = ServiceRunState.Stopped, MarkedForDeletion = false });
        var b = Encode(actual with { State = ServiceRunState.Stopped, MarkedForDeletion = false });
        if (a.AsSpan().SequenceEqual(b))
        {
            return [];
        }

        var found = new List<string>();
        void Check<T>(string name, T x, T y)
        {
            if (!EqualityComparer<T>.Default.Equals(x, y))
            {
                found.Add(name);
            }
        }

        Check(nameof(copy.ServiceType), copy.ServiceType, actual.ServiceType);
        Check(nameof(copy.StartType), copy.StartType, actual.StartType);
        Check(nameof(copy.ErrorControl), copy.ErrorControl, actual.ErrorControl);
        Check(nameof(copy.BinaryPath), copy.BinaryPath, actual.BinaryPath);
        Check(nameof(copy.LoadOrderGroup), copy.LoadOrderGroup, actual.LoadOrderGroup);
        Check(nameof(copy.Dependencies), string.Join('\n', copy.Dependencies), string.Join('\n', actual.Dependencies));
        Check(nameof(copy.Account), copy.Account ?? "LocalSystem", actual.Account ?? "LocalSystem");
        Check(nameof(copy.DisplayName), copy.DisplayName, actual.DisplayName);
        Check(nameof(copy.Description), copy.Description, actual.Description);
        Check(nameof(copy.DelayedAutoStart), copy.DelayedAutoStart, actual.DelayedAutoStart);
        Check(nameof(copy.SidType), copy.SidType, actual.SidType);
        Check(nameof(copy.RequiredPrivileges), string.Join('\n', copy.RequiredPrivileges), string.Join('\n', actual.RequiredPrivileges));
        Check(nameof(copy.PreshutdownTimeoutMs), copy.PreshutdownTimeoutMs, actual.PreshutdownTimeoutMs);
        Check(nameof(copy.SecurityDescriptor), copy.SecurityDescriptor, actual.SecurityDescriptor);
        if (!JsonSerializer.SerializeToUtf8Bytes(copy.Failure, Options).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(actual.Failure, Options)))
        {
            found.Add(nameof(copy.Failure));
        }

        return found.Count == 0 ? ["Other"] : found;
    }

    private sealed record Envelope(int Schema, ServiceDetails? Service);
}
