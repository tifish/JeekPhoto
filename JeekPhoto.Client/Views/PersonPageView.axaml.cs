using Avalonia.Controls;
using Avalonia.Interactivity;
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
        var name = await Dialogs.PromptAsync(this, vm.IsGroup ? "命名" : "改名",
            vm.IsGroup ? "这些照片里是谁？名字已经有了就并入那个人。" : "新的名字；改成另一个人的名字就把两个人合并。",
            vm.IsGroup ? "" : vm.Person.Name);
        if (name is not null && await vm.NameAsync(name) is { } error)
            vm.Browser.ShowToast(error);
    }

    private async void OnForgetClicked(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (await Dialogs.ConfirmAsync(this, "忘记这个人", $"删掉“{vm.Person.Name}”这个名字？TA 的照片回到未命名的组里。", "忘记")
            && await vm.ForgetAsync() is { } error)
        {
            vm.Browser.ShowToast(error);
        }
    }
}
