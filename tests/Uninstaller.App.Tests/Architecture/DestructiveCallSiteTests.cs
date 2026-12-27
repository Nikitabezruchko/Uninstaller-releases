using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Safety;

namespace Uninstaller.App.Tests.Architecture;

/// <summary>
/// ADR-010 p.7 (О-6 P-01, S-12): destructive primitives are called in Core and App only from removal/quarantine; Move also from
/// an explicit list. Reads the IL of the assemblies (call/callvirt/ldftn/ldvirtftn/newobj). The owner of a call is the outermost
/// type, so lambdas and async state machines count for their class. Extending the lists needs a safety review.
/// </summary>
public sealed class DestructiveCallSiteTests
{
    private static readonly string[] AllowedNamespaces = ["Uninstaller.Core.Removal", "Uninstaller.Core.Quarantine"];

    /// <summary>
    /// F-086 (P-06, safety review required): the rotation of the application's OWN log files deletes with DeleteFile and nothing else.
    /// It is not a removal of program leftovers; its protection (strict name, one level, no links) is tested in LogRetentionTests.
    /// </summary>
    private const string LogRetentionType = "Uninstaller.Core.Diagnostics.LogRetention";

    private const string UpdateFolderType = "Uninstaller.Core.Updates.UpdateFolder";
    private const string SeenProgramsType = "Uninstaller.Core.Settings.SeenProgramsStore";

    private static readonly string[] MoveAllowedTypes = ["Uninstaller.Core.Storage.DataDirectory", "Uninstaller.Core.Settings.SettingsStore"];

    private static readonly (string Type, string[] Methods)[] Destructive =
    [
        (typeof(IFileSystem).FullName!, FileOperations()),
        (typeof(IRegistry).FullName!, RegistryOperations()),
        ("Uninstaller.Platform.FileSystem.WindowsFileSystem", FileOperations()),
        ("Uninstaller.Platform.Registry.WindowsRegistry", RegistryOperations()),
        ("System.IO.File", ["Delete", "Move", "Replace"]),
        ("System.IO.Directory", ["Delete", "Move"]),
        ("System.IO.FileSystemInfo", ["Delete"]),
        ("System.IO.FileInfo", ["Delete", "MoveTo", "Replace"]),
        ("System.IO.DirectoryInfo", ["Delete", "MoveTo"]),
        ("Microsoft.Win32.RegistryKey", ["DeleteValue", "DeleteSubKey", "DeleteSubKeyTree", "SetValue"]),
        (typeof(IServiceManager).FullName!, ServiceOperations()),
        ("Uninstaller.Platform.Services.WindowsServiceManager", ServiceOperations()),
        (typeof(ITaskScheduler).FullName!, TaskOperations()),
        ("Uninstaller.Platform.Tasks.WindowsTaskScheduler", TaskOperations()),
        (typeof(IFirewall).FullName!, FirewallOperations()),
        ("Uninstaller.Platform.Firewall.WindowsFirewall", FirewallOperations()),
        (typeof(IPendingFileRenames).FullName!, PendingOperations()),
        ("Uninstaller.Platform.FileSystem.WindowsPendingFileRenames", PendingOperations()),
    ];

    private static string[] FileOperations() =>
        ["DeleteFile", "DeleteEmptyDirectory", "DeleteReparsePoint", "Move", "MoveToQuarantine", "CreateRestoreDirectory", "MoveFromQuarantine", "WriteAllBytesAtomic", "CreateProtectedDirectory"];

    private static string[] ServiceOperations() => ["StopAsync", "DeleteAsync", "CreateAsync"];

    private static string[] TaskOperations() => ["DeleteAsync", "RegisterAsync"];

    private static string[] FirewallOperations() => ["RemoveAsync", "AddAsync"];

    private static string[] PendingOperations() => ["Schedule"];

    private static string[] RegistryOperations() => ["DeleteKeyTree", "DeleteValue", "SetValue", "TryCreateKey", "TryCreateValue"];

