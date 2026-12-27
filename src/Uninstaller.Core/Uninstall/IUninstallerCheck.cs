using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>What would be started to uninstall a program: the executable, or why there is none.</summary>
public sealed record UninstallerCheck(string? Executable, NativeReason? Reason)
{
    public bool Found => Executable is not null;

    /// <summary>F-057: it is certain that the program has no usable uninstaller. Neither <see cref="Found"/> nor this — unknown:
    /// a launcher or its method that was not found may be on a disconnected drive or not linked to the entry.</summary>
    public bool IsProvenAbsent => !Found && Reason is NativeReason.MissingCommand or NativeReason.MissingFile or NativeReason.UnsupportedType
        or NativeReason.InvalidFormat or NativeReason.RelativePath or NativeReason.UnexpandedPath or NativeReason.ProductNotRegistered
        or NativeReason.InvalidGameId;
}

/// <summary>F-058 FR-4: asks which uninstaller would be started, without starting anything or changing the system.</summary>
public interface IUninstallerCheck
{
    Task<UninstallerCheck> CheckAsync(InstalledProgram program, CancellationToken ct);
}

/// <summary>
/// The same choice of the method as in the workflow (<see cref="UninstallSession"/>): the first available method answers for the program. When none
/// is available, the first reason given by a method that knows the program.
/// </summary>
public sealed class UninstallerCheckChain(IEnumerable<INativeUninstallMethod> methods) : IUninstallerCheck
{
    private readonly INativeUninstallMethod[] _methods = [.. methods];

    public async Task<UninstallerCheck> CheckAsync(InstalledProgram program, CancellationToken ct)
    {
        foreach (var method in _methods)
        {
            if (await method.IsAvailableAsync(program, ct).ConfigureAwait(false))
            {
                return await AskAsync(method, program, ct).ConfigureAwait(false);
            }
        }

        UninstallerCheck? answer = null;
        foreach (var method in _methods)
        {
            var check = await AskAsync(method, program, ct).ConfigureAwait(false);
            if (check.Reason != NativeReason.UnsupportedSource)
            {
                return check.Found ? new(null, NativeReason.CheckError) : check; // changed between the two passes: unknown
            }

            answer ??= check;
        }

        return answer ?? new(null, NativeReason.UnsupportedSource);
    }

    private static Task<UninstallerCheck> AskAsync(INativeUninstallMethod method, InstalledProgram program, CancellationToken ct) =>
        method is IUninstallerCheck check ? check.CheckAsync(program, ct) : Task.FromResult(new UninstallerCheck(null, NativeReason.CheckError));
}
