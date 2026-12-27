using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;
using Uninstaller.Core.Updates;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Testing.Scenarios;

/// <summary>F-081 on fakes: network, clock, processes and files (S-17). The key pair is generated per world.</summary>
public sealed class UpdateWorld : IDisposable
{
    public const string ManifestUrl = "https://updates.example.test/manifest.json";
    public const string PackageUrl = "https://updates.example.test/setup.exe";
    public const string Folder = @"C:\ProgramData\Uninstaller\updates";

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public UpdateWorld()
    {
        Time = TestClock.Create();
        Fs = new FakeFileSystem(time: Time);
        Fs.AddDirectory(@"C:\ProgramData");
        var environment = new FakeSystemEnvironment().SetKnownFolder(KnownFolder.ProgramData, @"C:\ProgramData");
        environment.SetKnownFolder(KnownFolder.SystemDrive, @"C:\");
        Data = new DataDirectory(Fs, environment, Time, NullLogger<DataDirectory>.Instance);
        Settings = new SettingsStore(Fs, environment, Data, Time, NullLogger<SettingsStore>.Instance);
        Settings.LoadAsync().GetAwaiter().GetResult();
        Files = new FakeUpdateFiles(Fs);
        Config = new UpdateConfig(new Uri(ManifestUrl), PublicKey, new AppVersion(1, 0, 0));
        Folders = new UpdateFolder(Fs, Data, NullLogger<UpdateFolder>.Instance);
    }

    public FakeTimeProvider Time { get; }

    public FakeFileSystem Fs { get; }

    public DataDirectory Data { get; }

    public SettingsStore Settings { get; }

    public FakeUpdateTransport Transport { get; } = new();

    public FakeUpdateFiles Files { get; }

    public FakeProcessRunner Runner { get; } = new();

    public UpdateJournal Journal { get; } = new();

    public UpdateGate Gate { get; } = new();

    public UpdateFolder Folders { get; }

    public UpdateConfig Config { get; set; }

    public byte[] PublicKey => _key.ExportSubjectPublicKeyInfo();

    public byte[] Package { get; } = Encoding.ASCII.GetBytes("pretend installer 2.0.0");

    public UpdateChecker Checker() => new(Config, Settings, Transport, Time, NullLogger<UpdateChecker>.Instance);

    public UpdateDownloader Downloader() => new(Config, Folders, Files, Transport, Time, NullLogger<UpdateDownloader>.Instance);

    public UpdateInstaller Installer() => new(Config, Folders, Files, Runner, Gate, Journal, NullLogger<UpdateInstaller>.Instance);

    public UpdateManifest Manifest(string version = "2.0.0")
    {
        AppVersion.TryParse(version, out var parsed);
        return new UpdateManifest(parsed, new Uri(PackageUrl), Convert.ToHexStringLower(SHA256.HashData(Package)), Package.Length, "ru notes", "en notes");
    }

    /// <summary>The signed body; any field can be replaced.</summary>
    public byte[] Body(string version = "2.0.0", string url = PackageUrl, long? size = null, string product = "Uninstaller") =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 1,
            product,
            version,
            url,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(Package)),
            size = size ?? Package.Length,
            notes = new { ru = "ru notes", en = "en notes" },
        });

    public byte[] Envelope(byte[] body, byte[]? signedBody = null, ECDsa? signer = null) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        manifest = Convert.ToBase64String(body),
        signature = Convert.ToBase64String((signer ?? _key).SignData(signedBody ?? body, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
    });

    /// <summary>The server offers <paramref name="version"/> and the matching package.</summary>
    public void Publish(string version = "2.0.0")
    {
        Transport.Ok(ManifestUrl, Envelope(Body(version)));
        Transport.Ok(PackageUrl, Package);
    }

    public void Dispose()
    {
        Settings.Dispose();
        _key.Dispose();
    }

    public sealed class UpdateGate : IUpdateInstallGate
    {
        public bool Blocked { get; set; }

        public Task<bool> IsBlockedAsync() => Task.FromResult(Blocked);
    }

    public sealed class UpdateJournal : IJournal
    {
        public List<JournalEntry> Entries { get; } = [];

        public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.FromResult(JournalWriteResult.Success);
        }

        public Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult(JournalReadResult.Empty);
    }
}
