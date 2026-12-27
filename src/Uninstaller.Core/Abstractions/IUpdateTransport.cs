namespace Uninstaller.Core.Abstractions;

/// <summary>ADR-016 p.6: ONE HTTP GET without automatic redirects; Core checks every hop.</summary>
public interface IUpdateTransport
{
    Task<IUpdateResponse> GetAsync(Uri url, string userAgent, CancellationToken cancellationToken);
}

public interface IUpdateResponse : IDisposable
{
    int Status { get; }

    Uri? Location { get; }

    long? Length { get; }

    Stream Body { get; }
}
