using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Msi;

/// <summary>Windows Installer through MsiGetProductInfoEx — read-only (F-018 NFR-2). Machine context: per-machine products;
/// current-user context: the process user's managed, then unmanaged products.</summary>
internal sealed class WindowsMsiInstaller(ISystemEnvironment environment) : IMsiInstaller
{
    public MsiProductInfo? GetProductInfo(string productCode, MsiContext context)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productCode);
        var attempts = context == MsiContext.Machine
            ? new (int Context, string? Sid)[] { (MsiNative.ContextMachine, null) }
            : [(MsiNative.ContextUserManaged, environment.CurrentUserSid), (MsiNative.ContextUserUnmanaged, environment.CurrentUserSid)];
        foreach (var (kind, sid) in attempts)
        {
            // LocalPackage exists for every installed product: it is the proof that Windows Installer knows the product here.
            if (Query(productCode, sid, kind, "LocalPackage") is null)
            {
                continue;
            }

            return new MsiProductInfo(
                Query(productCode, sid, kind, "InstallLocation"),
                ParseDate(Query(productCode, sid, kind, "InstallDate")),
                Query(productCode, sid, kind, "Publisher"),
                Query(productCode, sid, kind, "VersionString"));
        }

        return null;
    }

    public unsafe bool GetIsKnownToAnyUser(string productCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productCode);
        var code = stackalloc char[39];
        return MsiNative.MsiEnumProductsEx(productCode, MsiNative.EveryUserSid, MsiNative.ContextAll, 0, code, null, null, null) switch
        {
            MsiNative.ErrorSuccess => true,
            MsiNative.ErrorNoMoreItems or MsiNative.ErrorUnknownProduct => false,
            var error => throw Failure(productCode, "registration", error),
        };
    }

    private static DateOnly? ParseDate(string? text) =>
        text is not null && DateOnly.TryParseExact(text, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Null — unknown product or property, or an empty value.</summary>
    private static unsafe string? Query(string productCode, string? sid, int context, string property)
    {
        var length = 0;
        var result = MsiNative.MsiGetProductInfoEx(productCode, sid, context, property, null, ref length);
        if (result is MsiNative.ErrorUnknownProduct or MsiNative.ErrorUnknownProperty)
        {
            return null;
        }

        if (result is not (MsiNative.ErrorSuccess or MsiNative.ErrorMoreData))
        {
            throw Failure(productCode, property, result);
        }

        var buffer = new char[length + 1];
        var size = buffer.Length;
        fixed (char* pointer = buffer)
        {
            result = MsiNative.MsiGetProductInfoEx(productCode, sid, context, property, pointer, ref size);
        }

        if (result is MsiNative.ErrorUnknownProduct or MsiNative.ErrorUnknownProperty)
        {
            return null;
        }

        if (result != MsiNative.ErrorSuccess)
        {
            throw Failure(productCode, property, result);
        }

        var text = new string(buffer, 0, size).Trim();
        return text.Length == 0 ? null : text;
    }

    private static SystemIoException Failure(string productCode, string property, int code) =>
        new(code == MsiNative.ErrorInstallAlreadyRunning ? IoErrorKind.Busy : IoErrorKind.Other, productCode, $"Windows Installer query '{property}' failed ({code}).", code);
}
