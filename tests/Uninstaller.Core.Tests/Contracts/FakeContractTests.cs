using Uninstaller.Contracts;

namespace Uninstaller.Core.Tests.Contracts;

// F-003 FR-14, AC-15: the shared contract set on the fakes. The same sets run on Platform in Platform.IntegrationTests.

public sealed class FakeFileSystemContractTests() : FileSystemContractTests(() => new FakeFileSystemWorld());

public sealed class FakeRegistryContractTests() : RegistryContractTests(() => new FakeRegistryWorld());

public sealed class FakeRegistryWow64ContractTests() : RegistryWow64ContractTests(() => new FakeRegistryWorld());

public sealed class FakeSystemEnvironmentContractTests() : SystemEnvironmentContractTests(() => new FakeEnvironmentWorld());
