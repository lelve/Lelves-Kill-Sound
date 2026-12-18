using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Lelve;

public enum SoundKind { Headshot, Kill, Hit }

public sealed class KillLogic
{
    const long MergeWindowMs = 2500;
    const long FlagWaitMs = 500;
    const long HitGapMs = 60;
    const long ConnectSettleMs = 1000;
    const int MaxRosterJump = 5;
    const int MaxRecords = 32;

    static readonly string[] NoFeedModes = { "TRAINING", "SHOOTING RANGE", "CLEAR HOUSE", "TUTORIAL", "LANDMARK DRILL", "FIELD TRAINING" };

    static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    [Flags]
    enum Source
    {
        None = 0,
        Feed = 1,
        KillLog = 2,
        Roster = 4,
        KillEvent = 8,
        HeadshotEvent = 16,
        ProcessedFeed = 32
    }

    sealed class KillRecord
    {
        public int Id;
        public long At;
        public Source Seen;
        public bool Played;
        public SoundKind Sound;
    }

    struct Output
    {
        public List<SoundKind>? Plays;
        public List<string>? Lines;

        public void Play(SoundKind kind) => (Plays ??= new List<SoundKind>()).Add(kind);

        public void Say(string line) => (Lines ??= new List<string>()).Add(line);
    }

    readonly object _gate = new();
    readonly Action<SoundKind> _play;
    readonly Func<long> _now;
    readonly List<KillRecord> _records = new();
    string? _infoName;
    string? _rosterName;
    int? _rosterKills;
    string? _lastKillLog;
    string _mode = string.Empty;
    bool _noFeed;
    long? _lastHit;
    long? _settleUntil;
    int _nextId;

    public KillLogic(Action<SoundKind> play, Func<long>? nowMs = null)
    {
        _play = play ?? throw new ArgumentNullException(nameof(play));
        _now = nowMs ?? (static () => Environment.TickCount64);
    }

    public string? LocalPlayer
    {
        get
        {
            lock (_gate) return LocalName();
        }
    }

    public event Action<string>? Log;

