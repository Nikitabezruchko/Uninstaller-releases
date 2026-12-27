namespace Uninstaller.Core.Programs.Msi;

/// <summary>
/// F-018 FR-1/FR-2: the ProductCode of an Uninstall entry, taken ONLY from a GUID of the exact form {8-4-4-4-12} (S-01):
/// (a) WindowsInstaller=1 and the key name is such a GUID; (b) UninstallString, then ModifyPath: the command runs msiexec(.exe)
/// and the first /I or /X token carries the GUID (in the same token or in the next one). Anything else — null. No guessing.
/// </summary>
public static class MsiProductCodeRecognizer
{
    public static string? Recognize(string keyName, ProgramData data)
    {
        ArgumentNullException.ThrowIfNull(keyName);
        ArgumentNullException.ThrowIfNull(data);
        if (data.WindowsInstaller && IsGuid(keyName))
        {
            return keyName.ToUpperInvariant();
        }

        return FromCommand(data.UninstallString?.Value) ?? FromCommand(data.ModifyPath?.Value);
    }

    /// <summary>
    /// F-027 (P-08 safety O-3): like the command part of <see cref="Recognize"/>, but the executable token must also be accepted by
    /// <paramref name="isTrustedMsiExec"/> (a bare name or the msiexec of %WINDIR%) — "C:\Tools\msiexec.exe /X{…}" gives nothing.
    /// </summary>
    public static string? RecognizeFromCommand(string? command, Func<string, bool> isTrustedMsiExec)
    {
        ArgumentNullException.ThrowIfNull(isTrustedMsiExec);
        return FromCommand(command, isTrustedMsiExec);
    }

    private static bool IsGuid(string text) => Guid.TryParseExact(text, "B", out _);

    private static string? FromCommand(string? command, Func<string, bool>? isTrustedMsiExec = null)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var tokens = Tokenize(command);
        if (tokens.Count < 2 || !IsMsiExec(tokens[0]) || (isTrustedMsiExec is not null && !isTrustedMsiExec(tokens[0])))
        {
            return null;
        }

        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Length < 2 || token[0] != '/' || (char.ToUpperInvariant(token[1]) is not ('I' or 'X')))
            {
                continue;
            }

            var candidate = token.Length > 2 ? token[2..] : i + 1 < tokens.Count ? tokens[i + 1] : string.Empty;
            return IsGuid(candidate) ? candidate.ToUpperInvariant() : null; // only the FIRST /I|/X counts
        }

        return null;
    }

    private static bool IsMsiExec(string executable)
    {
        var name = executable[(executable.LastIndexOfAny(['\\', '/']) + 1)..];
        return name.Equals("msiexec", StringComparison.OrdinalIgnoreCase) || name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Splits on white space outside double quotes; the quote characters are dropped.</summary>
    private static List<string> Tokenize(string command)
    {
        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var has = false;
        foreach (var c in command)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                has = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (has)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    has = false;
                }
            }
            else
            {
                current.Append(c);
                has = true;
            }
        }

        if (has)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}
