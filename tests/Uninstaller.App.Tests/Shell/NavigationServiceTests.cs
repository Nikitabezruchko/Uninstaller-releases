using Uninstaller.App.Services;
using Uninstaller.App.Shell;

namespace Uninstaller.App.Tests.Shell;

/// <summary>F-013 AC-1..AC-4: the navigation state without any UI.</summary>
public sealed class NavigationServiceTests
{
    private sealed class Screen : ScreenViewModel;

    [Fact]
    public void NavigateWithHistory_ThenBack_AC1()
    {
        var navigation = new NavigationService();
        Screen a = new(), b = new();

        navigation.NavigateTo(a);
        navigation.NavigateTo(b);

        Assert.Same(b, navigation.CurrentScreen);
        Assert.True(navigation.CanGoBack);

        Assert.True(navigation.GoBack());

        Assert.Same(a, navigation.CurrentScreen);
        Assert.False(navigation.CanGoBack);
    }

    [Fact]
    public void GoBack_WithEmptyHistory_ChangesNothing_AC2()
    {
        var navigation = new NavigationService();
        Screen a = new();
        navigation.NavigateTo(a);

        Assert.False(navigation.GoBack());

        Assert.Same(a, navigation.CurrentScreen);
    }

    [Fact]
    public void ReplaceWithoutHistory_ThenBack_ReturnsToTheEarlierScreen_AC3()
    {
        var navigation = new NavigationService();
        Screen a = new(), b = new(), c = new();
        navigation.NavigateTo(a);
        navigation.NavigateTo(b);

        navigation.NavigateTo(c, addToHistory: false);
        navigation.GoBack();

        Assert.Same(a, navigation.CurrentScreen);
    }

    [Fact]
    public void ClearHistory_KeepsCurrentScreen_AC4()
    {
        var navigation = new NavigationService();
        Screen a = new(), b = new(), c = new();
        navigation.NavigateTo(a);
        navigation.NavigateTo(b);
        navigation.NavigateTo(c);

        navigation.ClearHistory();

        Assert.Same(c, navigation.CurrentScreen);
        Assert.False(navigation.CanGoBack);
    }

    [Fact]
    public void FirstScreenWithHistory_DoesNotPushNothing_AndNavigationRaisesChange()
    {
        var navigation = new NavigationService();
        var changed = new List<string?>();
        navigation.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        navigation.NavigateTo(new Screen());

        Assert.False(navigation.CanGoBack);
        Assert.Contains(nameof(INavigationService.CurrentScreen), changed);
    }
}
