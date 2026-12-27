namespace Uninstaller.Core.Abstractions;

/// <summary>Identity of a file-system entry itself (never of a link target): F-002 design Р-2, F-038 FR-5.</summary>
/// <param name="VolumeSerialNumber">Serial number of the volume the entry is on.</param>
/// <param name="FileId">128-bit file ID, unique on the volume; two hard links of one file have the same ID.</param>
/// <param name="HardLinkCount">Number of names of the object (1 for a directory or an ordinary file).</param>
public sealed record FileObjectIdentity(ulong VolumeSerialNumber, UInt128 FileId, int HardLinkCount);
