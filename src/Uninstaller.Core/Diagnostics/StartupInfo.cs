namespace Uninstaller.Core.Diagnostics;

/// <summary>The first record of every run (F-086 FR-4). Collected by App: Core does not read the system.</summary>
public sealed record StartupInfo(string AppVersion, string OsDescription, bool Is64BitProcess, bool IsElevated);
