using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>Owner + protected DACL applied by handle (FR-9): the ACL is never applied through a path string or a link.</summary>
internal static class ProtectedDirectoryAcl
{
    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    /// <summary>Any right to change the object: write/append data (add file/subdirectory), write EA, delete child,
    /// write attributes, DELETE, WRITE_DAC, WRITE_OWNER, GENERIC_WRITE, GENERIC_ALL.</summary>
    private const int ChangeRights = 0x0002 | 0x0004 | 0x0010 | 0x0040 | 0x0100
                                     | (int)Native.Delete | (int)Native.WriteDac | (int)Native.WriteOwner
                                     | (int)Native.GenericWrite | 0x1000_0000;

    /// <param name="sddl">"O:&lt;owner&gt;D:P(...)" — owner first, then the protected DACL.</param>
    /// <exception cref="Core.Abstractions.SystemIoException">AccessDenied (owner cannot be set without elevation: the DACL is
    /// left unchanged), Other.</exception>
    public static void Apply(SafeFileHandle directory, string sddl, string target)
    {
        WithDescriptor(sddl, target, descriptor =>
        {
            if (!Advapi32.GetSecurityDescriptorOwner(descriptor, out var owner, out _)
                || !Advapi32.GetSecurityDescriptorDacl(descriptor, out var present, out _, out _)
                || present == 0)
            {
                throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target, "Invalid security descriptor.");
            }

            // Owner before the DACL: without elevation this fails (ERROR_INVALID_OWNER) and the DACL stays as it was.
            var error = Advapi32.SetSecurityInfo(directory, Native.SeFileObject, Native.OwnerSecurityInformation, owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (error != 0)
            {
                throw NativeErrorMapper.Win32Exception(error, target);
            }

            // SetSecurityInfo can propagate inheritable ACEs to existing children. Only update this handle.
            var status = Ntdll.NtSetSecurityObject(directory,
                Native.DaclSecurityInformation | Native.ProtectedDaclSecurityInformation, descriptor);
            if (status < 0)
            {
                throw NativeErrorMapper.NtException(status, target);
            }
        });
    }

    /// <summary>Runs <paramref name="action"/> with the self-relative security descriptor of <paramref name="sddl"/>.</summary>
    public static void WithDescriptor(string sddl, string target, Action<IntPtr> action)
    {
        if (!Advapi32.ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var descriptor, IntPtr.Zero))
        {
            throw NativeErrorMapper.Win32Exception(Marshal.GetLastPInvokeError(), target, "Invalid security descriptor.");
        }

        try
        {
            action(descriptor);
        }
        finally
        {
            Shell32.LocalFree(descriptor);
        }
    }

    /// <summary>Owner, "only SYSTEM/Administrators may change it" and "the DACL is protected" (SE_DACL_PROTECTED: inheritance off)
    /// of the object opened by <paramref name="handle"/> (READ_CONTROL). A missing or null DACL, or an allow entry of an unknown
    /// kind, is "others may change it".</summary>
    public static (string OwnerSid, bool OnlyAdministratorsCanWrite, bool DaclProtected, bool OnlyTrustedCanChange) Describe(SafeFileHandle handle, string target)
    {
        var error = Advapi32.GetSecurityInfo(
            handle, Native.SeFileObject, Native.OwnerSecurityInformation | Native.DaclSecurityInformation,
            out _, out _, out _, out _, out var descriptor);
        if (error != 0)
        {
            throw NativeErrorMapper.Win32Exception(error, target);
        }

        try
        {
            var length = (int)Advapi32.GetSecurityDescriptorLength(descriptor);
            var bytes = new byte[length];
            Marshal.Copy(descriptor, bytes, 0, length);
            var parsed = new RawSecurityDescriptor(bytes, 0);
            var owner = parsed.Owner?.Value
                ?? throw NativeErrorMapper.Create(IoErrorKind.Other, target, "The entry has no owner.");
            return (owner, OnlyAdministratorsCanWrite(parsed.DiscretionaryAcl), parsed.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected), OnlyTrustedCanChange(parsed.DiscretionaryAcl));
        }
        catch (ArgumentException e)
        {
            throw new SystemIoException(IoErrorKind.Other, target, "Unreadable security descriptor.", innerException: e);
        }
        finally
        {
            Shell32.LocalFree(descriptor);
        }
    }

    /// <summary>F-053 (ADR-014): SYSTEM, Administrators and TrustedInstaller may change the object; inherit-only entries are skipped.</summary>
    internal static bool OnlyTrustedCanChange(RawAcl? dacl)
    {
        if (dacl is null)
        {
            return false;
        }

        foreach (var ace in dacl)
        {
            switch (ace)
            {
                case QualifiedAce { AceQualifier: AceQualifier.AccessAllowed } allow:
                    if (!allow.AceFlags.HasFlag(AceFlags.InheritOnly) && (allow.AccessMask & ChangeRights) != 0
                        && allow.SecurityIdentifier.Value is not (SystemSid or AdministratorsSid or TrustedInstallerSid))
                    {
                        return false;
                    }

                    break;
                case QualifiedAce:
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool OnlyAdministratorsCanWrite(RawAcl? dacl)
    {
        if (dacl is null)
        {
            // No DACL or a NULL DACL: everyone has full access.
            return false;
        }

        foreach (var ace in dacl)
        {
            switch (ace)
            {
                case QualifiedAce { AceQualifier: AceQualifier.AccessAllowed } allow:
                    // Inherit-only entries are counted too (conservative: they grant rights to the contents).
                    if ((allow.AccessMask & ChangeRights) != 0
                        && allow.SecurityIdentifier.Value is not (SystemSid or AdministratorsSid))
                    {
                        return false;
                    }

                    break;
                case QualifiedAce:
                    // Deny, audit, alarm: grant nothing.
                    break;
                default:
                    // An entry of a kind we cannot read: cannot tell, so not "only administrators".
                    return false;
            }
        }

        return true;
    }
}