    [Fact]
    public void CoreAndApp_CallDestructivePrimitives_OnlyFromRemovalAndQuarantine()
    {
        var calls = new[] { typeof(SafetyGuard).Assembly, typeof(CompositionRoot).Assembly, typeof(Platform.Registry.WindowsRegistry).Assembly }
            .SelectMany(a => FindCalls(a.Location))
            .ToList();
        var violations = calls.Where(call => !IsAllowed(call)).Select(call => $"{call.Owner} -> {call.Target}").ToList();

        Assert.Empty(violations);

        // The known allowed callers are seen in the real assemblies — the scan of Core works, not only of the fixture.
        Assert.Contains(calls, call => call.Owner == MoveAllowedTypes[0] && call.Target.EndsWith(".Move", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Owner == MoveAllowedTypes[1] && call.Target.EndsWith(".Move", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Owner == UpdateFolderType && call.Target.EndsWith(".DeleteFile", StringComparison.Ordinal));
    }

    /// <summary>The removal never writes the registry itself: values and keys leave only through the quarantine (S-12).</summary>
    [Fact]
    public void Removal_NeverWritesTheRegistryDirectly()
    {
        var writes = FindCalls(typeof(SafetyGuard).Assembly.Location, t => t.StartsWith(typeof(IRegistry).FullName + ".", StringComparison.Ordinal)
                && new[] { ".SetValue", ".DeleteValue", ".DeleteKeyTree", ".CreateKey", ".TryCreateKey", ".TryCreateValue" }.Any(m => t.EndsWith(m, StringComparison.Ordinal)))
            .ToList();

        Assert.Contains(writes, c => c.Owner == "Uninstaller.Core.Shell.ExplorerMenuRegistrar"); // the scan does see such calls
        Assert.DoesNotContain(writes, c => c.Owner.StartsWith("Uninstaller.Core.Removal.", StringComparison.Ordinal));
    }

    /// <summary>F-078: the own keys of the Explorer menu are written by the registrar only, and the registrar is used by the sync only;
    /// F-090 FR-8: the uninstaller of the application may additionally call Remove, never Apply.</summary>
    [Fact]
    public void ExplorerMenuRegistrar_IsUsedOnlyByExplorerMenuSync()
    {
        var users = new[] { typeof(SafetyGuard).Assembly, typeof(CompositionRoot).Assembly }
            .SelectMany(a => FindCalls(a.Location, t => t.StartsWith("Uninstaller.Core.Shell.ExplorerMenuRegistrar.", StringComparison.Ordinal)
                && (t.EndsWith(".Apply", StringComparison.Ordinal) || t.EndsWith(".Remove", StringComparison.Ordinal))))
            .ToList();

        Assert.NotEmpty(users);
        Assert.All(users, c => Assert.True(c.Owner == "Uninstaller.App.Shell.ExplorerMenuSync"
            || (c.Owner == "Uninstaller.App.Startup.MaintenanceCommand" && c.Target.EndsWith(".Remove", StringComparison.Ordinal)),
            $"{c.Owner} calls {c.Target}"));
    }

    /// <summary>F-086: in Core.Diagnostics DeleteFile is called by LogRetention only, and nothing else destructive is called at all.</summary>
    [Fact]
    public void Diagnostics_CallDeleteFile_OnlyFromLogRetention()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location)
            .Where(call => call.Owner.StartsWith("Uninstaller.Core.Diagnostics.", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(calls); // the scan sees LogRetention
        Assert.All(calls, call =>
        {
            Assert.Equal(LogRetentionType, call.Owner);
            Assert.Equal($"{typeof(IFileSystem).FullName}.DeleteFile", call.Target);
        });
    }

    [Fact]
    public void Quarantine_OnlyRegistryQuarantineCanDeleteRegistryItems()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location)
            .Where(call => call.Owner.StartsWith("Uninstaller.Core.Quarantine.", StringComparison.Ordinal)
                && call.Target.StartsWith(typeof(IRegistry).FullName + ".", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call =>
        {
            if (call.Target.EndsWith(".TryCreateKey", StringComparison.Ordinal) || call.Target.EndsWith(".TryCreateValue", StringComparison.Ordinal))
            {
                Assert.Equal("Uninstaller.Core.Quarantine.RegistryRestore", call.Owner);
                return;
            }

            Assert.Equal("Uninstaller.Core.Quarantine.RegistryQuarantine", call.Owner);
            Assert.Contains(call.Target, new[] { $"{typeof(IRegistry).FullName}.DeleteKeyTree", $"{typeof(IRegistry).FullName}.DeleteValue" });
        });
    }

    [Fact]
    public void ReconcileRules_OnlyReadRegistryAndFiles()
    {
        var writes = new[] { typeof(IRegistry), typeof(IFileSystem) }
            .SelectMany(type => type.GetMethods().Where(m => m.ReturnType == typeof(void) || m.Name.StartsWith("TryCreate", StringComparison.Ordinal))
                .Select(m => $"{type.FullName}.{m.Name}")).ToHashSet(StringComparer.Ordinal);
        Assert.Contains($"{typeof(IRegistry).FullName}.SetValue", writes);
        Assert.Contains($"{typeof(IFileSystem).FullName}.AppendLine", writes);
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location, writes.Contains);
        Assert.DoesNotContain(calls, call => call.Owner.EndsWith("ReconcileRule", StringComparison.Ordinal));
    }

