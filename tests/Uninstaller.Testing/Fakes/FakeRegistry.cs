using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// In-memory <see cref="IRegistry"/> (FR-19, FR-20, FR-23, FR-24). One physical tree per hive, as a 64-bit process sees it;
/// views map to physical keys by <see cref="RegistryViewMapping.ToPhysical"/> (shared with Platform, F-003 FR-25).
/// A key may be a registry link (ADR-009 p.6): System links (<see cref="RegistrySystemLinks"/>) are followed transparently,
/// Foreign links never. HKCU\Software\Classes is an ordinary key here (its real System link to HKU\&lt;SID&gt;_Classes is
/// transparent, so behaviour is the same). Every mutating attempt is recorded in <see cref="Log"/> with its physical key;
/// setup methods are not.
/// </summary>
public sealed class FakeRegistry : IRegistry
{
    private const string MachineLinkPrefix = @"\REGISTRY\MACHINE\";

    /// <summary>Hop limit for System links (a cycle is a broken world, reported as Other).</summary>
    private const int MaxLinkHops = 63;

    private readonly Lock _gate = new();
    private readonly Dictionary<RegistryHive, Key> _hives = new()
    {
        [RegistryHive.LocalMachine] = new Key(string.Empty, null) { LastWriteUtc = TestClock.DefaultStart },
        [RegistryHive.CurrentUser] = new Key(string.Empty, null) { LastWriteUtc = TestClock.DefaultStart },
    };

