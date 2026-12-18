using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace Lelve;

public static class Program
{
    const string InstanceName = @"Local\LelveTrayPanel";
    const string ShowSignalName = @"Local\LelveTrayPanel.Show";

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--hook-keeper")
        {
            Environment.ExitCode = GepInjector.RunKeeper(args);
            return;
        }

        using var instance = new Mutex(true, InstanceName, out bool first);
        if (!first)
        {
            AllowSetForegroundWindow(-1);
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ShowSignalName);
                signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            return;
        }

        var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var window = new MainWindow();
        ThreadPool.RegisterWaitForSingleObject(show,
            (_, _) => window.Dispatcher.BeginInvoke(new Action(window.ShowPanel)), null, Timeout.Infinite, executeOnlyOnce: false);
        app.Run(window);
        GC.KeepAlive(show);
    }

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);
}