    /// <summary>F-050: stopping and deleting a service only from <c>ServiceQuarantine</c> (after a flushed Planned and a verified copy); creating only from <c>ServiceRestore</c>.</summary>
    [Fact]
    public void Quarantine_OnlyServiceQuarantineStopsAndDeletes_OnlyServiceRestoreCreates()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location)
            .Where(call => call.Target.StartsWith(typeof(IServiceManager).FullName + ".", StringComparison.Ordinal)
                && ServiceOperations().Any(m => call.Target.EndsWith("." + m, StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call =>
        {
            var create = call.Target.EndsWith(".CreateAsync", StringComparison.Ordinal);
            Assert.Equal(create ? "Uninstaller.Core.Quarantine.ServiceRestore" : "Uninstaller.Core.Quarantine.ServiceQuarantine", call.Owner);
        });
        Assert.Contains(calls, call => call.Target.EndsWith(".DeleteAsync", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Target.EndsWith(".StopAsync", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Target.EndsWith(".CreateAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void ReconcileRules_NeverStopDeleteOrCreateServices()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location, t => t.StartsWith(typeof(IServiceManager).FullName + ".", StringComparison.Ordinal)
            && ServiceOperations().Any(m => t.EndsWith("." + m, StringComparison.Ordinal)));
        Assert.DoesNotContain(calls, call => call.Owner.EndsWith("ReconcileRule", StringComparison.Ordinal));
    }

    /// <summary>F-051: deleting a task only from <c>TaskQuarantine</c> (after a flushed Planned and a verified copy); creating only from <c>TaskRestore</c>.</summary>
    [Fact]
    public void Quarantine_OnlyTaskQuarantineDeletes_OnlyTaskRestoreRegisters()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location)
            .Where(call => call.Target.StartsWith(typeof(ITaskScheduler).FullName + ".", StringComparison.Ordinal)
                && TaskOperations().Any(m => call.Target.EndsWith("." + m, StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call =>
        {
            var register = call.Target.EndsWith(".RegisterAsync", StringComparison.Ordinal);
            Assert.Equal(register ? "Uninstaller.Core.Quarantine.TaskRestore" : "Uninstaller.Core.Quarantine.TaskQuarantine", call.Owner);
        });
        Assert.Contains(calls, call => call.Target.EndsWith(".DeleteAsync", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Target.EndsWith(".RegisterAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void ReconcileRules_NeverDeleteOrRegisterTasks()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location, t => t.StartsWith(typeof(ITaskScheduler).FullName + ".", StringComparison.Ordinal)
            && TaskOperations().Any(m => t.EndsWith("." + m, StringComparison.Ordinal)));
        Assert.DoesNotContain(calls, call => call.Owner.EndsWith("ReconcileRule", StringComparison.Ordinal));
    }

    /// <summary>F-052: removing a firewall rule only from <c>FirewallQuarantine</c> (after a flushed Planned and a verified copy); creating only from <c>FirewallRestore</c>.</summary>
    [Fact]
    public void Quarantine_OnlyFirewallQuarantineRemoves_OnlyFirewallRestoreAdds()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location)
            .Where(call => call.Target.StartsWith(typeof(IFirewall).FullName + ".", StringComparison.Ordinal)
                && FirewallOperations().Any(m => call.Target.EndsWith("." + m, StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call =>
        {
            var add = call.Target.EndsWith(".AddAsync", StringComparison.Ordinal);
            Assert.Equal(add ? "Uninstaller.Core.Quarantine.FirewallRestore" : "Uninstaller.Core.Quarantine.FirewallQuarantine", call.Owner);
        });
        Assert.Contains(calls, call => call.Target.EndsWith(".RemoveAsync", StringComparison.Ordinal));
        Assert.Contains(calls, call => call.Target.EndsWith(".AddAsync", StringComparison.Ordinal));
    }

    [Fact]
    public void ReconcileRules_NeverRemoveOrAddFirewallRules()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location, t => t.StartsWith(typeof(IFirewall).FullName + ".", StringComparison.Ordinal)
            && FirewallOperations().Any(m => t.EndsWith("." + m, StringComparison.Ordinal)));
        Assert.DoesNotContain(calls, call => call.Owner.EndsWith("ReconcileRule", StringComparison.Ordinal));
    }

    /// <summary>F-055 (S-12 exception): files are deleted permanently by <c>QuarantineSession.DeleteChecked</c> only (a session of the permanent
    /// mode), and it is called only by <c>FileRemovalHandler</c>; the log rotation is the only other caller of the delete primitives.</summary>
    [Fact]
    public void Core_PermanentFileDeletion_OnlyQuarantineSessionDeleteChecked_CalledOnlyByFileRemovalHandler()
    {
        var core = typeof(SafetyGuard).Assembly.Location;
        var primitives = FindCalls(core, t => t.StartsWith(typeof(IFileSystem).FullName + ".", StringComparison.Ordinal)
            && (t.EndsWith(".DeleteFile", StringComparison.Ordinal) || t.EndsWith(".DeleteEmptyDirectory", StringComparison.Ordinal)
                || t.EndsWith(".DeleteReparsePoint", StringComparison.Ordinal))).ToList();
        Assert.Contains(primitives, call => call.Owner == "Uninstaller.Core.Quarantine.QuarantineSession");
        // F-041 (safety review required): the end of a quarantine item's life — slot trees via QuarantineTree, the emptied record shell
        // in QuarantinePurger — and nothing else; QuarantineTree is entered from QuarantinePurger only.
        Assert.All(primitives, call => Assert.True(
            call.Owner is "Uninstaller.Core.Quarantine.QuarantineSession" or "Uninstaller.Core.Quarantine.QuarantinePurger"
                or "Uninstaller.Core.Quarantine.QuarantineTree" or LogRetentionType or UpdateFolderType, call.Owner));
        Assert.Contains(primitives, call => call.Owner == "Uninstaller.Core.Quarantine.QuarantineTree");
        var treeDeletes = FindCalls(core, t => t.EndsWith("QuarantineTree.Delete", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(treeDeletes);
        Assert.All(treeDeletes, call => Assert.Equal("Uninstaller.Core.Quarantine.QuarantinePurger", call.Owner));

        var checkedDeletes = FindCalls(core, t => t.EndsWith("QuarantineSession.DeleteChecked", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(checkedDeletes);
        Assert.All(checkedDeletes, call => Assert.Equal("Uninstaller.Core.Removal.FileRemovalHandler", call.Owner));
    }

    /// <summary>F-055 R1-2: a quarantine session (the only place that can be opened in the permanent mode) is opened by <c>RemovalJournal</c> only,
    /// which opens it permanent only for a <c>PermanentDeleteConsent</c> the executor accepted.</summary>
    [Fact]
    public void OpenSession_IsCalledOnlyByRemovalJournal()
    {
        var calls = new[] { typeof(SafetyGuard).Assembly, typeof(CompositionRoot).Assembly, typeof(Platform.Registry.WindowsRegistry).Assembly }
            .SelectMany(a => FindCalls(a.Location, t => t.EndsWith(".OpenSession", StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Equal("Uninstaller.Core.Removal.RemovalJournal", call.Owner));
    }

    /// <summary>F-053 / ADR-014: a delayed rename is requested only from <c>PendingRebootQuarantine</c> (narrower than the Quarantine namespace).</summary>
    [Fact]
    public void Quarantine_OnlyPendingRebootQuarantine_SchedulesADelayedRename()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location)
            .Where(call => call.Target == $"{typeof(IPendingFileRenames).FullName}.Schedule")
            .ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Equal("Uninstaller.Core.Quarantine.PendingRebootQuarantine", call.Owner));
        var all = new[] { typeof(SafetyGuard).Assembly, typeof(CompositionRoot).Assembly, typeof(Platform.Registry.WindowsRegistry).Assembly }
            .SelectMany(a => FindCalls(a.Location, t => t.EndsWith(".Schedule", StringComparison.Ordinal) && t.Contains("PendingFileRenames", StringComparison.Ordinal)));
        Assert.All(all, call => Assert.Equal("Uninstaller.Core.Quarantine.PendingRebootQuarantine", call.Owner));
    }

    /// <summary>F-053 R2-2: the one delayed-rename import is reached only through its wrapper (IL, not text: <c>using static</c> or an alias cannot hide a call).</summary>
    [Fact]
    public void Platform_OnlyWindowsPendingFileRenames_CallsTheNativeRequest()
    {
        var calls = FindCalls(typeof(Platform.Registry.WindowsRegistry).Assembly.Location,
            t => t == "Uninstaller.Platform.Interop.PendingFileRenameNative.Request").ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Equal("Uninstaller.Platform.FileSystem.WindowsPendingFileRenames", call.Owner));
    }

    [Fact]
    public void ReconcileRules_NeverScheduleADelayedRename()
    {
        var calls = FindCalls(typeof(SafetyGuard).Assembly.Location, t => t.EndsWith(".Schedule", StringComparison.Ordinal) && t.Contains("PendingFileRenames", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, call => call.Owner.EndsWith("ReconcileRule", StringComparison.Ordinal));
    }

    /// <summary>Self-check: the detector does see a call (else an empty result proves nothing) — the fixture below, the lambda included.</summary>
    [Fact]
    public void Detector_FindsCallInFixture()
    {
        var calls = FindCalls(typeof(DestructiveCallSiteTests).Assembly.Location)
            .Where(call => call.Owner == typeof(ForbiddenCallFixture).FullName)
            .ToList();

        Assert.Contains(calls, call => call.Target == $"{typeof(IFileSystem).FullName}.DeleteFile");
        Assert.Contains(calls, call => call.Target == $"{typeof(IRegistry).FullName}.DeleteKeyTree");
        Assert.All(calls, call => Assert.False(IsAllowed(call)));
    }

    private static bool IsAllowed(DestructiveCall call)
    {
        if (AllowedNamespaces.Any(ns => call.Owner.StartsWith(ns + ".", StringComparison.Ordinal)))
        {
            return true;
        }

        if (call.Owner == LogRetentionType)
        {
            return call.Target == $"{typeof(IFileSystem).FullName}.DeleteFile";
        }

        // Its own list in the protected data folder, written with WriteAllBytesAtomic and nothing else.
        if (call.Owner == SeenProgramsType)
        {
            return call.Target == $"{typeof(IFileSystem).FullName}.WriteAllBytesAtomic";
        }

        // F-081 (P-69, safety review required): the updates folder deletes the application's OWN downloaded packages with DeleteFile
        // and nothing else (strict name, one level, no links: UpdateDownloaderTests).
        if (call.Owner == UpdateFolderType)
        {
            return call.Target == $"{typeof(IFileSystem).FullName}.DeleteFile";
        }

        // F-078 (SAFETY S-12 "own keys of the application"): the two constant HKCU keys of the Explorer menu item, nothing else.
        if (call.Owner == "Uninstaller.Core.Shell.ExplorerMenuRegistrar")
        {
            return call.Target == $"{typeof(IRegistry).FullName}.SetValue" || call.Target == $"{typeof(IRegistry).FullName}.DeleteKeyTree";
        }

        return MoveAllowedTypes.Contains(call.Owner) && (call.Target == $"{typeof(IFileSystem).FullName}.Move"
                || call.Target == $"{typeof(IFileSystem).FullName}.WriteAllBytesAtomic")
            || call.Owner == MoveAllowedTypes[0] && call.Target == $"{typeof(IFileSystem).FullName}.CreateProtectedDirectory";
    }

    private static List<DestructiveCall> FindCalls(string assemblyPath, Func<string, bool>? filter = null)
    {
        using var stream = System.IO.File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var result = new List<DestructiveCall>();
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            var owner = OutermostName(reader, type);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                foreach (var token in CallTokens(body.GetILReader()))
                {
                    if (Describe(reader, MetadataTokens.EntityHandle(token)) is { } target && (filter ?? IsDestructive)(target))
                    {
                        result.Add(new DestructiveCall(owner, target));
                    }
                }
            }
        }

        return result;
    }

    private static bool IsDestructive(string target) =>
        Destructive.Any(d => d.Methods.Any(m => target == $"{d.Type}.{m}"));

    /// <summary>Tokens of call/callvirt/newobj/ldftn/ldvirtftn; walks every instruction by its operand size.</summary>
    private static IEnumerable<int> CallTokens(BlobReader il)
    {
        while (il.RemainingBytes > 0)
        {
            int value = il.ReadByte();
            if (value == 0xFE)
            {
                value = 0xFE00 | il.ReadByte();
            }

            var opCode = OpCodesByValue[(ushort)value];
            if (opCode.OperandType == OperandType.InlineMethod)
            {
                yield return il.ReadInt32();
                continue;
            }

            SkipOperand(ref il, opCode.OperandType);
        }
    }

    private static void SkipOperand(ref BlobReader il, OperandType operand)
    {
        switch (operand)
        {
            case OperandType.InlineNone:
                break;
            case OperandType.ShortInlineBrTarget:
            case OperandType.ShortInlineI:
            case OperandType.ShortInlineVar:
                il.ReadByte();
                break;
            case OperandType.InlineVar:
                il.ReadInt16();
                break;
            case OperandType.InlineI8:
            case OperandType.InlineR:
                il.ReadInt64();
                break;
            case OperandType.InlineSwitch:
                var count = il.ReadInt32();
                for (var i = 0; i < count; i++)
                {
                    il.ReadInt32();
                }

                break;
            default:
                // InlineBrTarget, InlineField, InlineI, InlineSig, InlineString, InlineTok, InlineType, ShortInlineR.
                il.ReadInt32();
                break;
        }
    }

    private static readonly Dictionary<ushort, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => (ushort)o.Value);

    private static string? Describe(MetadataReader reader, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                var definition = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                return $"{FullName(reader, reader.GetTypeDefinition(definition.GetDeclaringType()))}.{reader.GetString(definition.Name)}";
            case HandleKind.MemberReference:
                var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
                return TypeName(reader, reference.Parent) is { } parent ? $"{parent}.{reader.GetString(reference.Name)}" : null;
            case HandleKind.MethodSpecification:
                return Describe(reader, reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method);
            default:
                return null;
        }
    }

    private static string? TypeName(MetadataReader reader, EntityHandle parent) => parent.Kind switch
    {
        HandleKind.TypeReference => FullName(reader, reader.GetTypeReference((TypeReferenceHandle)parent)),
        HandleKind.TypeDefinition => FullName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)parent)),
        _ => null,
    };

    private static string FullName(MetadataReader reader, TypeReference type)
    {
        var name = reader.GetString(type.Name);
        return type.ResolutionScope.Kind == HandleKind.TypeReference
            ? $"{FullName(reader, reader.GetTypeReference((TypeReferenceHandle)type.ResolutionScope))}+{name}"
            : Join(reader.GetString(type.Namespace), name);
    }

    private static string FullName(MetadataReader reader, TypeDefinition type)
    {
        var declaring = type.GetDeclaringType();
        var name = reader.GetString(type.Name);
        return declaring.IsNil ? Join(reader.GetString(type.Namespace), name) : $"{FullName(reader, reader.GetTypeDefinition(declaring))}+{name}";
    }

    private static string OutermostName(MetadataReader reader, TypeDefinition type)
    {
        while (!type.GetDeclaringType().IsNil)
        {
            type = reader.GetTypeDefinition(type.GetDeclaringType());
        }

        return Join(reader.GetString(type.Namespace), reader.GetString(type.Name));
    }

    private static string Join(string ns, string name) => ns.Length == 0 ? name : $"{ns}.{name}";

    private sealed record DestructiveCall(string Owner, string Target);
}

/// <summary>Never executed: gives <see cref="DestructiveCallSiteTests.Detector_FindsCallInFixture"/> calls to find.</summary>
internal static class ForbiddenCallFixture
{
    public static void DeleteDirectly(IFileSystem files) => files.DeleteFile(@"C:\never");

    public static Action DeleteInLambda(IRegistry registry) =>
        () => registry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, "never");
}
