namespace Uninstaller.Core;

/// <summary>
/// The enum is shown in the UI: every value needs the resource key "Enum.&lt;Type&gt;.&lt;Value&gt;" in both languages
/// (F-006 FR-9, FR-13(d); checked by a test).
/// </summary>
[AttributeUsage(AttributeTargets.Enum, Inherited = false)]
public sealed class DisplayEnumAttribute : Attribute;
