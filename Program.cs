namespace WeChatCallRecorder;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Headless CLI self-test mode: --test-capture <seconds> <output.wav> [--process-loopback]
        if (args.Length >= 1 && string.Equals(args[0], "--test-capture", StringComparison.OrdinalIgnoreCase))
        {
            int seconds = args.Length >= 2 && int.TryParse(args[1], out int s) ? Math.Clamp(s, 1, 30) : 3;
            string outWav = args.Length >= 3
                ? args[2]
                : Path.Combine(AppContext.BaseDirectory, "selftest.wav");
            bool testProcLoopback = args.Length >= 4 && string.Equals(args[3], "--process-loopback", StringComparison.OrdinalIgnoreCase);

            uint pid = testProcLoopback ? (uint)Environment.ProcessId : 0u;
            using var rec = new DualChannelRecorder(outWav, targetProcessId: pid, preferProcessLoopback: testProcLoopback);
            rec.Start();
            Thread.Sleep(seconds * 1000);
            var dur = rec.Stop();
            Logger.Info($"Self-test finished: {outWav}, duration={dur.TotalSeconds:F2}s, usedProcessLoopback={rec.UsedProcessLoopback}");
            return File.Exists(outWav) && new FileInfo(outWav).Length > 44 && (!testProcLoopback || rec.UsedProcessLoopback) ? 0 : 1;
        }

        using var mutex = new Mutex(true, @"Global\WeChatCallRecorder_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "微信通话自动录音已经在后台运行，请在任务栏右下角托盘查看图标。",
                "微信通话自动录音",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        var config = AppConfig.Load();
        Application.Run(new TrayApplicationContext(config));
        return 0;
    }
}
