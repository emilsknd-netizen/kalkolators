using System.Windows;

namespace Kalkolators;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        Theme.Apply(); // colours must be in place before the first window loads
        base.OnStartup(e);
    }
}
