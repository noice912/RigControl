using RigControl.Mobile.ViewModels;

namespace RigControl.Mobile.Views;

public partial class PrinterPage : ContentPage
{
    private readonly PrinterViewModel _vm;

    public PrinterPage(PrinterViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _vm.Enter();
    }

    protected override void OnDisappearing()
    {
        _vm.Leave();
        base.OnDisappearing();
    }
}
