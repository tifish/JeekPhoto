using Avalonia.Controls;
using Avalonia.Input;
using JeekPhoto.Client.Controls;
using JeekPhoto.Client.ViewModels;
using JeekPhoto.Core.Api;

namespace JeekPhoto.Client.Views;

public partial class SearchView : PageView
{
    public SearchView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Page);
        ChainFocus(PeopleGrid, FoldersGrid, Grid);
        PeopleGrid.CardInvoked += (_, e) =>
        {
            if (Page is { } page && e.Card.Tag is (PersonSummary person, bool isGroup))
                page.Browser.OpenPerson(person, isGroup);
        };
        FoldersGrid.CardInvoked += (_, e) =>
        {
            if (Page is { } page && e.Card.Tag is FolderSummary folder)
                page.Browser.PushFolder(folder.Id);
        };
    }

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override MediaGrid? MainGrid => Grid;

    /// <summary>Puts the keyboard in the search box (Ctrl+F, /), its text selected.</summary>
    public void FocusQuery()
    {
        QueryBox.Focus(NavigationMethod.Tab);
        QueryBox.SelectAll();
    }

    protected override void OnPageShown(PageViewModel page)
    {
        if (page is SearchViewModel { HasResults: false })
            QueryBox.Focus();
    }

    private void OnClearQueryClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Page is SearchViewModel search)
            search.Query = "";
        QueryBox.Focus();
    }

    private void OnQueryKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Page is SearchViewModel search)
        {
            search.SearchCommand.Execute(null);
            ScrollerControl.Offset = default;
            e.Handled = true;
        }
        else if (e.Key == Key.Down || (e.Key == Key.S && e.KeyModifiers == KeyModifiers.Alt))
        {
            // From the box down into the results.
            FocusContent(force: true);
            e.Handled = true;
        }
    }
}
