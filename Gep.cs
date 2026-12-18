using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Lelve;

public enum GepStatus { NoOverwolf, WaitingForGame, Connecting, Connected, Rejected }

public sealed unsafe class GepClient : IDisposable
{
    private const string PipeDir = @"\\.\pipe\";
    private const string PipePrefix = "ow_pipeline_server_";
    private const string ConsumerDll = "OWGameEventsConsumer.dll";
    private const uint ProducerId = 0;
    private const int MaxPending = 20000;
    private const int EventNameMax = 0xFF;
    private const int EventDataMax = 0xFC00;
    private const int TextMax = 4096;
    private const int ValueMax = 1 << 20;

    private static readonly object s_loadLock = new();
    private static bool s_loaded;
    private static GepClient? s_owner;
    private static delegate* unmanaged<void*, void*, void*, void*, void*, void*, byte> s_initializeCallbacks;
    private static delegate* unmanaged<uint, uint, byte*, byte> s_initializeConsumer;
    private static delegate* unmanaged<uint, uint, byte> s_uninitializeConsumer;
    private static delegate* unmanaged<uint, void*, uint, byte> s_getDbInfo;

    private readonly object _gate = new();
    private readonly ConcurrentQueue<Item> _queue = new();
    private readonly AutoResetEvent _queueSignal = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private readonly AutoResetEvent _wake = new(false);
    private readonly WaitHandle[] _waits;
    private Thread? _connectThread;
    private Thread? _eventThread;
    private volatile bool _started;
    private volatile bool _disposed;
    private volatile bool _live;
    private volatile StatusState _state = new(GepStatus.WaitingForGame, "");
    private bool _announced;
    private int _pending;
    private int _sigConnected;
    private int _sigEnded;
    private int _sigNotify;
    private uint _endReason;
    private volatile uint _sessionPid;
    private volatile string _sessionName = "";
    private uint _holdPid;
    private long _holdUntil;
    private bool _holdQuiet;

    public GepClient()
    {
        _waits = new WaitHandle[] { _stop, _wake };
    }

    public GepStatus Status => _state.Status;

    public string Detail => _state.Detail;

    public event Action<GepStatus, string>? StatusChanged;

    public event Action<string, string>? EventReceived;

