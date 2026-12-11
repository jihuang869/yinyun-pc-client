using System.Runtime.InteropServices;

namespace YinyunClient;

static class Program
{
    // 单实例：命名 Mutex（Local\ 前缀表示仅当前用户会话，避免多用户互相干扰）
    private const string MutexName = @"Local\YinyunClient_SingleInstance";
    // 跨进程广播的自定义消息名（RegisterWindowMessage 保证同名返回同一消息 ID）
    internal const string ShowWindowMessageName = "YinyunClient_ShowWindow";

    // 保持 Mutex 引用到进程结束，防止被 GC 回收导致锁失效
    private static Mutex? _singleInstanceMutex;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    private const int HWND_BROADCAST = 0xffff;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetHighDpiMode(HighDpiMode.SystemAware);

        // --headless：只启动本地转发服务，不开窗口（用于自检 / 排查），不参与单实例检测
        if (args.Length > 0 && args[0].Equals("--headless", StringComparison.OrdinalIgnoreCase))
        {
            RunHeadless();
            return;
        }

        // 单实例检测：已有一个实例在跑时，唤回它的窗口，本实例直接退出
        bool createdNew;
        _singleInstanceMutex = new Mutex(true, MutexName, out createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            return; // 静默退出，不开第二个窗口 / 不抢端口
        }

        Application.Run(new MainForm());
        GC.KeepAlive(_singleInstanceMutex);
    }

    /// <summary>通知已在运行的实例把窗口显示出来（含从托盘唤回）。</summary>
    private static void SignalExistingInstance()
    {
        try
        {
            uint msg = RegisterWindowMessage(ShowWindowMessageName);
            if (msg == 0) return;
            UIntPtr result;
            // 广播给所有顶层窗口；只有注册了同名的那个实例会响应
            SendMessageTimeout((IntPtr)HWND_BROADCAST, msg, UIntPtr.Zero, IntPtr.Zero,
                SMTO_ABORTIFHUNG, 1500, out result);
        }
        catch { /* 通知失败也无所谓，至少没有开出第二个实例 */ }
    }

    private static void RunHeadless()
    {
        var exeDir = AppContext.BaseDirectory;
        var cfg = AppConfig.Load(exeDir);
        var wwwRoot = Path.Combine(exeDir, "wwwroot");
        var port = LocalServer.IsPortAvailable(cfg.LocalPort) ? cfg.LocalPort : FindFreePort();
        var server = new LocalServer(wwwRoot, cfg.ServerUrl, port);
        server.Start();
        Console.WriteLine($"HEADLESS server running at {server.Url} -> {cfg.ServerUrl}");

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; server.Stop(); Environment.Exit(0); };
        Thread.Sleep(Timeout.Infinite);
    }

    private static int FindFreePort()
    {
        for (var p = 18796; p < 19000; p++)
            if (LocalServer.IsPortAvailable(p)) return p;
        return 0;
    }
}