    public void OnEvent(string name, string data)
    {
        var o = new Output();
        lock (_gate)
        {
            try
            {
                long now = _now();
                Touch(now, ref o);
                switch ((name ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "killfeed":
                        Feed(data, Source.Feed, "killfeed", now, ref o);
                        break;
                    case "kill_feed":
                        Feed(data, Source.ProcessedFeed, "kill_feed", now, ref o);
                        break;
                    case "kill":
                        KillEvent(data, now, ref o);
                        break;
                    case "headshot":
                    case "head_shot":
                        HeadshotEvent(now, ref o);
                        break;
                    case "damage":
                        Damage(data, now, ref o);
                        break;
                    case "kill_log":
                        KillLog(data, false, now, ref o);
                        break;
                    case "match_end":
                        o.Say("match end");
                        break;
                }
                Resolve(now, ref o);
            }
            catch (Exception ex)
            {
                o.Say("event " + name + " failed: " + ex.Message);
            }
        }
        Flush(o);
    }

    public void OnInfo(string category, string key, string value, bool fromSnapshot)
    {
        var o = new Output();
        lock (_gate)
        {
            try
            {
                long now = _now();
                Touch(now, ref o);
                string k = (key ?? string.Empty).Trim();
                if (k.StartsWith("roster_", StringComparison.OrdinalIgnoreCase))
                {
                    Roster(value, fromSnapshot, now, ref o);
                }
                else if (Is(k, "kill_log"))
                {
                    KillLog(value, fromSnapshot, now, ref o);
                }
                else if (Is(k, "name"))
                {
                    if (Is(category, "game_info") || Is(category, "me")) Name(value, ref o);
                }
                else if (Is(k, "game_mode"))
                {
                    Mode(value, ref o);
                }
                else if (!fromSnapshot && (Is(k, "death_log") || Is(k, "ko_log")) && !IsEmpty(value))
                {
                    o.Say(k + ": no sound");
                }
                Resolve(now, ref o);
            }
            catch (Exception ex)
            {
                o.Say("info " + key + " failed: " + ex.Message);
            }
        }
        Flush(o);
    }

    public void Tick()
    {
        var o = new Output();
        lock (_gate)
        {
            if (_records.Count == 0) return;
            try
            {
                Resolve(_now(), ref o);
            }
            catch (Exception ex)
            {
                o.Say("tick failed: " + ex.Message);
            }
        }
        Flush(o);
    }

    public void Reset()
    {
        var o = new Output();
        lock (_gate)
        {
            bool had = _settleUntil.HasValue || _records.Count > 0 || _infoName != null || _rosterName != null;
            _records.Clear();
            _infoName = null;
            _rosterName = null;
            _rosterKills = null;
            _lastKillLog = null;
            _mode = string.Empty;
            _noFeed = false;
            _lastHit = null;
            _settleUntil = null;
            if (had) o.Say("reset");
        }
        Flush(o);
    }

    void Touch(long now, ref Output o)
    {
        if (_settleUntil.HasValue) return;
        _settleUntil = now + ConnectSettleMs;
        o.Say($"feed started, kill and hit signals ignored for {ConnectSettleMs} ms");
    }

    bool Settling(long now) => _settleUntil.HasValue && now < _settleUntil.Value;

    string? LocalName() => _rosterName ?? _infoName;

    bool IsLocal(string name) => Same(name, _rosterName) || Same(name, _infoName);

    void Feed(string data, Source source, string tag, long now, ref Output o)
    {
        using var doc = ParseObject(data);
        if (doc == null)
        {
            o.Say(tag + ": unreadable");
            return;
        }
        var r = doc.RootElement;
        string attacker = Text(r, "attacker");
        string victim = Text(r, "victim");
        bool down = Text(r, "event").Equals("down", StringComparison.OrdinalIgnoreCase);
        bool headshot = Flag(r, "headshot");
        if (LocalName() == null)
        {
            o.Say($"{tag}: {attacker} -> {victim}, local player unknown");
            return;
        }
        if (!IsLocal(attacker))
        {
            o.Say($"{tag}: {attacker} -> {victim}{(down ? " knock" : "")}, not yours");
            return;
        }
        if (IsLocal(victim) || Same(attacker, victim))
        {
            o.Say($"{tag}: suicide, no sound");
            return;
        }
        if (down)
        {
            o.Say($"{tag}: you knocked {victim}, no sound");
            return;
        }
        if (Settling(now))
        {
            o.Say($"{tag}: your kill on {victim} ignored while the feed settles");
            return;
        }
        Signal(source, headshot, now, $"{tag} {(headshot ? "headshot" : "kill")} on {victim}", ref o);
    }

    void KillEvent(string data, long now, ref Output o)
    {
        bool? headshot = null;
        using var doc = ParseObject(data);
        if (doc != null)
        {
            var r = doc.RootElement;
            string attacker = Text(r, "attacker");
            if (attacker.Length > 0 && !IsLocal(attacker))
            {
                o.Say($"kill event by {attacker}, not yours");
                return;
            }
            string victim = Text(r, "victim");
            if (victim.Length > 0 && IsLocal(victim))
            {
                o.Say("kill event on you, no sound");
                return;
            }
            if (TryProp(r, "headshot", out var h)) headshot = Truthy(h);
        }
        if (Settling(now))
        {
            o.Say("kill event ignored while the feed settles");
            return;
        }
        Signal(Source.KillEvent, headshot, now, "kill event", ref o);
    }

    void HeadshotEvent(long now, ref Output o)
    {
        if (Settling(now))
        {
            o.Say("headshot event ignored while the feed settles");
            return;
        }
        Signal(Source.HeadshotEvent, true, now, "headshot event", ref o);
    }

    void Damage(string data, long now, ref Output o)
    {
        using var doc = ParseObject(data);
        if (doc == null) return;
        var r = doc.RootElement;
        string attacker = Text(r, "attacker");
        string victim = Text(r, "victim");
        if (!IsLocal(attacker)) return;
        if (victim.Length == 0 || Same(victim, attacker) || IsLocal(victim)) return;
        double? damage = Number(r, "total_damage");
        if (damage.HasValue && damage.Value <= 0) return;
        if (Settling(now)) return;
        string amount = damage.HasValue ? damage.Value.ToString("0.#", CultureInfo.InvariantCulture) : "?";
        if (_lastHit.HasValue && now - _lastHit.Value < HitGapMs)
        {
            o.Say($"hit {victim} {amount} throttled");
            return;
        }
        _lastHit = now;
        o.Play(SoundKind.Hit);
        string bone = Text(r, "hit_locations_bone");
        o.Say($"hit {victim} {amount}{(bone.Length > 0 ? " " + bone : "")} => Hit");
    }

    void KillLog(string value, bool snapshot, long now, ref Output o)
    {
        if (IsEmpty(value)) return;
        string v = value.Trim();
        if (v == _lastKillLog)
        {
            if (!snapshot) o.Say("kill_log repeated, ignored");
            return;
        }
        _lastKillLog = v;
        if (snapshot) return;
        using var doc = ParseObject(v);
        if (doc == null)
        {
            o.Say("kill_log: unreadable");
            return;
        }
        if (Settling(now))
        {
            o.Say("kill_log ignored while the feed settles");
            return;
        }
        bool headshot = Flag(doc.RootElement, "ISHEADSHOT");
        Signal(Source.KillLog, headshot, now, headshot ? "kill_log headshot" : "kill_log kill", ref o);
    }

    void Roster(string value, bool snapshot, long now, ref Output o)
    {
        using var doc = ParseObject(value);
        if (doc == null) return;
        var r = doc.RootElement;
        string player = Text(r, "player");
        bool local = TryProp(r, "is_local", out var flag) ? Truthy(flag) : player.Length > 0 && IsLocal(player);
        if (!local) return;
        if (player.Length > 0 && !Same(player, _rosterName))
        {
            if (_rosterName != null) _rosterKills = null;
            _rosterName = player;
            o.Say($"local player {player} (roster)");
        }
        int? count = Count(r, "kills");
        if (!count.HasValue) return;
        int kills = count.Value;
        if (!_rosterKills.HasValue || snapshot)
        {
            if (_rosterKills != kills) o.Say($"roster kills baseline {kills}{(snapshot ? " (snapshot)" : "")}");
            _rosterKills = kills;
            return;
        }
        int before = _rosterKills.Value;
        if (kills == before) return;
        _rosterKills = kills;
        if (kills < before)
        {
            o.Say($"roster kills {before} -> {kills}, new match, baseline {kills}");
            return;
        }
        int jump = kills - before;
        if (Settling(now))
        {
            o.Say($"roster kills {before} -> {kills} ignored while the feed settles");
            return;
        }
        if (jump > MaxRosterJump)
        {
            o.Say($"roster kills {before} -> {kills}, too big a jump, baseline {kills}");
            return;
        }
        for (int i = 0; i < jump; i++) Signal(Source.Roster, null, now, $"roster kills {before} -> {kills}", ref o);
    }

    void Name(string value, ref Output o)
    {
        string name = Unquote(value);
        if (name.Length == 0 || Same(name, _infoName)) return;
        _infoName = name;
        o.Say($"local player {name} (name)");
    }

    void Mode(string value, ref Output o)
    {
        string label;
        bool noFeed;
        using (var doc = ParseObject(value))
        {
            if (doc != null)
            {
                string playlist = Text(doc.RootElement, "playlist");
                string gameType = Text(doc.RootElement, "game_type");
                string modeName = Text(doc.RootElement, "mode_name");
                label = Join(playlist, gameType, modeName);
                noFeed = NoFeed(playlist) || NoFeed(modeName);
            }
            else
            {
                label = Unquote(value);
                noFeed = NoFeed(label);
            }
        }
        if (label == _mode && noFeed == _noFeed) return;
        _mode = label;
        _noFeed = noFeed;
        if (label.Length == 0)
        {
            o.Say("mode cleared");
            return;
        }
        o.Say(noFeed
            ? $"mode {label}: no kill feed, kills play instantly"
            : $"mode {label}: unflagged kills wait up to {FlagWaitMs} ms for a headshot flag");
    }

    void Signal(Source source, bool? headshot, long now, string what, ref Output o)
    {
        Prune(now);
        KillRecord? rec = null;
        foreach (var r in _records)
        {
            if ((r.Seen & source) == 0 && now - r.At <= MergeWindowMs)
            {
                rec = r;
                break;
            }
        }
        if (rec == null)
        {
            rec = new KillRecord { Id = ++_nextId, At = now };
            _records.Add(rec);
        }
        rec.Seen |= source;
        long age = now - rec.At;
        if (rec.Played)
        {
            o.Say($"kill #{rec.Id}: {what} +{age} ms, already played {rec.Sound}");
            return;
        }
        if (headshot.HasValue)
        {
            Fire(rec, headshot.Value ? SoundKind.Headshot : SoundKind.Kill, now, what, ref o);
            return;
        }
        if (_noFeed)
        {
            Fire(rec, SoundKind.Kill, now, what + ", no kill feed in this mode", ref o);
            return;
        }
        o.Say($"kill #{rec.Id}: {what} +{age} ms, waiting up to {FlagWaitMs} ms for a headshot flag");
    }

    static void Fire(KillRecord rec, SoundKind sound, long now, string why, ref Output o)
    {
        rec.Played = true;
        rec.Sound = sound;
        o.Play(sound);
        o.Say($"kill #{rec.Id}: {why} => {sound} +{now - rec.At} ms");
    }

    void Resolve(long now, ref Output o)
    {
        for (int i = 0; i < _records.Count; i++)
        {
            var r = _records[i];
            long age = now - r.At;
            if (r.Played || age < FlagWaitMs) continue;
            if (age > MergeWindowMs)
            {
                o.Say($"kill #{r.Id}: expired after {age} ms, no sound");
                _records.RemoveAt(i--);
                continue;
            }
            Fire(r, SoundKind.Kill, now, "no headshot flag came", ref o);
        }
        Prune(now);
    }

    void Prune(long now)
    {
        for (int i = _records.Count - 1; i >= 0; i--)
        {
            var r = _records[i];
            if (r.Played && now - r.At > MergeWindowMs) _records.RemoveAt(i);
        }
        while (_records.Count > MaxRecords && _records[0].Played) _records.RemoveAt(0);
    }

    void Flush(in Output o)
    {
        if (o.Plays != null)
        {
            foreach (var kind in o.Plays)
            {
                try
                {
                    _play(kind);
                }
                catch (Exception ex)
                {
                    Emit("play " + kind + " failed: " + ex.Message);
                }
            }
        }
        if (o.Lines == null) return;
        foreach (var line in o.Lines) Emit(line);
    }

    void Emit(string line)
    {
        var handler = Log;
        if (handler == null) return;
        try
        {
            handler(line);
        }
        catch (Exception)
        {
        }
    }

    static bool Is(string? a, string b) => string.Equals((a ?? string.Empty).Trim(), b, StringComparison.OrdinalIgnoreCase);

    static bool IsEmpty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        string v = value.Trim();
        return v == "{}" || v == "\"\"" || v.Equals("null", StringComparison.OrdinalIgnoreCase);
    }

