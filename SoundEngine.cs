using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Lelve;

public sealed unsafe class SoundEngine : IDisposable
{
    const int Rate = 48000;
    const int MaxVoices = 8;
    const int MaxOutputs = MaxVoices + 2;
    const int FadeFrames = Rate / 200;
    const int MaxSeconds = 60;
    const int MaxCached = 16;
    const long MaxCachedSamples = 16L << 20;
    const int DecodeWaitMs = 2000;
    const long MaxRiffBytes = 256L << 20;
    const uint FirstAudioStream = 0xFFFFFFFD;
    const uint AllStreams = 0xFFFFFFFE;
    const uint StreamFlags = 0x00040000u | 0x80000000u | 0x08000000u;

    static readonly Guid ClsidDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    static readonly Guid IidDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    static readonly Guid IidRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    static readonly Guid IidUnknown = new("00000000-0000-0000-C000-000000000046");
    static readonly Guid IidNotificationClient = new("7991EEC9-7E89-4D85-8390-6C703CEC60C0");
    static readonly Guid PkeyDeviceFormat = new("F19F064D-082C-4E27-BC73-6882A1BB8E4C");
    static readonly Guid MtMajorType = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    static readonly Guid MtSubtype = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    static readonly Guid MtChannels = new("37E48BF5-645E-4C5B-89DE-ADA9E29B696A");
    static readonly Guid MtSampleRate = new("5FAEEAE7-0290-4C31-9E8A-C534F68D9DBA");
    static readonly Guid MtBitsPerSample = new("F2DEB57F-40FA-4764-AA33-ED4F2D1FF669");
    static readonly Guid MtBlockAlign = new("322DE230-9EEB-43BD-AB7A-FF412251541D");
    static readonly Guid MtBytesPerSecond = new("1AAB75C8-CFEF-451C-AB95-AC034B8E1731");
    static readonly Guid MediaTypeAudio = new("73647561-0000-0010-8000-00AA00389B71");
    static readonly Guid AudioFormatFloat = new("00000003-0000-0010-8000-00AA00389B71");

    readonly object _lock = new();
    readonly Dictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    readonly BlockingCollection<Entry> _decodeQueue = new();
    readonly ConcurrentQueue<Command> _commands = new();
    readonly AutoResetEvent _signal = new(false);
    readonly nint _signalHandle;
    readonly Thread _renderThread;
    readonly Thread _decodeThread;
    readonly List<Voice> _voices = new();
    readonly List<Output> _outputs = new();
    readonly Stack<Output> _idle = new();
    nint _enumerator;
    nint _device;
    nint _notifier;
    volatile string? _deviceId;
    volatile bool _quit;
    volatile bool _dirty = true;
    bool _growFailed;
    long _retryAt;
    long _useCounter;
    int _nextId;
    int _disposed;
    int _liveVoices;
    int _underruns;

    public SoundEngine()
    {
        _signalHandle = _signal.SafeWaitHandle.DangerousGetHandle();
        _renderThread = new Thread(RenderLoop) { IsBackground = true, Name = "Lelve sound output", Priority = ThreadPriority.Highest };
        _decodeThread = new Thread(DecodeLoop) { IsBackground = true, Name = "Lelve sound decoder" };
        _renderThread.Start();
        _decodeThread.Start();
    }

    public void Preload(string? path)
    {
        if (Volatile.Read(ref _disposed) == 0) Lookup(path);
    }

