using Avalonia.Controls;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

public partial class PeopleView : PageView
{
    public PeopleView()
    {
        InitializeComponent();
        PeopleGrid.CardInvoked += OnCardInvoked;
        GroupsGrid.CardInvoked += OnCardInvoked;
        ChainFocus(PeopleGrid, GroupsGrid);
    }

    protected override ScrollViewer? Scroller => ScrollerControl;

    private void OnCardInvoked(object? sender, CardEventArgs e)
    {
        if (Page is { } page && e.Card.Tag is (PersonSummary person, bool isGroup))
            page.Browser.OpenPerson(person, isGroup);
    }
}
