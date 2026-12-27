namespace Uninstaller.Core.Findings;

/// <summary>Confidence that a finding belongs to the program (S-01). Ordered: Max() gives the strongest.</summary>
public enum Confidence
{
    Low = 1,
    Medium = 2,
    High = 3,
}
