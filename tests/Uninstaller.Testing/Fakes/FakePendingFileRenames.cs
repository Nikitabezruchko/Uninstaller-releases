using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// F-053 / ADR-014 (S-17: nothing real is touched). A request goes into the fake registry value PendingFileRenameOperations in the form
/// Windows writes it ("\??\path" pairs), so the code under test reads it back like the real queue. <see cref="Calls"/> keeps EVERY
/// attempt, failed ones too. <see cref="SimulateReboot"/> moves the boot time and (optionally) performs the queued renames in the fake
/// file system like the boot-time process does (rename only; an occupied slot or a busy source stays as it is).
/// </summary>
public sealed class FakePendingFileRenames(FakeRegistry registry) : IPendingFileRenames
{
    private const string Key = @"SYSTEM\CurrentControlSet\Control\Session Manager";
    private const string Name = "PendingFileRenameOperations";
    private readonly List<(string Source, string Slot)> _calls = [];

    public IReadOnlyList<(string Source, string Slot)> Calls => _calls;

    /// <summary>Raised on every request before anything else (a test can look at the manifest at that moment).</summary>
    public Action<string, string>? OnSchedule { get; set; }

    /// <summary>The request fails like Windows and nothing is queued.</summary>
    public IoErrorKind? FailWith { get; set; }

    /// <summary>The request is queued and THEN fails (the code of a failure is not proof of absence).</summary>
    public bool FailAfterQueueing { get; set; }

    /// <summary>The request "succeeds" but no entry appears.</summary>
    public bool SilentNoQueue { get; set; }

    /// <summary>Any other exception from the request (not a system error): the code must still re-read the queue.</summary>
    public Exception? ThrowOther { get; set; }

    public Exception? BootTimeFailure { get; set; }

    public DateTimeOffset BootTime { get; set; } = new(2026, 5, 1, 8, 0, 0, TimeSpan.Zero);

    public void Schedule(string source, string slot)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(slot);
        _calls.Add((source, slot));
        OnSchedule?.Invoke(source, slot);
        if (ThrowOther is not null)
        {
            throw ThrowOther;
        }

        if (FailWith is { } kind && !FailAfterQueueing)
        {
            throw new SystemIoException(kind, source);
        }

        if (!SilentNoQueue)
        {
            Queue(source, slot);
        }

        if (FailAfterQueueing)
        {
            throw new SystemIoException(FailWith ?? IoErrorKind.Other, source);
        }
    }

    public DateTimeOffset GetBootTimeUtc() => BootTimeFailure is null ? BootTime : throw BootTimeFailure;

    /// <summary>Another program's request (a delete form has an empty destination).</summary>
    public FakePendingFileRenames Queue(string source, string? slot)
    {
        var current = registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, Key, Name) as RegistryMultiStringValue;
        string[] added = [@"\??\" + source, slot is null ? string.Empty : @"\??\" + slot];
        registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, Key);
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, Key, Name,
            RegistryValue.MultiString([.. current?.Values ?? [], .. added]));
        return this;
    }

    public IReadOnlyList<string> QueueStrings() =>
        registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, Key, Name) is RegistryMultiStringValue m ? m.Values : [];

    /// <summary>A boot: the boot time moves on, the queue is processed (and emptied) like SMSS does.</summary>
    public void SimulateReboot(FakeFileSystem? files = null, bool applyQueue = true)
    {
        BootTime += TimeSpan.FromHours(3);
        var strings = QueueStrings();
        if (applyQueue && files is not null)
        {
            for (var i = 0; i + 1 < strings.Count; i += 2)
            {
                var destination = strings[i + 1];
                if (destination.Length == 0)
                {
                    continue;
                }

                try
                {
                    files.Move(strings[i][4..], destination[4..]);
                }
                catch (SystemIoException)
                {
                    // Windows ignores a failed entry at boot as well.
                }
            }
        }

        if (strings.Count > 0)
        {
            registry.DeleteValue(RegistryHive.LocalMachine, RegistryView.Registry64, Key, Name);
        }
    }
}
