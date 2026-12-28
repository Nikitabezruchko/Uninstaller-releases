namespace Uninstaller.Core.Abstractions;

/// <summary>F-094 FR-5: ONE HTTPS POST of a report; redirects are never followed.</summary>
public interface IReportTransport
{
    /// <summary>Null — no connection (or the server did not answer). Cancellation is thrown.</summary>
    Task<ReportResponse?> PostAsync(
        Uri url, ReadOnlyMemory<byte> zip, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);
}

/// <param name="Body">The beginning of the response body.</param>
public sealed record ReportResponse(int Status, string Body);

/// <summary>F-094: files the user chose or asked for. Nothing is overwritten or deleted.</summary>
public interface IReportFiles
{
    /// <summary>The whole file picked by the user; null when it is larger than <paramref name="maxBytes"/> or cannot be read.</summary>
    byte[]? Read(string path, int maxBytes);

    /// <summary>Creates a new file "name.zip" (or "name-2.zip", ...) in the folder.</summary>
    /// <returns>The full path.</returns>
    /// <exception cref="SystemIoException">The file cannot be created.</exception>
    string SaveNew(string folder, string name, ReadOnlyMemory<byte> content);
}
