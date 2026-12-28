using System.Windows;
using WinCommon;

namespace TVCast;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!AppHost.Start("TVCast", () => (MainWindow as MainWindow)?.ShowUp())) { Shutdown(); return; }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }
}
