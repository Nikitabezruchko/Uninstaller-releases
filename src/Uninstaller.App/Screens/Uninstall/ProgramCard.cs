using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>The icon, name, version, publisher and size of the program being removed (F-058 FR-2, F-061 FR-2). Unknown fields are null.</summary>
public sealed partial class ProgramCard : ObservableObject
{
    private const int IconSize = 48;

    [ObservableProperty]
    private ImageSource? _icon;

    public ProgramCard(InstalledProgram program, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(l);
        var data = program.Data;
        Name = program.DisplayName;
        Letter = PlaceholderTile.For(program.DisplayName).Letter;
        Version = string.IsNullOrWhiteSpace(data.Version) ? null : data.Version;
        Publisher = string.IsNullOrWhiteSpace(data.Publisher) ? null : data.Publisher;
        var size = RowFormatter.Size(data, l);
        Size = size == RowFormatter.Unknown ? null : size;
        Details = string.Join(" · ", new[] { Version, Publisher, Size }.Where(v => v is not null));
    }

    public string Name { get; }

    public string Letter { get; }

    public string? Version { get; }

    public string? Publisher { get; }

    public string? Size { get; }

    /// <summary>The known ones of version, publisher and size.</summary>
    public string Details { get; }

    /// <summary>Loads the icon off the UI thread; without one the letter stays.</summary>
    public void LoadIcon(InstalledProgram program, ProgramIconService icons, IconImageFactory images, IUiDispatcher ui, ILogger log) =>
        _ = Task.Run(async () =>
        {
            try
            {
                var data = await icons.GetAsync(program.Data, IconSize, CancellationToken.None).ConfigureAwait(false);
                if (data is not null && images.Create(data, IconSize) is { } image)
                {
                    ui.Post(() => Icon = image);
                }
            }
            catch (Exception e)
            {
                log.LogDebug(e, "The icon of {Program} could not be shown.", program.Id);
            }
        });
}