    static bool Same(string? a, string? b)
    {
        if (a == null || b == null) return false;
        string x = a.Trim();
        return x.Length > 0 && string.Equals(x, b.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    static bool NoFeed(string mode)
    {
        string m = mode.Trim();
        foreach (var n in NoFeedModes)
        {
            if (string.Equals(m, n, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static string Join(params string[] parts)
    {
        var kept = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            if (p.Length > 0) kept.Add(p);
        }
        return string.Join("/", kept);
    }

    static string Unquote(string? value)
    {
        string s = (value ?? string.Empty).Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            try
            {
                using var doc = JsonDocument.Parse(s, JsonOptions);
                if (doc.RootElement.ValueKind == JsonValueKind.String) s = (doc.RootElement.GetString() ?? string.Empty).Trim();
            }
            catch (JsonException)
            {
                s = s[1..^1].Trim();
            }
        }
        return s.Equals("null", StringComparison.OrdinalIgnoreCase) ? string.Empty : s;
    }

    static JsonDocument? ParseObject(string? text)
    {
        for (int depth = 0; depth < 2; depth++)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
            var kind = doc.RootElement.ValueKind;
            if (kind == JsonValueKind.Object) return doc;
            text = kind == JsonValueKind.String ? doc.RootElement.GetString() : null;
            doc.Dispose();
        }
        return null;
    }

    static bool TryProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    static string Text(JsonElement obj, string name)
    {
        if (!TryProp(obj, name, out var v)) return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => (v.GetString() ?? string.Empty).Trim(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty
        };
    }

    static bool Flag(JsonElement obj, string name) => TryProp(obj, name, out var v) && Truthy(v);

    static bool Truthy(JsonElement v)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.Number:
                return v.TryGetDouble(out double d) && d != 0;
            case JsonValueKind.String:
                string s = (v.GetString() ?? string.Empty).Trim();
                if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n) && n != 0;
            default:
                return false;
        }
    }

    static double? Number(JsonElement obj, string name)
    {
        if (!TryProp(obj, name, out var v)) return null;
        double d;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out d) && double.IsFinite(d)) return d;
        if (v.ValueKind == JsonValueKind.String
            && double.TryParse((v.GetString() ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)
            && double.IsFinite(d)) return d;
        return null;
    }

    static int? Count(JsonElement obj, string name)
    {
        double? d = Number(obj, name);
        if (!d.HasValue || d.Value < 0 || d.Value > int.MaxValue) return null;
        return (int)Math.Round(d.Value);
    }
}