    public event Action<string, string, string, bool>? InfoReceived;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            if (Interlocked.CompareExchange(ref s_owner, this, null) is not null)
            {
                throw new InvalidOperationException("Another GepClient is already running.");
            }
            try
            {
                _eventThread = new Thread(Pump) { IsBackground = true, Name = "Lelve GEP events" };
                _connectThread = new Thread(Run) { IsBackground = true, Name = "Lelve GEP connection" };
                _eventThread.Start();
                _connectThread.Start();
                _started = true;
            }
            catch
            {
                Interlocked.CompareExchange(ref s_owner, null, this);
                throw;
            }
        }
    }

    public void Dispose()
    {
        Thread? connect;
        Thread? events;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            connect = _connectThread;
            events = _eventThread;
        }
        _stop.Set();
        _queueSignal.Set();
        Thread current = Thread.CurrentThread;
        if (connect is not null && connect != current) connect.Join(5000);
        if (events is not null && events != current) events.Join(1000);
    }

    private void Run()
    {
        try
        {
            while (!_disposed)
            {
                int delay;
                try
                {
                    delay = Step();
                }
                catch
                {
                    if (_live) Close(_sessionPid);
                    delay = 5000;
                }
                if (delay > 0 && _stop.WaitOne(delay)) break;
            }
        }
        catch
        {
        }
        finally
        {
            if (_live) Close(_sessionPid);
            Interlocked.CompareExchange(ref s_owner, null, this);
        }
    }

    private int Step()
    {
        if (!EnsureLoaded(out string problem))
        {
            Report(GepStatus.NoOverwolf, problem);
            return 5000;
        }

        List<(uint Pid, string Token)> pipes = ListPipes();
        if (pipes.Count == 0)
        {
            _holdPid = 0;
            Report(GepStatus.WaitingForGame, "");
            return 1000;
        }

        bool holding = _holdPid != 0 && Environment.TickCount64 < _holdUntil;
        foreach ((uint pid, string token) in pipes)
        {
            if (holding && pid == _holdPid) continue;
            bool quiet = pid == _holdPid && _holdQuiet;
            Session(pid, token, quiet);
            return 0;
        }
        return 1000;
    }

    private void Session(uint pid, string token, bool quiet)
    {
        string name = ProcessName(pid);
        _sessionPid = pid;
        _sessionName = name;
        Volatile.Write(ref _sigConnected, 0);
        Volatile.Write(ref _sigEnded, 0);
        Volatile.Write(ref _sigNotify, 0);
        _endReason = 0;
        _wake.Reset();
        if (!quiet) Report(GepStatus.Connecting, name);

        byte[] tokenZ = Encoding.UTF8.GetBytes(token + "\0");
        _live = true;
        bool ok;
        fixed (byte* t = tokenZ) ok = s_initializeConsumer(ProducerId, pid, t) != 0;
        if (!ok)
        {
            Close(pid);
            Hold(pid, 3000, false);
            Report(GepStatus.WaitingForGame, "connect failed, retrying");
            return;
        }

        long deadline = Environment.TickCount64 + 10000;
        bool snapshotDone = s_getDbInfo == null;
        int snapshotTries = 0;
        int pipeMissing = 0;
        long nextPipeCheck = 0;
        bool timedOut = false;
        while (!_disposed)
        {
            if (Volatile.Read(ref _sigEnded) != 0 || Volatile.Read(ref _sigNotify) != 0) break;
            bool connected = Volatile.Read(ref _sigConnected) != 0;
            long now = Environment.TickCount64;
            if (!connected && now >= deadline)
            {
                timedOut = true;
                break;
            }
            if (connected && !snapshotDone)
            {
                delegate* unmanaged<uint, uint, uint, byte*, byte*, byte*, uint, void> onSnapshot = &OnSnapshot;
                snapshotDone = s_getDbInfo(ProducerId, (void*)onSnapshot, pid) != 0 || ++snapshotTries >= 20;
            }
            if (connected && now >= nextPipeCheck)
            {
                nextPipeCheck = now + 1000;
                pipeMissing = PipeExists(pid) ? 0 : pipeMissing + 1;
                if (pipeMissing >= 3) break;
            }
            WaitHandle.WaitAny(_waits, connected && snapshotDone ? 1000 : 250);
        }

        bool wasConnected = Volatile.Read(ref _sigConnected) != 0;
        bool notified = Volatile.Read(ref _sigNotify) != 0;
        uint reason = _endReason;
        Close(pid);
        if (_disposed) return;

        if (wasConnected)
        {
            Hold(pid, 2000, false);
            Report(GepStatus.WaitingForGame, "");
        }
        else if (notified)
        {
            Hold(pid, 15000, true);
            Report(GepStatus.Rejected, RejectReason());
        }
        else if (timedOut)
        {
            Hold(pid, 3000, false);
            Report(GepStatus.WaitingForGame, "no answer from game, retrying");
        }
        else
        {
            Hold(pid, 3000, false);
            Report(GepStatus.WaitingForGame, "connection failed (" + reason.ToString(CultureInfo.InvariantCulture) + "), retrying");
        }
    }

    private void Close(uint pid)
    {
        _live = false;
        try
        {
            s_uninitializeConsumer(ProducerId, pid);
        }
        catch
        {
        }
    }

    private void Hold(uint pid, int milliseconds, bool quiet)
    {
        _holdPid = pid;
        _holdUntil = Environment.TickCount64 + milliseconds;
        _holdQuiet = quiet;
    }

    private void Report(GepStatus status, string detail)
    {
        Post(new Item(ItemKind.Status, status, detail, null, null, null));
    }

    private void Post(Item item)
    {
        int pending = Interlocked.Increment(ref _pending);
        if (pending > MaxPending && item.Kind != ItemKind.Status)
        {
            Interlocked.Decrement(ref _pending);
            return;
        }
        _queue.Enqueue(item);
        _queueSignal.Set();
    }

    private void Pump()
    {
        try
        {
            while (true)
            {
                _queueSignal.WaitOne();
                while (!_disposed && _queue.TryDequeue(out Item item))
                {
                    Interlocked.Decrement(ref _pending);
                    try
                    {
                        Deliver(item);
                    }
                    catch
                    {
                    }
                }
                if (_disposed) return;
            }
        }
        catch
        {
        }
    }

    private void Deliver(Item item)
    {
        switch (item.Kind)
        {
            case ItemKind.Status:
                StatusState current = _state;
                string detail = item.Detail ?? "";
                if (_announced && current.Status == item.Status && current.Detail == detail) return;
                _announced = true;
                _state = new StatusState(item.Status, detail);
                RaiseStatus(item.Status, detail);
                break;
            case ItemKind.Event:
                RaiseEvent(Text(item.A), Text(item.B));
                break;
            case ItemKind.Info:
            case ItemKind.Snapshot:
                RaiseInfo(Text(item.A), Text(item.B), Text(item.C), item.Kind == ItemKind.Snapshot);
                break;
        }
    }

    private void RaiseStatus(GepStatus status, string detail)
    {
        Action<GepStatus, string>? handlers = StatusChanged;
        if (handlers is null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<GepStatus, string>)handler)(status, detail);
            }
            catch
            {
            }
        }
    }

    private void RaiseEvent(string name, string data)
    {
        Action<string, string>? handlers = EventReceived;
        if (handlers is null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string, string>)handler)(name, data);
            }
            catch
            {
            }
        }
    }

    private void RaiseInfo(string category, string key, string value, bool fromSnapshot)
    {
        Action<string, string, string, bool>? handlers = InfoReceived;
        if (handlers is null) return;
        foreach (Delegate handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<string, string, string, bool>)handler)(category, key, value, fromSnapshot);
            }
            catch
            {
            }
        }
    }

    private void SignalConnected()
    {
        if (!_live) return;
        if (Interlocked.Exchange(ref _sigConnected, 1) == 0)
        {
            Post(new Item(ItemKind.Status, GepStatus.Connected, _sessionName, null, null, null));
        }
        _wake.Set();
    }

    private void SignalEnded(uint reason, uint pid, bool notify)
    {
        if (!_live) return;
        if (pid != 0 && pid != _sessionPid) return;
        _endReason = reason;
        if (notify) Volatile.Write(ref _sigNotify, 1);
        else Volatile.Write(ref _sigEnded, 1);
        _wake.Set();
    }

    [UnmanagedCallersOnly]
    private static void OnConnected(uint id)
    {
        try
        {
            Volatile.Read(ref s_owner)?.SignalConnected();
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnConnectFailed(uint id, uint reason, uint pid)
    {
        try
        {
            Volatile.Read(ref s_owner)?.SignalEnded(reason, pid, false);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDisconnected(uint id, uint reason, uint pid)
    {
        try
        {
            Volatile.Read(ref s_owner)?.SignalEnded(reason, pid, false);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnNotify(uint id)
    {
        try
        {
            Volatile.Read(ref s_owner)?.SignalEnded(0, 0, true);
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(uint id, uint batch, uint index, byte* record, byte* data, uint length)
    {
        try
        {
            GepClient? owner = Volatile.Read(ref s_owner);
            if (owner is null || !owner._live) return;
            owner.Post(new Item(ItemKind.Event, default, null, CopyString(record, EventNameMax), CopyBuffer(data, length, EventDataMax), null));
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnInfo(uint id, uint batch, uint index, byte* category, byte* key, byte* value, uint length)
    {
        try
        {
            GepClient? owner = Volatile.Read(ref s_owner);
            if (owner is null || !owner._live) return;
            owner.Post(new Item(ItemKind.Info, default, null, CopyString(category, TextMax), CopyString(key, TextMax), CopyBuffer(value, length, ValueMax)));
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly]
    private static void OnSnapshot(uint id, uint batch, uint index, byte* category, byte* key, byte* value, uint length)
    {
        try
        {
            GepClient? owner = Volatile.Read(ref s_owner);
            if (owner is null || !owner._live) return;
            owner.Post(new Item(ItemKind.Snapshot, default, null, CopyString(category, TextMax), CopyString(key, TextMax), CopyBuffer(value, length, ValueMax)));
        }
        catch
        {
        }
    }

    private static byte[] CopyString(byte* p, int limit)
    {
        if (p == null) return Array.Empty<byte>();
        int n = 0;
        while (n < limit && p[n] != 0) n++;
        return new ReadOnlySpan<byte>(p, n).ToArray();
    }

    private static byte[] CopyBuffer(byte* p, uint length, int limit)
    {
        if (p == null || length == 0) return Array.Empty<byte>();
        return new ReadOnlySpan<byte>(p, (int)Math.Min(length, (uint)limit)).ToArray();
    }

    private static string Text(byte[]? raw)
    {
        if (raw is null) return "";
        int end = raw.Length;
        while (end > 0 && raw[end - 1] == 0) end--;
        return Encoding.UTF8.GetString(raw, 0, end);
    }

    private static bool EnsureLoaded(out string problem)
    {
        lock (s_loadLock)
        {
            problem = "";
            if (s_loaded) return true;

            string path = FindConsumerDll();
            if (path.Length == 0)
            {
                problem = ConsumerDll + " not found";
                return false;
            }

            nint lib;
            try
            {
                lib = NativeLibrary.Load(path);
            }
            catch
            {
                problem = "cannot load " + ConsumerDll;
                return false;
            }

            if (!NativeLibrary.TryGetExport(lib, "InitializeCallbacks", out nint initCallbacks) ||
                !NativeLibrary.TryGetExport(lib, "InitializeConsumer", out nint initConsumer) ||
                !NativeLibrary.TryGetExport(lib, "UnInitializeConsumer", out nint uninitConsumer))
            {
                problem = "unsupported " + ConsumerDll;
                return false;
            }
            s_initializeCallbacks = (delegate* unmanaged<void*, void*, void*, void*, void*, void*, byte>)initCallbacks;
            s_initializeConsumer = (delegate* unmanaged<uint, uint, byte*, byte>)initConsumer;
            s_uninitializeConsumer = (delegate* unmanaged<uint, uint, byte>)uninitConsumer;
            s_getDbInfo = NativeLibrary.TryGetExport(lib, "GetDBinfo", out nint getDbInfo)
                ? (delegate* unmanaged<uint, void*, uint, byte>)getDbInfo
                : null;

            delegate* unmanaged<uint, void> onConnected = &OnConnected;
            delegate* unmanaged<uint, uint, uint, void> onConnectFailed = &OnConnectFailed;
            delegate* unmanaged<uint, uint, uint, void> onDisconnected = &OnDisconnected;
            delegate* unmanaged<uint, uint, uint, byte*, byte*, uint, void> onEvent = &OnEvent;
            delegate* unmanaged<uint, uint, uint, byte*, byte*, byte*, uint, void> onInfo = &OnInfo;
            delegate* unmanaged<uint, void> onNotify = &OnNotify;
            if (s_initializeCallbacks((void*)onConnected, (void*)onConnectFailed, (void*)onDisconnected,
                                      (void*)onEvent, (void*)onInfo, (void*)onNotify) == 0)
            {
                problem = ConsumerDll + " init failed";
                return false;
            }
            s_loaded = true;
            return true;
        }
    }

    private static string FindConsumerDll()
    {

        if (GepAssets.EnsureExtracted(out _) && File.Exists(GepAssets.ConsumerDllPath))
            return GepAssets.ConsumerDllPath;
        string appLocal = Path.Combine(AppContext.BaseDirectory, ConsumerDll);
        if (File.Exists(appLocal)) return appLocal;

        string best = "";
        DateTime bestTime = DateTime.MinValue;
        foreach (string env in new[] { "ProgramFiles(x86)", "ProgramFiles" })
        {
            string? baseDir = Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrEmpty(baseDir)) continue;
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(Path.Combine(baseDir, "Overwolf"));
            }
            catch
            {
                continue;
            }
            foreach (string dir in dirs)
            {
                string candidate = Path.Combine(dir, ConsumerDll);
                try
                {
                    if (!File.Exists(candidate)) continue;
                    DateTime time = File.GetLastWriteTimeUtc(candidate);
                    if (time > bestTime)
                    {
                        best = candidate;
                        bestTime = time;
                    }
                }
                catch
                {
                }
            }
        }
        return best;
    }

    private static List<(uint Pid, string Token)> ListPipes()
    {
        List<(uint Pid, string Token)> found = new();
        string[] entries;
        try
        {
            entries = Directory.GetFiles(PipeDir);
        }
        catch
        {
            return found;
        }
        foreach (string entry in entries)
        {
            string name = entry.StartsWith(PipeDir, StringComparison.OrdinalIgnoreCase)
                ? entry.Substring(PipeDir.Length)
                : Path.GetFileName(entry);
            if (!name.StartsWith(PipePrefix, StringComparison.Ordinal)) continue;
            string rest = name.Substring(PipePrefix.Length);
            int underscore = rest.IndexOf('_');
            string pidText = underscore < 0 ? rest : rest.Substring(0, underscore);
            string token = underscore < 0 ? "" : rest.Substring(underscore + 1);
            if (uint.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out uint pid) && pid != 0)
            {
                found.Add((pid, token));
            }
        }
        found.Sort((a, b) =>
        {
            int c = a.Pid.CompareTo(b.Pid);
            return c != 0 ? c : string.CompareOrdinal(a.Token, b.Token);
        });
        return found;
    }

    private static bool PipeExists(uint pid)
    {
        foreach ((uint p, string _) in ListPipes())
        {
            if (p == pid) return true;
        }
        return false;
    }

    private static string ProcessName(uint pid)
    {
        string name = "";
        Process[] all;
        try
        {
            all = Process.GetProcesses();
        }
        catch
        {
            all = Array.Empty<Process>();
        }
        foreach (Process process in all)
        {
            try
            {
                if (name.Length == 0 && process.Id == (int)pid) name = process.ProcessName;
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
        return name.Length > 0 ? name : "pid " + pid.ToString(CultureInfo.InvariantCulture);
    }

    private static string RejectReason()
    {
        int code = VerifyOwnSignature();
        string text = unchecked((uint)code) switch
        {
            0 => "rejected by game",
            0x800B0100 => "exe has no embedded signature",
            0x800B0109 => "signing certificate is not trusted",
            0x800B0101 => "signing certificate expired",
            0x80096010 => "signature does not match exe",
            _ => "signature check failed",
        };
        return code == 0 ? text : text + " (0x" + unchecked((uint)code).ToString("x8", CultureInfo.InvariantCulture) + ")";
    }

    private static int VerifyOwnSignature()
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path)) return 0;
        try
        {
            fixed (char* p = path)
            {
                WinTrustFileInfo file = new()
                {
                    Size = (uint)sizeof(WinTrustFileInfo),
                    FilePath = (nint)p,
                };
                WinTrustData data = new()
                {
                    Size = (uint)sizeof(WinTrustData),
                    UiChoice = 2,
                    RevocationChecks = 0,
                    UnionChoice = 1,
                    FileInfo = (nint)(&file),
                    StateAction = 0,
                    ProvFlags = 0x1010,
                };
                Guid action = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                return WinVerifyTrust(-1, &action, &data);
            }
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint window, Guid* action, WinTrustData* data);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        public nint FilePath;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public nint FileInfo;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    private enum ItemKind : byte { Status, Event, Info, Snapshot }

    private readonly record struct Item(ItemKind Kind, GepStatus Status, string? Detail, byte[]? A, byte[]? B, byte[]? C);

    private sealed class StatusState
    {
        public StatusState(GepStatus status, string detail)
        {
            Status = status;
            Detail = detail;
        }

        public GepStatus Status { get; }

        public string Detail { get; }
    }
}
