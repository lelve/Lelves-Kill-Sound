using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Lelve;

public static class GepInjector
{
    private const int WH_GETMESSAGE = 3;
    private const uint WM_NULL = 0;
    private const string PipePrefix = "ow_pipeline_server_";
    private const string PipeDir = @"\\.\pipe\";

    private static readonly object s_gate = new();
    private static string s_dll = "";
    private static string s_processName = "RainbowSix";
    private static uint s_spawnedForPid;
    private static volatile bool s_stop;
    private static Thread? s_thread;

    private static IntPtr s_keeperHook;
    private static IntPtr s_keeperModule;

    public static string Detail { get; private set; } = "";

    public static void Start(string dllPath, string processName)
    {
        lock (s_gate)
        {
            if (s_thread is not null) return;
            s_dll = dllPath;
            s_processName = processName;
            s_stop = false;
            s_thread = new Thread(Loop) { IsBackground = true, Name = "Lelve GEP injector" };
            s_thread.Start();
        }
    }

    public static void Stop()
    {
        s_stop = true;
    }

    private static void Loop()
    {
        while (!s_stop)
        {
            try { Tick(); }
            catch (Exception ex) { Detail = ex.Message; }
            Thread.Sleep(1000);
        }
    }

    private static void Tick()
    {
        if (s_spawnedForPid != 0)
        {
            if (IsAlive(s_spawnedForPid)) return;
            s_spawnedForPid = 0;
            Detail = "";
        }

        Process[] procs;
        try { procs = Process.GetProcessesByName(s_processName); }
        catch { return; }
        try
        {
            foreach (Process proc in procs)
            {
                uint pid;
                try { pid = (uint)proc.Id; }
                catch { continue; }
                if (PipeExists(pid)) continue;
                if (FindGuiThread(pid) == 0) continue;

                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) { Detail = "no process path for hook keeper"; return; }
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        Arguments = $"--hook-keeper {pid} \"{s_dll}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using Process? keeper = Process.Start(psi);
                    s_spawnedForPid = pid;
                    Detail = "";
                }
                catch (Exception ex)
                {
                    Detail = "hook keeper failed: " + ex.Message;
                }
                return;
            }
        }
        finally
        {
            foreach (Process proc in procs) proc.Dispose();
        }
    }

    private static bool IsAlive(uint pid)
    {
        try
        {
            using Process? p = Process.GetProcessById((int)pid);
            return p is not null && !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public static int RunKeeper(string[] args)
    {
        if (args.Length < 3 || !uint.TryParse(args[1], out uint pid)) return 2;
        string dll = args[2];

        uint tid = 0;
        for (int i = 0; i < 120 && IsAlive(pid); i++)
        {
            tid = FindGuiThread(pid);
            if (tid != 0) break;
            Thread.Sleep(250);
        }
        if (tid == 0) return 3;

        s_keeperModule = LoadLibraryW(dll);
        if (s_keeperModule == IntPtr.Zero) return 4;
        IntPtr start = GetProcAddress(s_keeperModule, "Start");
        if (start == IntPtr.Zero) return 5;
        s_keeperHook = SetWindowsHookExW(WH_GETMESSAGE, start, s_keeperModule, tid);
        if (s_keeperHook == IntPtr.Zero) return 6;
        PostThreadMessageW(tid, WM_NULL, IntPtr.Zero, IntPtr.Zero);

        while (IsAlive(pid)) Thread.Sleep(500);
        GC.KeepAlive(s_keeperHook);
        GC.KeepAlive(s_keeperModule);
        return 0;
    }

    private static bool PipeExists(uint pid)
    {
        string prefix = PipePrefix + pid.ToString();
        try
        {
            foreach (string entry in Directory.GetFiles(PipeDir))
            {
                string name = entry.StartsWith(PipeDir, StringComparison.OrdinalIgnoreCase)
                    ? entry.Substring(PipeDir.Length)
                    : Path.GetFileName(entry);
                if (name.Equals(prefix, StringComparison.Ordinal) || name.StartsWith(prefix + "_", StringComparison.Ordinal))
                    return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static uint FindGuiThread(uint pid)
    {
        uint found = 0;
        string bestTitle = "";
        EnumWindowsProc callback = (hwnd, lParam) =>
        {
            uint threadPid;
            GetWindowThreadProcessId(hwnd, out threadPid);
            if (threadPid != pid) return true;
            if (!IsWindowVisible(hwnd)) return true;
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            string title = sb.ToString();
            if (found == 0 || title.Length > bestTitle.Length)
            {
                uint tid = GetWindowThreadProcessId(hwnd, out _);
                if (tid != 0)
                {
                    found = tid;
                    bestTitle = title;
                }
            }
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return found;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, IntPtr lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hwnd);
}
