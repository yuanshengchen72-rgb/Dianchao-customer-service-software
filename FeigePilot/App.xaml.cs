using System.Windows;

namespace FeigePilot;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShowShop(e.Args.Contains("--shop=2") ? 2 : 1);
    }

    internal void ShowShop(int shopNumber)
    {
        var existing = Windows.OfType<MainWindow>().FirstOrDefault(w => w.ShopNumber == shopNumber);
        if (existing == null)
        {
            new MainWindow(shopNumber).Show();
            return;
        }
        if (existing.WindowState == WindowState.Minimized)
            existing.WindowState = WindowState.Normal;
        existing.Activate();
    }
}
