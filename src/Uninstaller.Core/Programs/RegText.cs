namespace Uninstaller.Core.Programs;

/// <summary>A cleaned string value; <see cref="IsExpandable"/> — it came from REG_EXPAND_SZ and is stored NOT expanded (S-19).</summary>
public readonly record struct RegText(string Value, bool IsExpandable)
{
    public override string ToString() => Value;
}
