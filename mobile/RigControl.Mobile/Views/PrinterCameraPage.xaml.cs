using RigControl.Mobile.ViewModels;

namespace RigControl.Mobile.Views;

/// <summary>The printer's camera over the whole screen. The screen stays awake while it is shown.</summary>
public partial class PrinterCameraPage : ContentPage
{
    private readonly PrinterViewModel _vm;

    public PrinterCameraPage(PrinterViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _vm.Enter();
        try
        {
            DeviceDisplay.Current.KeepScreenOn = true;
        }
        catch (Exception)
        {
            // Not every device lets an app keep its screen on: the picture is shown all the same.
        }
    }

    protected override void OnDisappearing()
    {
        try
        {
            DeviceDisplay.Current.KeepScreenOn = false;
        }
        catch (Exception)
        {
        }
        _vm.Leave();
        base.OnDisappearing();
    }
}
