using Uninstaller.Contracts;

namespace Uninstaller.Platform.IntegrationTests.Contracts;

// F-003 FR-14, AC-15: the shared contract set on Platform, inside the S-17 sandbox. The same sets run on the fakes in Core.Tests.

public sealed class RealFileSystemContractTests() : FileSystemContractTests(() => new RealFileSystemWorld(forceSegmentWalk: false));

/// <summary>FR-21: the same set with the segment-by-segment fallback forced for every mutation.</summary>
public sealed class RealFileSystemSegmentWalkContractTests() : FileSystemContractTests(() => new RealFileSystemWorld(forceSegmentWalk: true));

public sealed class RealRegistryContractTests() : RegistryContractTests(() => new RealRegistryWorld());

/// <summary>Read-only probes of the machine's HKLM (nothing is changed).</summary>
public sealed class RealRegistryWow64ContractTests() : RegistryWow64ContractTests(() => new RealRegistryWorld());

public sealed class RealSystemEnvironmentContractTests() : SystemEnvironmentContractTests(() => new RealEnvironmentWorld());
