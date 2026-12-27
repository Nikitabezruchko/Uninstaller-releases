using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.Environment;

/// <summary><see cref="KnownFolder"/> → FOLDERID (shell known folders API, FR-10). Folders without an id are computed elsewhere.</summary>
internal static class KnownFolderMap
{
    private static readonly Dictionary<KnownFolder, Guid> Ids = new()
    {
        [KnownFolder.Windows] = new("F38BF404-1D43-42F2-9305-67DE0B28FC23"),
        [KnownFolder.ProgramFiles] = new("905E63B6-C1BF-494E-B29C-65B732D3D21A"),
        [KnownFolder.ProgramFilesX86] = new("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E"),
        [KnownFolder.CommonProgramFiles] = new("F7F1ED05-9F6D-47A2-AAAE-29D317C6F066"),
        [KnownFolder.CommonProgramFilesX86] = new("DE974D24-D9C6-4D3E-BF91-F4455120B917"),
        [KnownFolder.ProgramData] = new("62AB5D82-FDC1-4DC3-A9DD-070D1D495D97"),
        [KnownFolder.UserProfiles] = new("0762D272-C50A-4BB0-A382-697DCD729B80"),
        [KnownFolder.UserProfile] = new("5E6C858F-0E22-4760-9AFE-EA3317B67173"),
        [KnownFolder.RoamingAppData] = new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D"),
        [KnownFolder.LocalAppData] = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"),
        [KnownFolder.LocalAppDataLow] = new("A520A1A4-1780-4FF6-BD18-167343C5AF16"),
        [KnownFolder.Documents] = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
        [KnownFolder.Desktop] = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
        [KnownFolder.PublicDesktop] = new("C4AA340D-F20F-4863-AFEF-F87EF2E6BA25"),
        [KnownFolder.Downloads] = new("374DE290-123F-4565-9164-39C4925E467B"),
        [KnownFolder.StartMenu] = new("625B53C3-AB48-4EC1-BA1F-A1EF4146FC19"),
        [KnownFolder.StartMenuPrograms] = new("A77F5D77-2E2B-44C3-A6A2-ABA601054A51"),
        [KnownFolder.CommonStartMenu] = new("A4115719-D62E-491D-AA7C-E74B8BE3B067"),
        [KnownFolder.CommonStartMenuPrograms] = new("0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8"),

        // P-03, checked against KnownFolders.h (Windows SDK 10.0.26100.0).
        [KnownFolder.Startup] = new("B97D20BB-F46A-4C97-BA10-5E3608430854"),
        [KnownFolder.CommonStartup] = new("82A5EA35-D9CD-47C5-9629-E15D2F714E6E"),
        [KnownFolder.PublicDocuments] = new("ED4824AF-DCE4-45A8-81E2-FC7965083634"),
        [KnownFolder.SavedGames] = new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"),
        [KnownFolder.Music] = new("4BD8D571-6D19-48D3-BE97-422220080E43"),
        [KnownFolder.Pictures] = new("33E28130-4E1E-4676-835A-98395C3BC3BB"),
        [KnownFolder.Videos] = new("18989B1D-99B5-455B-841C-AB7C74E4DDFC"),
        [KnownFolder.Favorites] = new("1777F761-68AD-4D8A-87BD-30B759FA33DD"),
        [KnownFolder.Links] = new("BFB9D5E0-C6A9-404C-B2B2-AE6DB6AF4968"),
        [KnownFolder.Contacts] = new("56784854-C6CB-462B-8169-88E350ACB882"),
        [KnownFolder.Searches] = new("7D1D3A04-DEBB-4115-95CF-2F29DA2920DA"), // FOLDERID_SavedSearches
        [KnownFolder.Templates] = new("A63293E8-664E-48DB-A079-DF759E0509F7"),
        [KnownFolder.SendTo] = new("8983036C-27C0-404B-8F08-102D10DCFD74"),
        [KnownFolder.Recent] = new("AE50C081-EBD2-438A-8655-8A092E34987A"),
        [KnownFolder.OneDrive] = new("A52BBA46-E9E1-435F-B3D9-28DAA648C0F6"), // FOLDERID_SkyDrive == FOLDERID_OneDrive
    };

    /// <summary>FOLDERID of the folder; null for SystemDrive, UserTemp and ApplicationDirectory (not shell known folders).</summary>
    public static Guid? IdOf(KnownFolder folder) => Ids.TryGetValue(folder, out var id) ? id : null;
}
