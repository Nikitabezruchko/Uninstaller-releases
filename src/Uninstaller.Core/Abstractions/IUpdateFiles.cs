namespace Uninstaller.Core.Abstractions;

/// <summary>F-081: the two file operations of the downloaded package. Failures are <see cref="SystemIoException"/>.</summary>
public interface IUpdateFiles
{
    /// <summary>Create-new, no shared write access; anything existing at the path — SystemIoException.</summary>
    Stream CreateNew(string path);

    /// <summary>Read only, shared for reading only (nobody can write, delete or rename it while open). A link, a directory or a
    /// file with several hard links is refused.</summary>
    IPinnedFile OpenPinned(string path);
}

public interface IPinnedFile : IDisposable
{
    Stream Content { get; }
}
