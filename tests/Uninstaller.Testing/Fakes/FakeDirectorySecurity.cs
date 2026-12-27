namespace Uninstaller.Testing.Fakes;

/// <summary>Rights recorded by <see cref="FakeFileSystem"/> for a protected directory.</summary>
public enum FakeAccessRights
{
    ReadAndExecute,
    FullControl,
}

/// <summary>One allow rule: principal "SYSTEM", "Administrators" or "Users".</summary>
public sealed record FakeAccessRule(string Principal, FakeAccessRights Rights);

/// <summary>Security of a directory created by CreateProtectedDirectory (FR-13, AC-19).</summary>
public sealed record FakeDirectorySecurity(bool InheritanceDisabled, string Owner, IReadOnlyList<FakeAccessRule> Rules);
