using Avalonia.Controls;
using Avalonia.Interactivity;
using Jeek.Avalonia.Localization;
using JeekPhoto.Client.ViewModels;

namespace JeekPhoto.Client.Views;

public partial class PersonPageView : PageView
{
    public PersonPageView()
    {
        InitializeComponent();
        GridActions.Attach(Grid, () => Page);
        ChainFocus(Grid);
    }

    protected override ScrollViewer? Scroller => ScrollerControl;

    protected override Controls.MediaGrid? MainGrid => Grid;

    private PersonPageViewModel? Vm => Page as PersonPageViewModel;

    private async void OnNameClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var name = await Dialogs.PromptAsync(this,
            vm.IsGroup ? Localizer.Get(LocKeys.Person_NameTitle) : Localizer.Get(LocKeys.Person_RenameTitle),
            vm.IsGroup ? Localizer.Get(LocKeys.Person_NamePrompt) : Localizer.Get(LocKeys.Person_RenamePrompt),
            vm.IsGroup ? "" : vm.Person.Name);
        if (name is not null && await vm.NameAsync(name) is { } error)
            vm.Browser.ShowToast(error);
    }

    private async void OnForgetClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (await Dialogs.ConfirmAsync(this, Localizer.Get(LocKeys.Person_ForgetTitle), Localizer.Get(LocKeys.Person_ForgetPrompt, vm.Person.Name), Localizer.Get(LocKeys.Person_ForgetBtn))
            && await vm.ForgetAsync() is { } error)
        {
            vm.Browser.ShowToast(error);
        }
    }
}