    private readonly Dictionary<FakeRegistryOperation, int> _calls = [];
    private readonly Dictionary<string, (IoErrorKind Kind, int Remaining)> _faults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int DeletedKeys, IoErrorKind Kind)> _partialDeletes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RegistryQuery> _queries = [];
    private readonly string _currentUserSid;
    private readonly TimeProvider? _time;

    /// <summary>Physical key of the mutation in progress, for <see cref="Mutation.PhysicalTarget"/>; reset by Mutate.</summary>
    private string? _physicalTarget;

    /// <param name="log">Shared mutation log; a new one if null.</param>
    /// <param name="currentUserSid">SID used to classify links (<see cref="RegistrySystemLinks.IsSystemLink"/>).</param>
    /// <param name="time">Source of key last-write times; fixed <see cref="TestClock.DefaultStart"/> if null.</param>
    public FakeRegistry(MutationLog? log = null, string currentUserSid = FakeSystemEnvironment.DefaultCurrentUserSid, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(currentUserSid);
        Log = log ?? new MutationLog();
        _currentUserSid = currentUserSid;
        _time = time;
    }

    public MutationLog Log { get; }

    // ---- setup (not logged) ----

    /// <summary>Creates the key (and parents) addressed through the view, like the contract (System links are followed).</summary>
    public FakeRegistry AddKey(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            SetupKey(hive, view, subKey, physical);
        }

        return this;
    }

    /// <summary>Setup (not logged): another process (a native uninstaller) removed the key with everything inside.</summary>
    public FakeRegistry RemoveKeyByAnotherProcess(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            var key = SetupKey(hive, view, subKey, physical);
            key.Parent!.SubKeys.Remove(key.Name);
        }

        return this;
    }

    /// <summary>Creates the key if needed and sets the value.</summary>
    public FakeRegistry AddValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        ArgumentNullException.ThrowIfNull(value);
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            var setupKey = SetupKey(hive, view, subKey, physical);
            var (type, data) = RegistryValueCodec.Encode(value);
            setupKey.Values[valueName] = new StoredValue(valueName, type, data);
            setupKey.LastWriteUtc = Now();
        }

        return this;
    }

    /// <summary>Creates the key if needed and stores exactly these type code and bytes (data that no typed RegistryValue
    /// produces: REG_SZ without a terminator, a 3-byte REG_DWORD, ...).</summary>
    public FakeRegistry AddValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName, uint typeCode, params ReadOnlySpan<byte> data)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var physical = Physical(hive, view, subKey);
        var bytes = data.ToArray();
        lock (_gate)
        {
            var setupKey = SetupKey(hive, view, subKey, physical);
            setupKey.Values[valueName] = new StoredValue(valueName, typeCode, bytes);
            setupKey.LastWriteUtc = Now();
        }

        return this;
    }

    /// <summary>
    /// Creates a link key at (hive, view, subKey) with raw target, e.g.
    /// "\REGISTRY\MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Run". Its kind is computed by
    /// <see cref="RegistrySystemLinks.IsSystemLink"/> from the physical location. Parents are created. Not logged.
    /// </summary>
    public FakeRegistry AddLink(RegistryHive hive, RegistryView view, string subKey, string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        var physical = Physical(hive, view, subKey);
        if (physical.Length == 0)
        {
            throw new ArgumentException("A hive root cannot be a link.", nameof(subKey));
        }

        lock (_gate)
        {
            var parent = Walk(hive, physical[..^1], followSystemLinkAtLast: true, create: true, ignoreDenied: true);
            if (parent.Error is { } error)
            {
                throw new InvalidOperationException($"Setup: parent of '{Display(hive, view, subKey)}' is not reachable ({error}).");
            }

            var parentKey = parent.Key!;
            if (parentKey.LinkKind != RegistryLinkKind.None)
            {
                throw new InvalidOperationException($"Setup: parent of '{Display(hive, view, subKey)}' is a link.");
            }

            var name = physical[^1];
            string[] location = [.. parent.Path, name];
            if (parent.Hive == RegistryHive.CurrentUser && location.Length == 2
                && location[0].Equals("Software", StringComparison.OrdinalIgnoreCase)
                && location[1].Equals("Classes", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    @"Setup: HKCU\Software\Classes is an ordinary key in the fake (its System link is transparent).");
            }

            if (parentKey.SubKeys.ContainsKey(name))
            {
                throw new InvalidOperationException($"Setup: '{Display(hive, view, subKey)}' already exists.");
            }

            var kind = RegistrySystemLinks.IsSystemLink(parent.Hive, string.Join('\\', location), target, _currentUserSid)
                ? RegistryLinkKind.System
                : RegistryLinkKind.Foreign;
            parentKey.SubKeys[name] = new Key(name, parentKey) { LinkKind = kind, LinkTarget = target, LastWriteUtc = Now() };
        }

        return this;
    }

    /// <summary>
    /// The control sets as Windows has them: the settings lie in SYSTEM\ControlSet00N, the number in use is in SYSTEM\Select, and
    /// SYSTEM\CurrentControlSet is only a link (Foreign: nothing goes through it). Not logged.
    /// </summary>
    public FakeRegistry AddControlSet(int number = 1) =>
        AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\Select", "Current", RegistryValue.DWord((uint)number))
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, $@"SYSTEM\ControlSet{number:D3}")
            .AddLink(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\CurrentControlSet", $@"\Registry\Machine\SYSTEM\ControlSet{number:D3}");

    /// <summary>
    /// Replaces an existing ordinary key (with its whole subtree) by a link to target — models a race by another process between
    /// a check and an action (S-14, F-008 AC-43). Not logged.
    /// </summary>
    public FakeRegistry ReplaceWithLink(RegistryHive hive, RegistryView view, string subKey, string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            var walked = Walk(hive, physical, followSystemLinkAtLast: false);
            if (walked.Error is not null || walked.Key!.LinkKind != RegistryLinkKind.None || walked.Key.Parent is null)
            {
                throw new InvalidOperationException($"Setup: '{Display(hive, view, subKey)}' is not an existing ordinary key.");
            }

            walked.Key.Parent.SubKeys.Remove(walked.Key.Name);
            walked.Key.Parent = null;
        }

        return AddLink(hive, view, subKey, target);
    }

    /// <summary>Sets the last write time of an existing key (as seen through the view). Not logged.</summary>
    public FakeRegistry SetLastWrite(RegistryHive hive, RegistryView view, string subKey, DateTimeOffset lastWriteUtc)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            var walked = Walk(hive, physical, followSystemLinkAtLast: true, create: false, ignoreDenied: true);
            if (walked.Error is not null)
            {
                throw new InvalidOperationException($"Setup: key '{Display(hive, view, subKey)}' does not exist.");
            }

            walked.Key!.LastWriteUtc = lastWriteUtc;
        }

        return this;
    }

    private DateTimeOffset Now() => _time?.GetUtcNow() ?? TestClock.DefaultStart;

    /// <summary>Denies access to an existing key and its whole subtree (the key as seen through the view).</summary>
    public FakeRegistry DenyAccess(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            var walked = Walk(hive, physical, followSystemLinkAtLast: true, create: false, ignoreDenied: true);
            if (walked.Error is not null)
            {
                throw new InvalidOperationException($"Setup: key '{Display(hive, view, subKey)}' does not exist.");
            }

            walked.Key!.Denied = true;
        }

        return this;
    }

    /// <summary>The key itself (as seen through the view) cannot be opened for deletion: HasAccess(DeleteKey) is false and
    /// DeleteKeyTree of it or of any ancestor fails with AccessDenied before any change. Reads are allowed.</summary>
    public FakeRegistry DenyDelete(RegistryHive hive, RegistryView view, string subKey) => Configure(hive, view, subKey, key => key.DeleteDenied = true);

    /// <summary>Values of the key itself cannot be written: HasAccess(WriteValues) is false, SetValue/DeleteValue — AccessDenied.</summary>
    public FakeRegistry DenyWrite(RegistryHive hive, RegistryView view, string subKey) => Configure(hive, view, subKey, key => key.WriteDenied = true);

    /// <summary>
    /// The next DeleteKeyTree of exactly this key deletes <paramref name="deletedKeys"/> keys of the tree bottom-up (post-order,
    /// subkeys in name order) and then fails with <paramref name="kind"/> — the non-atomic deletion of real Windows (F-039 AC-12).
    /// </summary>
    public FakeRegistry FailDeleteTreeAfter(RegistryHive hive, RegistryView view, string subKey, int deletedKeys, IoErrorKind kind)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(deletedKeys);
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            _partialDeletes[FaultKey(FakeRegistryOperation.DeleteKeyTree, hive, physical)] = (deletedKeys, kind);
        }

        return this;
    }

    /// <summary>Every query call (KeyExists, GetKeyInfo, GetSubKeyNames, GetValueNames, GetValue, GetValueBytes, HasAccess) with
    /// its arguments as passed, failed ones included.</summary>
    public IReadOnlyList<RegistryQuery> QueryLog
    {
        get
        {
            lock (_gate)
            {
                return [.. _queries];
            }
        }
    }

    private FakeRegistry Configure(RegistryHive hive, RegistryView view, string subKey, Action<Key> change)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            var walked = Walk(hive, physical, followSystemLinkAtLast: true, create: false, ignoreDenied: true);
            if (walked.Error is not null)
            {
                throw new InvalidOperationException($"Setup: key '{Display(hive, view, subKey)}' does not exist.");
            }

            change(walked.Key!);
        }

        return this;
    }

    /// <summary>The next <paramref name="times"/> calls of <paramref name="operation"/> on this key throw <paramref name="kind"/>
    /// before any change. The key is matched by its view-mapped location (links are not resolved).</summary>
    public void InjectFault(FakeRegistryOperation operation, RegistryHive hive, RegistryView view, string subKey, IoErrorKind kind, int times = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(times);
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            _faults[FaultKey(operation, hive, physical)] = (kind, times);
        }
    }

    /// <summary>All calls of the operation, failed ones included.</summary>
    public int CallCount(FakeRegistryOperation operation)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(operation);
        }
    }

    // ---- IRegistry: queries ----

    public bool KeyExists(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            Begin(FakeRegistryOperation.KeyExists, hive, view, subKey, physical);
            var walked = Walk(hive, physical, followSystemLinkAtLast: true);
            return walked.Error switch
            {
                null => true,
                IoErrorKind.NotFound => false,
                { } error => throw Error(error, hive, view, subKey),
            };
        }
    }

    public RegistryKeyInfo? GetKeyInfo(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            Begin(FakeRegistryOperation.GetKeyInfo, hive, view, subKey, physical);
            var walked = Walk(hive, physical, followSystemLinkAtLast: false);
            switch (walked.Error)
            {
                case IoErrorKind.NotFound:
                    return null;
                case { } error:
                    throw Error(error, hive, view, subKey);
            }

            if (walked.Denied)
            {
                throw Error(IoErrorKind.AccessDenied, hive, view, subKey);
            }

            var key = walked.Key!;
            return new RegistryKeyInfo(key.LinkKind, key.LinkTarget, key.LastWriteUtc);
        }
    }

    public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            Begin(FakeRegistryOperation.GetSubKeyNames, hive, view, subKey, physical);
            var key = ContentKey(hive, view, subKey, physical);
            return [.. key.SubKeys.Values.Select(k => k.Name).Order(StringComparer.OrdinalIgnoreCase)];
        }
    }

    public IReadOnlyList<string> GetValueNames(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            Begin(FakeRegistryOperation.GetValueNames, hive, view, subKey, physical);
            var key = ContentKey(hive, view, subKey, physical);
            return [.. key.Values.Values.Select(v => v.Name).Order(StringComparer.OrdinalIgnoreCase)];
        }
    }

    public RegistryValue? GetValue(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            try
            {
                Begin(FakeRegistryOperation.GetValue, hive, view, subKey, physical);
                var key = ContentKey(hive, view, subKey, physical);
                return key.Values.TryGetValue(valueName, out var stored)
                    ? RegistryValueCodec.Decode(stored.Type, stored.Data, Display(hive, view, subKey))
                    : null;
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return null;
            }
        }
    }

    public RegistryValueBytes? GetValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var physical = Physical(hive, view, subKey);
        lock (_gate)
        {
            try
            {
                Begin(FakeRegistryOperation.GetValueBytes, hive, view, subKey, physical);
                var key = ContentKey(hive, view, subKey, physical);
                return key.Values.TryGetValue(valueName, out var stored) ? new RegistryValueBytes(stored.Type, [.. stored.Data]) : null;
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return null;
            }
        }
    }

    public bool HasAccess(RegistryHive hive, RegistryView view, string subKey, RegistryAccess access)
    {
        if (!Enum.IsDefined(access))
        {
            throw new ArgumentOutOfRangeException(nameof(access), access, "Undefined registry access.");
        }

        var physical = MutablePhysical(hive, view, subKey);
        lock (_gate)
        {
            Begin(FakeRegistryOperation.HasAccess, hive, view, subKey, physical);
            var walked = Walk(hive, physical, followSystemLinkAtLast: false);
            if (walked.Error is { } error)
            {
                throw Error(error, hive, view, subKey);
            }

            var key = walked.Key!;
            if (key.LinkKind == RegistryLinkKind.System)
            {
                throw Error(IoErrorKind.WrongEntryType, hive, view, subKey, "A system link is not an object of an action.");
            }

            return !walked.Denied && !(access == RegistryAccess.DeleteKey ? key.DeleteDenied : key.WriteDenied);
        }
    }

    // ---- IRegistry: mutations ----

    public bool TryCreateKey(RegistryHive hive, RegistryView view, string subKey)
    {
        lock (_gate)
        {
            if (KeyExists(hive, view, subKey))
            {
                return false;
            }

            CreateKey(hive, view, subKey);
            return true;
        }
    }

    public bool TryCreateValue(RegistryHive hive, RegistryView view, string subKey, string name, RegistryValueBytes bytes, IRegistryBatch? batch = null)
    {
        var physical = MutablePhysical(hive, view, subKey);
        lock (_gate)
        {
            if (GetValueBytes(hive, view, subKey, name) is not null)
            {
                return false;
            }

            Mutate(FakeRegistryOperation.SetValue, MutationKind.SetRegistryValue, hive, view, subKey, physical, name, () =>
            {
                var key = WritableKey(hive, view, subKey, physical);
                key.Values.Add(name, new StoredValue(name, bytes.TypeCode, bytes.Data.ToArray()));
                key.LastWriteUtc = Now();
            });
            return true;
        }
    }

    public void CreateKey(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = MutablePhysical(hive, view, subKey);
        Mutate(FakeRegistryOperation.CreateKey, MutationKind.CreateRegistryKey, hive, view, subKey, physical, null, () =>
            ContentKey(hive, view, subKey, physical, create: true));
    }

    public void SetValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        ArgumentNullException.ThrowIfNull(value);
        var physical = MutablePhysical(hive, view, subKey);
        Mutate(FakeRegistryOperation.SetValue, MutationKind.SetRegistryValue, hive, view, subKey, physical, valueName, () =>
        {
            var key = WritableKey(hive, view, subKey, physical);
            var storedName = key.Values.TryGetValue(valueName, out var existing) ? existing.Name : valueName;
            var (type, data) = RegistryValueCodec.Encode(value);
            key.Values[valueName] = new StoredValue(storedName, type, data);
            key.LastWriteUtc = Now();
        });
    }

    public void DeleteValue(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        ArgumentNullException.ThrowIfNull(valueName);
        var physical = MutablePhysical(hive, view, subKey);
        Mutate(FakeRegistryOperation.DeleteValue, MutationKind.DeleteRegistryValue, hive, view, subKey, physical, valueName, () =>
        {
            var key = WritableKey(hive, view, subKey, physical);
            if (!key.Values.Remove(valueName))
            {
                throw Error(IoErrorKind.NotFound, hive, view, subKey, $"Value '{valueName}' does not exist.");
            }
        });
    }

    public void DeleteKeyTree(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = MutablePhysical(hive, view, subKey);
        Mutate(FakeRegistryOperation.DeleteKeyTree, MutationKind.DeleteRegistryKeyTree, hive, view, subKey, physical, null, () =>
        {
            // The last segment is never followed: a link is deleted as a link (Foreign) or refused (System).
            var walked = Walk(hive, physical, followSystemLinkAtLast: false);
            if (walked.Error is { } error)
            {
                throw Error(error, hive, view, subKey);
            }

            _physicalTarget = walked.PhysicalKey;
            var key = walked.Key!;
            if (key.LinkKind == RegistryLinkKind.System)
            {
                throw Error(IoErrorKind.WrongEntryType, hive, view, subKey, "A system link (part of the Windows layout) cannot be deleted.");
            }

            if (walked.Denied || AnyDenied(key))
            {
                throw Error(IoErrorKind.AccessDenied, hive, view, subKey, "A key in the subtree is not accessible.");
            }

            if (_partialDeletes.Remove(FaultKey(FakeRegistryOperation.DeleteKeyTree, hive, physical), out var partial))
            {
                // Bottom-up, like the real deleter, until the budget is spent; then the failure.
                var budget = partial.DeletedKeys;
                DeletePostOrder(key, ref budget);
                throw Error(partial.Kind, hive, view, subKey, "Injected failure in the middle of the tree.");
            }

            // Link keys inside the tree are leaves here: removing them never reaches their targets.
            key.Parent!.SubKeys.Remove(key.Name);
            key.Parent = null;
        });
    }

    /// <summary>Deletes keys of the tree bottom-up while the budget lasts. Caller holds the lock.</summary>
    private static void DeletePostOrder(Key key, ref int budget)
    {
        foreach (var child in key.SubKeys.Values.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (budget == 0)
            {
                return;
            }

            DeletePostOrder(child, ref budget);
        }

        if (budget == 0 || key.SubKeys.Count > 0)
        {
            return;
        }

        key.Parent!.SubKeys.Remove(key.Name);
        key.Parent = null;
        budget--;
    }

    // ---- internals ----

    private void Mutate(
        FakeRegistryOperation operation,
        MutationKind kind,
        RegistryHive hive,
        RegistryView view,
        string subKey,
        string[] physical,
        string? detail,
        Action body)
    {
        var target = Logical(hive, subKey);
        lock (_gate)
        {
            _physicalTarget = null;
            try
            {
                Begin(operation, hive, view, subKey, physical);
                body();
            }
            catch (SystemIoException e)
            {
                Log.Record(kind, target, view, detail, e.Kind, _physicalTarget);
                throw;
            }

            Log.Record(kind, target, view, detail, physicalTarget: _physicalTarget);
        }
    }

    /// <summary>Counts the call and throws an injected fault if any. Caller holds the lock.</summary>
    private void Begin(FakeRegistryOperation operation, RegistryHive hive, RegistryView view, string subKey, string[] physical)
    {
        _calls[operation] = _calls.GetValueOrDefault(operation) + 1;
        if (operation is FakeRegistryOperation.KeyExists or FakeRegistryOperation.GetKeyInfo or FakeRegistryOperation.GetSubKeyNames
            or FakeRegistryOperation.GetValueNames or FakeRegistryOperation.GetValue or FakeRegistryOperation.GetValueBytes
            or FakeRegistryOperation.HasAccess)
        {
            _queries.Add(new RegistryQuery(operation, hive, view, subKey));
        }

        var faultKey = FaultKey(operation, hive, physical);
        if (_faults.TryGetValue(faultKey, out var fault))
        {
            if (fault.Remaining <= 1)
            {
                _faults.Remove(faultKey);
            }
            else
            {
                _faults[faultKey] = (fault.Kind, fault.Remaining - 1);
            }

            throw Error(fault.Kind, hive, view, subKey, "Injected fault.");
        }
    }

    /// <summary>
    /// Key whose contents are read or changed: System links followed (also as the last segment), a Foreign link as the last
    /// segment — WrongEntryType; NotFound / LinkInPath / AccessDenied otherwise. Sets the PhysicalTarget. Caller holds the lock.
    /// </summary>
    private Key ContentKey(RegistryHive hive, RegistryView view, string subKey, string[] physical, bool create = false)
    {
        var walked = Walk(hive, physical, followSystemLinkAtLast: true, create);
        if (walked.Error is { } error)
        {
            throw Error(error, hive, view, subKey);
        }

        _physicalTarget = walked.PhysicalKey;
        var key = walked.Key!;
        if (key.LinkKind == RegistryLinkKind.Foreign)
        {
            throw Error(IoErrorKind.WrongEntryType, hive, view, subKey, "The key is a foreign registry link; it is never followed.");
        }

        return walked.Denied ? throw Error(IoErrorKind.AccessDenied, hive, view, subKey) : key;
    }

    /// <summary><see cref="ContentKey"/> whose values may be changed (<see cref="DenyWrite"/>). Caller holds the lock.</summary>
    private Key WritableKey(RegistryHive hive, RegistryView view, string subKey, string[] physical)
    {
        var key = ContentKey(hive, view, subKey, physical);
        return key.WriteDenied ? throw Error(IoErrorKind.AccessDenied, hive, view, subKey, "Values of the key cannot be written.") : key;
    }

    /// <summary>Setup counterpart of <see cref="ContentKey"/>: creates keys, ignores denial, errors are setup errors.</summary>
    private Key SetupKey(RegistryHive hive, RegistryView view, string subKey, string[] physical)
    {
        var walked = Walk(hive, physical, followSystemLinkAtLast: true, create: true, ignoreDenied: true);
        if (walked.Error is not null || walked.Key!.LinkKind == RegistryLinkKind.Foreign)
        {
            throw new InvalidOperationException($"Setup: '{Display(hive, view, subKey)}' goes through or is a foreign link.");
        }

        return walked.Key;
    }

    /// <summary>
    /// Walks the view-mapped physical path segment by segment (ADR-009 p.6): a System link is followed to its target, a Foreign
    /// link in an intermediate segment is LinkInPath; the last segment is followed only if it is a System link and
    /// <paramref name="followSystemLinkAtLast"/>. With <paramref name="create"/> missing keys are created (a denied ancestor —
    /// AccessDenied unless <paramref name="ignoreDenied"/>). Denied keys along the way (and the key) set Denied. Caller holds the lock.
    /// </summary>
    private Walked Walk(RegistryHive hive, string[] physical, bool followSystemLinkAtLast, bool create = false, bool ignoreDenied = false)
    {
        var remaining = physical.ToList();
        var path = new List<string>();
        var key = _hives[hive];
        var denied = key.Denied;
        var hops = 0;
        var i = 0;
        while (i < remaining.Count)
        {
            if (!key.SubKeys.TryGetValue(remaining[i], out var child))
            {
                if (!create)
                {
                    return Walked.Failed(IoErrorKind.NotFound);
                }

                if (denied && !ignoreDenied)
                {
                    return Walked.Failed(IoErrorKind.AccessDenied);
                }

                child = new Key(remaining[i], key) { LastWriteUtc = Now() };
                key.SubKeys[remaining[i]] = child;
            }

            var isLast = i == remaining.Count - 1;
            if (child.LinkKind == RegistryLinkKind.Foreign && !isLast)
            {
                return Walked.Failed(IoErrorKind.LinkInPath);
            }

            if (child.LinkKind == RegistryLinkKind.System && (!isLast || followSystemLinkAtLast))
            {
                if (++hops > MaxLinkHops)
                {
                    return Walked.Failed(IoErrorKind.Other);
                }

                // System links in the fake always point into \REGISTRY\MACHINE (HKCU\Software\Classes is not modelled as a link).
                var target = child.LinkTarget!;
                if (!target.StartsWith(MachineLinkPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return Walked.Failed(IoErrorKind.NotFound);
                }

                denied |= child.Denied;
                remaining = [.. target[MachineLinkPrefix.Length..].Split('\\'), .. remaining.Skip(i + 1)];
                hive = RegistryHive.LocalMachine;
                key = _hives[hive];
                denied |= key.Denied;
                path.Clear();
                i = 0;
                continue;
            }

            key = child;
            denied |= key.Denied;
            path.Add(key.Name);
            i++;
        }

        return new Walked(key, null, denied, hive, path);
    }

    private static bool AnyDenied(Key key) => key.Denied || key.DeleteDenied || key.SubKeys.Values.Any(AnyDenied);

    private static string[] MutablePhysical(RegistryHive hive, RegistryView view, string subKey)
    {
        var physical = Physical(hive, view, subKey);
        if (subKey.Length == 0)
        {
            throw new ArgumentException("Mutating operations require a non-empty subKey (the hive root cannot be changed).", nameof(subKey));
        }

        return physical;
    }

    /// <summary>Validates arguments and maps the logical subKey to the physical path in the hive (links not resolved).</summary>
    private static string[] Physical(RegistryHive hive, RegistryView view, string subKey)
    {
        if (!Enum.IsDefined(hive))
        {
            throw new ArgumentOutOfRangeException(nameof(hive), hive, "Undefined registry hive.");
        }

        if (!Enum.IsDefined(view))
        {
            throw new ArgumentOutOfRangeException(nameof(view), view, "Undefined registry view.");
        }

        ArgumentNullException.ThrowIfNull(subKey);
        if (subKey.Length == 0)
        {
            return [];
        }

        if (subKey.Split('\\').Any(s => s.Length == 0))
        {
            throw new ArgumentException($"subKey must not have leading/trailing '\\' or empty segments: '{subKey}'.", nameof(subKey));
        }

        // The single view mapping shared with Platform (ADR-009 p.8, F-003 FR-25).
        return RegistryViewMapping.ToPhysical(hive, view, subKey).Split('\\');
    }

    private static string FaultKey(FakeRegistryOperation operation, RegistryHive hive, string[] physical) =>
        $"{operation}|{hive}|{string.Join('\\', physical)}";

    private static string HiveName(RegistryHive hive) => hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";

    private static string Logical(RegistryHive hive, string subKey) =>
        subKey.Length == 0 ? HiveName(hive) : $@"{HiveName(hive)}\{subKey}";

    private static string Display(RegistryHive hive, RegistryView view, string subKey)
    {
        var name = $"{HiveName(hive)}[{(view == RegistryView.Registry64 ? "64" : "32")}]";
        return subKey.Length == 0 ? name : $@"{name}\{subKey}";
    }

    private static SystemIoException Error(IoErrorKind kind, RegistryHive hive, RegistryView view, string subKey, string? message = null) =>
        new(kind, Display(hive, view, subKey), message);

    /// <summary>Result of <see cref="Walk"/>: the key (stored names in Path, in the final Hive) or the error.</summary>
    private readonly record struct Walked(Key? Key, IoErrorKind? Error, bool Denied, RegistryHive Hive, IReadOnlyList<string> Path)
    {
        public string PhysicalKey => Path.Count == 0 ? HiveName(Hive) : $@"{HiveName(Hive)}\{string.Join('\\', Path)}";

        public static Walked Failed(IoErrorKind error) => new(null, error, false, default, []);
    }

    /// <summary>A value as the registry stores it: name in its stored case, type code, exact bytes.</summary>
    private sealed record StoredValue(string Name, uint Type, byte[] Data);

    private sealed class Key(string name, Key? parent)
    {
        public string Name { get; } = name;

        public Key? Parent { get; set; } = parent;

        public Dictionary<string, Key> SubKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, StoredValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Denied { get; set; }

        public bool DeleteDenied { get; set; }

        public bool WriteDenied { get; set; }

        public DateTimeOffset LastWriteUtc { get; set; }

        /// <summary>None for an ordinary key; a link key is a leaf without subkeys or values.</summary>
        public RegistryLinkKind LinkKind { get; init; }

        /// <summary>Raw SymbolicLinkValue of a link key.</summary>
        public string? LinkTarget { get; init; }
    }
}
