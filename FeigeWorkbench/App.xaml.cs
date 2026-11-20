using System.Windows;

namespace FeigeWorkbench;

public partial class App : Application
{
    private Mutex? single;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 同一台电脑只运行一个工作台，避免同一店铺重复建立连接
        single = new Mutex(true, @"Local\DouDianFeigeWorkbench", out var first);
        if (!first)
        {
            MessageBox.Show("电潮抖店客服平台已经在运行了，请在任务栏里找到它。", "电潮抖店客服平台");
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DouDianFeigePilot");
                File.AppendAllText(Path.Combine(dir, "workbench.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 未处理异常：{args.Exception}\n");
            }
            catch (IOException) { }
            args.Handled = true;
        };
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        single?.Dispose();
        base.OnExit(e);
    }
}
