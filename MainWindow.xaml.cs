using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using FullHouseAudio.Interop;
using FullHouseAudio.ViewModels;

namespace FullHouseAudio;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += async (_, _) => await _vm.InitializeAsync();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Dark title bar to match the app.
        int on = 1;
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref on, sizeof(int));
        int captionColor = 0x00140F0E; // COLORREF (BGR) of #0E0F14-ish background
        NativeMethods.DwmSetWindowAttribute(hwnd, 35 /*DWMWA_CAPTION_COLOR*/, ref captionColor, sizeof(int));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.Dispose();
        base.OnClosing(e);
    }
}