    public int Play(string? path, double volume)
    {
        long started = Stopwatch.GetTimestamp();
        if (Volatile.Read(ref _disposed) != 0) return 0;
        var entry = Lookup(path);
        if (entry == null) return 0;
        if (!entry.Done.IsSet)
        {
            int left = DecodeWaitMs - (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (left <= 0 || !entry.Done.Wait(left)) return 0;
        }
        var clip = entry.Clip;
        if (clip == null || Volatile.Read(ref _disposed) != 0) return 0;
        float gain = double.IsNaN(volume) ? 0f : (float)Math.Clamp(volume, 0.0, 1.0);
        int id = Interlocked.Increment(ref _nextId);
        if (id == 0) id = Interlocked.Increment(ref _nextId);
        _commands.Enqueue(new Command(new Voice(id, clip, gain), 0));
        Wake();
        return id;
    }

    public void Stop(int voice)
    {
        if (voice == 0 || Volatile.Read(ref _disposed) != 0) return;
        _commands.Enqueue(new Command(null, voice));
        Wake();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _quit = true;
        _decodeQueue.CompleteAdding();
        Wake();
        bool stopped = _renderThread.Join(3000) & _decodeThread.Join(3000);
        lock (_lock) _cache.Clear();
        if (!stopped) return;
        _signal.Dispose();
        _decodeQueue.Dispose();
    }

    void Wake()
    {
        try { _signal.Set(); }
        catch (ObjectDisposedException) { }
    }

    void Invalidate()
    {
        _dirty = true;
        Volatile.Write(ref _retryAt, 0);
        Wake();
    }

    Entry? Lookup(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        FileInfo file;
        try
        {
            file = new FileInfo(path);
            if (!file.Exists || file.Length == 0) return null;
        }
        catch (Exception)
        {
            return null;
        }
        string full = file.FullName;
        string key = $"{full}|{file.LastWriteTimeUtc.Ticks}|{file.Length}";
        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var found))
            {
                found.LastUse = ++_useCounter;
                return found;
            }
            if (Volatile.Read(ref _disposed) != 0) return null;
            Trim(full);
            var entry = new Entry(full) { LastUse = ++_useCounter };
            try { _decodeQueue.Add(entry); }
            catch (InvalidOperationException) { return null; }
            _cache[key] = entry;
            return entry;
        }
    }

    void Trim(string path)
    {
        List<string>? drop = null;
        foreach (var pair in _cache)
            if (string.Equals(pair.Value.Path, path, StringComparison.OrdinalIgnoreCase)) (drop ??= new List<string>()).Add(pair.Key);
        if (drop != null) foreach (var key in drop) _cache.Remove(key);
        while (true)
        {
            string? victim = null;
            long oldest = long.MaxValue, samples = 0;
            foreach (var pair in _cache)
            {
                if (!pair.Value.Done.IsSet) continue;
                samples += pair.Value.Clip?.Data.Length ?? 0;
                if (pair.Value.LastUse < oldest)
                {
                    victim = pair.Key;
                    oldest = pair.Value.LastUse;
                }
            }
            if (victim == null || (_cache.Count < MaxCached && samples <= MaxCachedSamples)) break;
            _cache.Remove(victim);
        }
    }

    void DecodeLoop()
    {
        bool com = false, mediaFoundation = false;
        try
        {
            com = CoInitializeEx(0, 0) >= 0;
            try { mediaFoundation = MFStartup(0x00020070, 1) >= 0; }
            catch (Exception) { mediaFoundation = false; }
            foreach (var entry in _decodeQueue.GetConsumingEnumerable())
            {
                Clip? clip = null;
                if (!_quit)
                {
                    try { clip = Decode(entry.Path, mediaFoundation); }
                    catch (Exception) { clip = null; }
                }
                entry.Clip = clip;
                entry.Done.Set();
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            if (mediaFoundation) MFShutdown();
            if (com) CoUninitialize();
        }
    }

    Clip? Decode(string path, bool mediaFoundation)
    {
        int channels = 0, rate = 0;
        float[]? samples = null;
        if (mediaFoundation)
        {
            try { samples = DecodeWithMediaFoundation(path, out channels, out rate); }
            catch (Exception) { samples = null; }
        }
        samples ??= DecodeRiff(path, out channels, out rate);
        if (samples == null || channels <= 0 || rate <= 0) return null;
        var stereo = ToOutputFormat(samples, channels, rate);
        return stereo.Length >= 2 ? new Clip(stereo) : null;
    }

    float[]? DecodeWithMediaFoundation(string path, out int channels, out int rate)
    {
        channels = 0;
        rate = 0;
        nint reader = 0, type = 0;
        try
        {
            fixed (char* url = path)
                if (MFCreateSourceReaderFromURL(url, 0, &reader) < 0) return null;
            SelectStream(reader, AllStreams, false);
            if (SelectStream(reader, FirstAudioStream, true) < 0) return null;
            if (!RequestFloat(reader, true) && !RequestFloat(reader, false)) return null;
            if (CurrentType(reader, &type) < 0) return null;
            uint ch = 0, hz = 0, bits = 0;
            Guid subtype = default;
            GetUInt32(type, MtChannels, &ch);
            GetUInt32(type, MtSampleRate, &hz);
            GetUInt32(type, MtBitsPerSample, &bits);
            GetGuid(type, MtSubtype, &subtype);
            if (subtype != AudioFormatFloat || bits != 32 || ch == 0 || ch > 32 || hz == 0 || hz > 768000) return null;
            channels = (int)ch;
            rate = (int)hz;
            long limit = (long)MaxSeconds * rate * channels;
            var data = new float[(int)Math.Min(limit, (long)rate * channels)];
            long count = 0;
            while (!_quit && count < limit)
            {
                uint flags = 0;
                nint sample = 0;
                if (ReadSample(reader, &flags, &sample) < 0) break;
                if (sample != 0)
                {
                    Append(sample, ref data, ref count, limit);
                    Release(ref sample);
                }
                if ((flags & 3) != 0) break;
            }
            count -= count % channels;
            if (count == 0) return null;
            Array.Resize(ref data, (int)count);
            return data;
        }
        finally
        {
            Release(ref type);
            Release(ref reader);
        }
    }

    static bool RequestFloat(nint reader, bool exact)
    {
        nint type = 0;
        try
        {
            if (MFCreateMediaType(&type) < 0) return false;
            SetGuid(type, MtMajorType, MediaTypeAudio);
            SetGuid(type, MtSubtype, AudioFormatFloat);
            if (exact)
            {
                SetUInt32(type, MtChannels, 2);
                SetUInt32(type, MtSampleRate, Rate);
                SetUInt32(type, MtBitsPerSample, 32);
                SetUInt32(type, MtBlockAlign, 8);
                SetUInt32(type, MtBytesPerSecond, Rate * 8);
            }
            return SetCurrentType(reader, type) >= 0;
        }
        finally
        {
            Release(ref type);
        }
    }

    static void Append(nint sample, ref float[] data, ref long count, long limit)
    {
        nint buffer = 0;
        if (ContiguousBuffer(sample, &buffer) < 0) return;
        byte* bytes;
        uint max, length;
        if (LockBuffer(buffer, &bytes, &max, &length) >= 0)
        {
            long floats = Math.Min(length / 4, limit - count);
            if (count + floats > data.Length)
                Array.Resize(ref data, (int)Math.Min(limit, Math.Max(count + floats, (long)data.Length * 2)));
            new ReadOnlySpan<float>(bytes, (int)floats).CopyTo(data.AsSpan((int)count));
            count += floats;
            UnlockBuffer(buffer);
        }
        Release(ref buffer);
    }

    static float[]? DecodeRiff(string path, out int channels, out int rate)
    {
        channels = 0;
        rate = 0;
        byte[] b;
        try
        {
            if (new FileInfo(path).Length > MaxRiffBytes) return null;
            b = File.ReadAllBytes(path);
        }
        catch (Exception)
        {
            return null;
        }
        if (b.Length < 12 || BitConverter.ToUInt32(b, 0) != 0x46464952 || BitConverter.ToUInt32(b, 8) != 0x45564157) return null;
        int tag = 0, bits = 0, offset = -1, length = 0;
        for (long p = 12; p + 8 <= b.Length;)
        {
            uint id = BitConverter.ToUInt32(b, (int)p);
            long size = BitConverter.ToUInt32(b, (int)p + 4);
            int body = (int)p + 8;
            if (id == 0x20746D66 && size >= 16 && body + 16 <= b.Length)
            {
                tag = BitConverter.ToUInt16(b, body);
                channels = BitConverter.ToUInt16(b, body + 2);
                rate = BitConverter.ToInt32(b, body + 4);
                bits = BitConverter.ToUInt16(b, body + 14);
                if (tag == 0xFFFE && size >= 26 && body + 26 <= b.Length) tag = BitConverter.ToUInt16(b, body + 24);
            }
            else if (id == 0x61746164)
            {
                offset = body;
                length = (int)Math.Min(size, b.Length - body);
                break;
            }
            p = body + size + (size & 1);
        }
        int width = bits / 8;
        bool isFloat = tag == 3 && (bits == 32 || bits == 64);
        bool isInt = tag == 1 && bits is 8 or 16 or 24 or 32;
        if (offset < 0 || channels <= 0 || rate <= 0 || !(isFloat || isInt)) return null;
        long frames = Math.Min(length / (width * channels), (long)MaxSeconds * rate);
        var data = new float[frames * channels];
        for (int i = 0; i < data.Length; i++)
        {
            int q = offset + i * width;
            data[i] = isFloat
                ? bits == 32 ? BitConverter.ToSingle(b, q) : (float)BitConverter.ToDouble(b, q)
                : bits switch
                {
                    8 => (b[q] - 128) / 128f,
                    16 => BitConverter.ToInt16(b, q) / 32768f,
                    24 => (b[q] | b[q + 1] << 8 | (sbyte)b[q + 2] << 16) / 8388608f,
                    _ => BitConverter.ToInt32(b, q) / 2147483648f,
                };
        }
        return data;
    }

    static float[] ToOutputFormat(float[] source, int channels, int rate)
    {
        long frames = source.Length / channels;
        if (channels == 2 && rate == Rate) return source;
        long count = Math.Min(frames * Rate / rate, (long)MaxSeconds * Rate);
        var result = new float[count * 2];
        double step = (double)rate / Rate;
        int right = channels > 1 ? 1 : 0;
        for (long i = 0; i < count; i++)
        {
            double at = i * step;
            long a = (long)at;
            long c = Math.Min(a + 1, frames - 1);
            float t = (float)(at - a);
            long sa = a * channels, sc = c * channels;
            result[2 * i] = source[sa] + (source[sc] - source[sa]) * t;
            result[2 * i + 1] = source[sa + right] + (source[sc + right] - source[sa + right]) * t;
        }
        return result;
    }

    void RenderLoop()
    {
        bool com = false;
        nint task = 0;
        try
        {
            com = CoInitializeEx(0, 0) >= 0;
            task = JoinProAudio();
            OpenEnumerator();
            while (!_quit)
            {
                if (_dirty && Stopwatch.GetTimestamp() >= Volatile.Read(ref _retryAt)) Reopen();
                while (_commands.TryDequeue(out var command))
                {
                    if (command.Start != null) Begin(command.Start);
                    else End(command.Stop);
                }
                for (int i = _voices.Count - 1; i >= 0; i--)
                    if (i < _voices.Count) Pump(_voices[i]);
                Volatile.Write(ref _liveVoices, _voices.Count);
                if (_voices.Count == 0 && !_dirty && _device != 0 && !_growFailed && _outputs.Count < MaxOutputs)
                {
                    if (!_signal.WaitOne(0) && CreateOutput() is { } spare) _idle.Push(spare);
                    continue;
                }
                _signal.WaitOne(_voices.Count > 0 || _dirty ? 20 : Timeout.Infinite);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            CloseAll();
            Volatile.Write(ref _liveVoices, 0);
            if (task != 0) AvRevertMmThreadCharacteristics(task);
            if (com) CoUninitialize();
        }
    }

    static nint JoinProAudio()
    {
        try
        {
            uint index = 0;
            fixed (char* name = "Pro Audio") return AvSetMmThreadCharacteristicsW(name, &index);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    void OpenEnumerator()
    {
        Guid clsid = ClsidDeviceEnumerator, iid = IidDeviceEnumerator;
        nint enumerator = 0;
        if (CoCreateInstance(&clsid, 0, 1, &iid, &enumerator) < 0) return;
        _enumerator = enumerator;
        _notifier = CreateNotifier();
        if (RegisterNotifications(_enumerator, _notifier) < 0) Release(ref _notifier);
    }

    void Reopen()
    {
        _dirty = false;
        foreach (var output in _outputs) Close(output);
        _outputs.Clear();
        _idle.Clear();
        Release(ref _device);
        _deviceId = null;
        _growFailed = false;
        if (_enumerator == 0) OpenEnumerator();
        nint device = 0;
        if (_enumerator != 0 && DefaultDevice(_enumerator, &device) >= 0 && device != 0)
        {
            _device = device;
            _deviceId = DeviceId(device);
        }
        Volatile.Write(ref _retryAt, Stopwatch.GetTimestamp() + Stopwatch.Frequency / (_device != 0 ? 4 : 1));
        var moving = _voices.ToArray();
        _voices.Clear();
        foreach (var voice in moving)
        {
            voice.Out = null;
            if (_device != 0 && !voice.Ending) Launch(voice);
        }
    }

    void Begin(Voice voice)
    {
        if (_device == 0 && Stopwatch.GetTimestamp() >= Volatile.Read(ref _retryAt)) Reopen();
        if (_device == 0) return;
        Voice? oldest = null;
        int playing = 0;
        foreach (var other in _voices)
            if (!other.Ending)
            {
                playing++;
                oldest ??= other;
            }
        if (playing >= MaxVoices && oldest != null) oldest.Fade = FadeFrames;
        Launch(voice);
        if (voice.Out != null || !_dirty) return;
        Reopen();
        voice.Pos = 0;
        voice.Queued = false;
        if (_device != 0) Launch(voice);
    }

    void End(int id)
    {
        foreach (var voice in _voices)
            if (voice.Id == id)
            {
                if (!voice.Ending) voice.Fade = FadeFrames;
                return;
            }
    }

    void Launch(Voice voice)
    {
        var output = Acquire();
        if (output == null) return;
        voice.Out = output;
        _voices.Add(voice);
        Pump(voice, true);
        if (voice.Out == output && StartClient(output.Client) < 0) Fail(voice);
    }

    Output? Acquire()
    {
        if (_idle.Count > 0) return _idle.Pop();
        if (_outputs.Count < MaxOutputs && CreateOutput() is { } fresh) return fresh;
        Voice? victim = null;
        foreach (var voice in _voices)
            if (voice.Ending)
            {
                victim = voice;
                break;
            }
        victim ??= _voices.Count > 0 ? _voices[0] : null;
        if (victim == null) return null;
        Finish(victim);
        return _idle.Count > 0 ? _idle.Pop() : null;
    }

    void Pump(Voice voice, bool priming = false)
    {
        var output = voice.Out;
        if (output == null) return;
        uint padding;
        if (Padding(output.Client, &padding) < 0)
        {
            Fail(voice);
            return;
        }
        if (voice.Queued)
        {
            if (padding == 0) Finish(voice);
            return;
        }
        if (padding == 0 && voice.Pos > 0 && !priming) _underruns++;
        int left = voice.Clip.Frames - voice.Pos;
        if (voice.Fade >= 0) left = Math.Min(left, voice.Fade);
        if (left <= 0)
        {
            voice.Queued = true;
            if (padding == 0) Finish(voice);
            return;
        }
        int count = Math.Min(output.Frames - (int)padding, left);
        if (count <= 0) return;
        byte* target;
        if (GetBuffer(output.Render, (uint)count, &target) < 0)
        {
            Fail(voice);
            return;
        }
        float* destination = (float*)target;
        float gain = voice.Gain;
        int fade = voice.Fade;
        fixed (float* start = voice.Clip.Data)
        {
            float* source = start + (long)voice.Pos * 2;
            for (int i = 0; i < count; i++)
            {
                float g = fade < 0 ? gain : gain * (fade - i) * (1f / FadeFrames);
                destination[2 * i] = Math.Clamp(source[2 * i] * g, -1f, 1f);
                destination[2 * i + 1] = Math.Clamp(source[2 * i + 1] * g, -1f, 1f);
            }
        }
        if (ReleaseBuffer(output.Render, (uint)count) < 0)
        {
            Fail(voice);
            return;
        }
        voice.Pos += count;
        if (fade >= 0) voice.Fade = fade - count;
        if (voice.Pos >= voice.Clip.Frames || voice.Fade == 0) voice.Queued = true;
    }

    void Finish(Voice voice)
    {
        var output = voice.Out;
        voice.Out = null;
        _voices.Remove(voice);
        if (output == null) return;
        StopClient(output.Client);
        ResetClient(output.Client);
        _idle.Push(output);
    }

    void Fail(Voice voice)
    {
        voice.Out = null;
        _voices.Remove(voice);
        _dirty = true;
    }

    Output? CreateOutput()
    {
        nint client = 0, render = 0;
        uint frames = 0;
        var format = new PcmFormat { Tag = 3, Channels = 2, SampleRate = Rate, BytesPerSecond = Rate * 8, BlockAlign = 8, BitsPerSample = 32 };
        if (_device != 0
            && Activate(_device, IidAudioClient, &client) >= 0
            && Initialize(client, &format) >= 0
            && SetEventHandle(client, _signalHandle) >= 0
            && BufferSize(client, &frames) >= 0 && frames > 0
            && GetService(client, IidRenderClient, &render) >= 0)
        {
            var output = new Output(client, render, (int)frames);
            _outputs.Add(output);
            return output;
        }
        Release(ref render);
        Release(ref client);
        _growFailed = true;
        return null;
    }

    static void Close(Output output)
    {
        if (output.Client != 0) StopClient(output.Client);
        Release(ref output.Render);
        Release(ref output.Client);
    }

    void CloseAll()
    {
        foreach (var output in _outputs) Close(output);
        _outputs.Clear();
        _idle.Clear();
        _voices.Clear();
        if (_notifier != 0)
        {
            if (_enumerator != 0) UnregisterNotifications(_enumerator, _notifier);
            Release(ref _notifier);
        }
        Release(ref _device);
        Release(ref _enumerator);
    }

    nint CreateNotifier()
    {
        var notifier = (Notifier*)NativeMemory.AllocZeroed((nuint)sizeof(Notifier));
        void** table = (void**)notifier->Table;
        table[0] = (void*)(delegate* unmanaged<Notifier*, Guid*, void**, int>)&NotifierQuery;
        table[1] = (void*)(delegate* unmanaged<Notifier*, uint>)&NotifierAddRef;
        table[2] = (void*)(delegate* unmanaged<Notifier*, uint>)&NotifierRelease;
        table[3] = (void*)(delegate* unmanaged<Notifier*, char*, uint, int>)&NotifierStateChanged;
        table[4] = (void*)(delegate* unmanaged<Notifier*, char*, int>)&NotifierAdded;
        table[5] = (void*)(delegate* unmanaged<Notifier*, char*, int>)&NotifierRemoved;
        table[6] = (void*)(delegate* unmanaged<Notifier*, int, int, char*, int>)&NotifierDefaultChanged;
        table[7] = (void*)(delegate* unmanaged<Notifier*, char*, PropertyKey, int>)&NotifierPropertyChanged;
        notifier->Vtable = table;
        notifier->Refs = 1;
        notifier->Handle = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        return (nint)notifier;
    }

    [UnmanagedCallersOnly]
    static int NotifierQuery(Notifier* self, Guid* iid, void** result)
    {
        if (*iid == IidUnknown || *iid == IidNotificationClient)
        {
            Interlocked.Increment(ref self->Refs);
            *result = self;
            return 0;
        }
        *result = null;
        return unchecked((int)0x80004002);
    }

    [UnmanagedCallersOnly]
    static uint NotifierAddRef(Notifier* self) => (uint)Interlocked.Increment(ref self->Refs);

    [UnmanagedCallersOnly]
    static uint NotifierRelease(Notifier* self)
    {
        int refs = Interlocked.Decrement(ref self->Refs);
        if (refs == 0)
        {
            GCHandle.FromIntPtr(self->Handle).Free();
            NativeMemory.Free(self);
        }
        return (uint)refs;
    }

    [UnmanagedCallersOnly]
    static int NotifierStateChanged(Notifier* self, char* id, uint state)
    {
        DeviceEvent(self, id, true, true, false);
        return 0;
    }

    [UnmanagedCallersOnly]
    static int NotifierAdded(Notifier* self, char* id)
    {
        DeviceEvent(self, id, false, true, false);
        return 0;
    }

    [UnmanagedCallersOnly]
    static int NotifierRemoved(Notifier* self, char* id)
    {
        DeviceEvent(self, id, true, false, false);
        return 0;
    }

    [UnmanagedCallersOnly]
    static int NotifierDefaultChanged(Notifier* self, int flow, int role, char* id)
    {
        if (flow == 0 && role == 0) DeviceEvent(self, id, false, false, true);
        return 0;
    }

    [UnmanagedCallersOnly]
    static int NotifierPropertyChanged(Notifier* self, char* id, PropertyKey key)
    {
        if (key.Format == PkeyDeviceFormat && key.Id == 0) DeviceEvent(self, id, true, false, false);
        return 0;
    }

    static void DeviceEvent(Notifier* self, char* id, bool ifCurrent, bool ifNone, bool ifDifferent)
    {
        try
        {
            if (GCHandle.FromIntPtr(self->Handle).Target is not SoundEngine engine || engine._quit) return;
            string? changed = id == null ? null : new string(id);
            string? current = engine._deviceId;
            bool same = changed != null && string.Equals(changed, current, StringComparison.OrdinalIgnoreCase);
            if ((ifCurrent && same) || (ifNone && current == null) || (ifDifferent && !same)) engine.Invalidate();
        }
        catch (Exception)
        {
        }
    }

    static void* Slot(nint obj, int index) => (*(void***)obj)[index];

    static void Release(ref nint obj)
    {
        if (obj == 0) return;
        ((delegate* unmanaged<nint, uint>)Slot(obj, 2))(obj);
        obj = 0;
    }

    static int DefaultDevice(nint enumerator, nint* device) =>
        ((delegate* unmanaged<nint, int, int, nint*, int>)Slot(enumerator, 4))(enumerator, 0, 0, device);

    static int RegisterNotifications(nint enumerator, nint client) =>
        ((delegate* unmanaged<nint, nint, int>)Slot(enumerator, 6))(enumerator, client);

    static int UnregisterNotifications(nint enumerator, nint client) =>
        ((delegate* unmanaged<nint, nint, int>)Slot(enumerator, 7))(enumerator, client);

    static int Activate(nint device, Guid iid, nint* result) =>
        ((delegate* unmanaged<nint, Guid*, uint, void*, nint*, int>)Slot(device, 3))(device, &iid, 0x17, null, result);

    static string? DeviceId(nint device)
    {
        char* id = null;
        if (((delegate* unmanaged<nint, char**, int>)Slot(device, 5))(device, &id) < 0 || id == null) return null;
        try { return new string(id); }
        finally { Marshal.FreeCoTaskMem((nint)id); }
    }

    static int Initialize(nint client, PcmFormat* format) =>
        ((delegate* unmanaged<nint, int, uint, long, long, PcmFormat*, Guid*, int>)Slot(client, 3))(client, 0, StreamFlags, 0, 0, format, null);

    static int BufferSize(nint client, uint* frames) =>
        ((delegate* unmanaged<nint, uint*, int>)Slot(client, 4))(client, frames);

    static int Padding(nint client, uint* frames) =>
        ((delegate* unmanaged<nint, uint*, int>)Slot(client, 6))(client, frames);

    static int StartClient(nint client) => ((delegate* unmanaged<nint, int>)Slot(client, 10))(client);

    static int StopClient(nint client) => ((delegate* unmanaged<nint, int>)Slot(client, 11))(client);

    static int ResetClient(nint client) => ((delegate* unmanaged<nint, int>)Slot(client, 12))(client);

    static int SetEventHandle(nint client, nint handle) =>
        ((delegate* unmanaged<nint, nint, int>)Slot(client, 13))(client, handle);

    static int GetService(nint client, Guid iid, nint* service) =>
        ((delegate* unmanaged<nint, Guid*, nint*, int>)Slot(client, 14))(client, &iid, service);

    static int GetBuffer(nint render, uint frames, byte** data) =>
        ((delegate* unmanaged<nint, uint, byte**, int>)Slot(render, 3))(render, frames, data);

    static int ReleaseBuffer(nint render, uint frames) =>
        ((delegate* unmanaged<nint, uint, uint, int>)Slot(render, 4))(render, frames, 0);

    static int SelectStream(nint reader, uint stream, bool selected) =>
        ((delegate* unmanaged<nint, uint, int, int>)Slot(reader, 4))(reader, stream, selected ? 1 : 0);

    static int CurrentType(nint reader, nint* type) =>
        ((delegate* unmanaged<nint, uint, nint*, int>)Slot(reader, 6))(reader, FirstAudioStream, type);

    static int SetCurrentType(nint reader, nint type) =>
        ((delegate* unmanaged<nint, uint, uint*, nint, int>)Slot(reader, 7))(reader, FirstAudioStream, null, type);

    static int ReadSample(nint reader, uint* flags, nint* sample)
    {
        uint actual;
        long timestamp;
        return ((delegate* unmanaged<nint, uint, uint, uint*, uint*, long*, nint*, int>)Slot(reader, 9))(reader, FirstAudioStream, 0, &actual, flags, &timestamp, sample);
    }

    static int GetUInt32(nint attributes, Guid key, uint* value) =>
        ((delegate* unmanaged<nint, Guid*, uint*, int>)Slot(attributes, 7))(attributes, &key, value);

    static int GetGuid(nint attributes, Guid key, Guid* value) =>
        ((delegate* unmanaged<nint, Guid*, Guid*, int>)Slot(attributes, 10))(attributes, &key, value);

    static int SetUInt32(nint attributes, Guid key, uint value) =>
        ((delegate* unmanaged<nint, Guid*, uint, int>)Slot(attributes, 21))(attributes, &key, value);

    static int SetGuid(nint attributes, Guid key, Guid value) =>
        ((delegate* unmanaged<nint, Guid*, Guid*, int>)Slot(attributes, 24))(attributes, &key, &value);

    static int ContiguousBuffer(nint sample, nint* buffer) =>
        ((delegate* unmanaged<nint, nint*, int>)Slot(sample, 41))(sample, buffer);

    static int LockBuffer(nint buffer, byte** data, uint* max, uint* length) =>
        ((delegate* unmanaged<nint, byte**, uint*, uint*, int>)Slot(buffer, 3))(buffer, data, max, length);

    static int UnlockBuffer(nint buffer) => ((delegate* unmanaged<nint, int>)Slot(buffer, 4))(buffer);

    [DllImport("ole32.dll")]
    static extern int CoInitializeEx(nint reserved, uint model);

    [DllImport("ole32.dll")]
    static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* result);

    [DllImport("avrt.dll")]
    static extern nint AvSetMmThreadCharacteristicsW(char* task, uint* index);

    [DllImport("avrt.dll")]
    static extern int AvRevertMmThreadCharacteristics(nint handle);

    [DllImport("mfplat.dll")]
    static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    static extern int MFCreateMediaType(nint* type);

    [DllImport("mfreadwrite.dll")]
    static extern int MFCreateSourceReaderFromURL(char* url, nint attributes, nint* reader);

    sealed class Clip
    {
        public Clip(float[] data)
        {
            Data = data;
            Frames = data.Length / 2;
        }

        public readonly float[] Data;
        public readonly int Frames;
    }

    sealed class Entry
    {
        public Entry(string path) => Path = path;

        public readonly string Path;
        public readonly ManualResetEventSlim Done = new(false);
        public Clip? Clip;
        public long LastUse;
    }

    sealed class Output
    {
        public Output(nint client, nint render, int frames)
        {
            Client = client;
            Render = render;
            Frames = frames;
        }

        public nint Client;
        public nint Render;
        public readonly int Frames;
    }

    sealed class Voice
    {
        public Voice(int id, Clip clip, float gain)
        {
            Id = id;
            Clip = clip;
            Gain = gain;
        }

        public readonly int Id;
        public readonly Clip Clip;
        public readonly float Gain;
        public Output? Out;
        public int Pos;
        public int Fade = -1;
        public bool Queued;

        public bool Ending => Fade >= 0 || Queued;
    }

    readonly record struct Command(Voice? Start, int Stop);

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct PcmFormat
    {
        public ushort Tag;
        public ushort Channels;
        public int SampleRate;
        public int BytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Notifier
    {
        public void** Vtable;
        public nint Handle;
        public int Refs;
        public fixed long Table[8];
    }
}
