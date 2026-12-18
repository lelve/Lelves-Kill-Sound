using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace Lelve;

public sealed class GameSounds : IDisposable
{
    const int TickMs = 20;
    const int HitCutMs = 150;
    const long LogLimit = 2_000_000;
    const int LogValueMax = 600;

    readonly IReadOnlyList<SoundSlot> _slots;
    readonly Dispatcher _ui;
    readonly SoundEngine _engine = new();
    readonly KillLogic _logic;
    readonly GepClient _gep = new();
    readonly Timer _ticker;
    readonly object _playLock = new();
    readonly object _logLock = new();
    readonly string _logPath = Path.Combine(AppContext.BaseDirectory, "Lelve.log");
    StreamWriter? _log;
    int _hitVoice;
    long _hitStarted;
    bool _ticking;
    bool _disposed;

    public GameSounds(IReadOnlyList<SoundSlot> slots, Dispatcher ui)
    {
        _slots = slots;
        _ui = ui;
        _logic = new KillLogic(Play);
        _logic.Log += line => Write("logic " + line);
        _ticker = new Timer(_ => _logic.Tick());
        _gep.StatusChanged += OnStatus;
        _gep.EventReceived += (name, data) =>
        {
            Write($"event {name} {Clip(data)}");
            _logic.OnEvent(name, data);
        };
        _gep.InfoReceived += (category, key, value, snapshot) =>
        {
            Write($"{(snapshot ? "snapshot" : "info")} {category}/{key}={Clip(value)}");
            _logic.OnInfo(category, key, value, snapshot);
        };
    }

    public event Action<GepStatus, string>? StatusChanged;

    public GepStatus Status => _gep.Status;
    public string Detail => _gep.Detail;

    public void Start()
    {
        Write("lelve started");
        if (GepAssets.EnsureExtracted(out string problem))
        {
            GepAssets.EnsureCertTrusted();
            GepInjector.Start(GepAssets.GameDllPath, "RainbowSix");
        }
        else
        {
            Write("gep assets: " + problem);
        }
        Preload();
        _gep.Start();
    }

    public void Preload()
    {
        foreach (var slot in _slots) _engine.Preload(slot.File);
    }

    void OnStatus(GepStatus status, string detail)
    {
        Write($"status {status} {detail}".TrimEnd());
        bool live = status == GepStatus.Connected;
        lock (_playLock)
        {
            if (live != _ticking && !_disposed)
            {
                _ticking = live;
                _ticker.Change(live ? TickMs : Timeout.Infinite, live ? TickMs : Timeout.Infinite);
            }
        }
        if (!live) _logic.Reset();
        _ui.BeginInvoke(new Action(() => StatusChanged?.Invoke(status, detail)));
    }

    void Play(SoundKind kind)
    {
        var slot = Pick(kind);
        if (slot?.File is not { Length: > 0 } file)
        {
            Write($"play {kind}: no sound set");
            return;
        }
        double loudness = slot.Loudness;
        int voice;
        lock (_playLock)
        {
            if (_disposed) return;
            long now = Environment.TickCount64;
            if (kind != SoundKind.Hit && _hitVoice != 0 && now - _hitStarted < HitCutMs) _engine.Stop(_hitVoice);
            voice = _engine.Play(file, loudness / 100.0);
            if (kind == SoundKind.Hit)
            {
                _hitVoice = voice;
                _hitStarted = now;
            }
        }
        Write(voice != 0
            ? string.Create(CultureInfo.InvariantCulture, $"play {kind} {Path.GetFileName(file)} at {loudness:0}%")
            : $"play {kind}: could not play {file}");
    }

    SoundSlot? Pick(SoundKind kind)
    {
        var slot = Find(kind switch { SoundKind.Headshot => "headshot", SoundKind.Kill => "kill", _ => "hit" });
        if (kind == SoundKind.Headshot && string.IsNullOrEmpty(slot?.File)) slot = Find("kill");
        return slot;
    }

    SoundSlot? Find(string key)
    {
        foreach (var slot in _slots)
            if (slot.Key == key) return slot;
        return null;
    }

    static string Clip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= LogValueMax ? s : s[..LogValueMax] + "...";
    }

    void Write(string line)
    {
        lock (_logLock)
        {
            if (_disposed) return;
            try
            {
                if (_log == null)
                {
                    var stream = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _log = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                }
                _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + line);
                if (_log.BaseStream.Length > LogLimit)
                {
                    _log.Dispose();
                    _log = null;
                    File.Move(_logPath, Path.Combine(AppContext.BaseDirectory, "Lelve.old.log"), true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Dispose();
                _log = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_playLock)
        {
            if (_disposed) return;
            _ticker.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Write("lelve closing");
        GepInjector.Stop();
        _gep.Dispose();
        lock (_playLock)
        {
            _disposed = true;
            _ticker.Dispose();
            _engine.Dispose();
        }
        lock (_logLock)
        {
            _log?.Dispose();
            _log = null;
        }
    }
}
