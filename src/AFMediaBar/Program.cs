// 自定义应用入口：SMTC 子进程在创建 WPF Application 或 DI Host 之前早退，主进程不加载 Windows.Media.MediaControl.dll。
using AFMediaBar.Classes.Services.Media.Smtc;

namespace AFMediaBar;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (SmtcWorkerEntryPoint.TryRun(args, out var workerExitCode))
            return workerExitCode;

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
