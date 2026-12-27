namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-036 FR-3a: "extension -> ProgID -> exe" as read BEFORE the uninstall. A claim, not a proof: the provider checks everything again on
/// the fresh index and registry. <see cref="Container"/> is the index in <c>AssociationLocations.Containers</c> (native / WOW6432Node).
/// </summary>
internal sealed record AssociationChain(Abstractions.RegistryHive Hive, int Container, string Extension, string ProgId, string Exe)
{
    public const string AnchorKind = "AssociationChain";

    private const char Separator = '\u001f';

    public ExtraAnchor ToAnchor() => new(AnchorKind, string.Join(Separator, Hive, Container, Extension, ProgId, Exe));

    public static AssociationChain? TryParse(ExtraAnchor anchor) =>
        anchor.Kind == AnchorKind
        && anchor.Value.Split(Separator) is [var hive, var container, var extension, var progId, var exe]
        && Enum.TryParse<Abstractions.RegistryHive>(hive, out var parsed)
        && container is "0" or "1"
            ? new(parsed, container[0] - '0', extension, progId, exe)
            : null;
}
