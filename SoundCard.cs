using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IOPath = System.IO.Path;
using ShapePath = System.Windows.Shapes.Path;

namespace Lelve;

public sealed class SoundSlot
{
    public SoundSlot(string key, string title)
    {
        Key = key;
        Title = title;
    }

    public string Key { get; }
    public string Title { get; }
    public string? File { get; set; }
    public double Loudness { get; set; } = 80;
}

public static class SoundSettings
{
    static readonly string FilePath = IOPath.Combine(AppContext.BaseDirectory, "Lelve.ini");

    public static void Load(IEnumerable<SoundSlot> slots)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!System.IO.File.Exists(FilePath)) return;
            foreach (var line in System.IO.File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq > 0 && !line.StartsWith('#')) values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        foreach (var s in slots)
        {
            if (values.TryGetValue(s.Key, out var file) && file.Length > 0) s.File = file;
            if (values.TryGetValue(s.Key + "_loudness", out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                s.Loudness = Math.Clamp(Math.Round(d), 0, 100);
        }
    }

    public static void Save(IEnumerable<SoundSlot> slots)
    {
        var lines = new List<string>();
        foreach (var s in slots)
        {
            lines.Add($"{s.Key}={s.File}");
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{s.Key}_loudness={s.Loudness:0}"));
        }
        try { System.IO.File.WriteAllLines(FilePath, lines); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public sealed class SoundCard : Border
{
    const string Filter = "Audio files (wav, mp3, m4a, wma, flac)|*.wav;*.mp3;*.m4a;*.aac;*.wma;*.flac|All files|*.*";

    readonly SoundSlot _slot;
    readonly Action _save;
    readonly Border _field;
    readonly SolidColorBrush _fieldBg = new(UI.C(0xFF1D1D20));
    readonly TextBlock _name;
    readonly Border _play;
    readonly ShapePath _playIcon;
    readonly ChipButton _change, _remove;
    MediaPlayer? _player;
    string? _opened;
    bool _playing, _failed;

    public SoundCard(SoundSlot slot, Action save)
    {
        _slot = slot;
        _save = save;
        CornerRadius = new CornerRadius(10);
        Background = UI.Card;
        BorderBrush = UI.CardBorder;
        BorderThickness = new Thickness(1);
        Padding = new Thickness(14, 6, 14, 8);

        var stack = new StackPanel();

        var top = new Grid { Height = 30 };
        top.Children.Add(UI.Txt(slot.Title, 13.5, UI.Title, UI.Text));
        var chips = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        _change = new ChipButton("Change", Choose);
        _remove = new ChipButton("Remove", Remove) { Margin = new Thickness(5, 0, 0, 0) };
        chips.Children.Add(_change);
        chips.Children.Add(_remove);
        top.Children.Add(chips);
        stack.Children.Add(top);

        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _name = UI.Txt("", 13, UI.Label, UI.Text);
        _name.Margin = new Thickness(0, 0, 6, 0);
        g.Children.Add(_name);

        var (playBox, playIcon) = Icons.Make(Icons.Play, 11, UI.Text);
        _playIcon = playIcon;
        var playBg = new SolidColorBrush(Colors.Transparent);
        _play = new Border { Width = 26, Height = 24, CornerRadius = new CornerRadius(6), Background = playBg, Child = playBox, Cursor = Cursors.Hand };
        UI.Hover(_play, h => Anim.Color(playBg, UI.C(h ? 0x18FFFFFFu : 0x00FFFFFFu), 120));
        UI.OnClick(_play, () => { if (_playing) Stop(); else Play(); });
        Grid.SetColumn(_play, 1);
        g.Children.Add(_play);

        _field = new Border
        {
            Height = 32,
            CornerRadius = new CornerRadius(7),
            Background = _fieldBg,
            Padding = new Thickness(12, 0, 4, 0),
            Cursor = Cursors.Hand,
            Child = g,
        };
        UI.Hover(_field, h => Anim.Color(_fieldBg, UI.C(h ? 0xFF242428u : 0xFF1D1D20u), 140));
        UI.OnClick(_field, Choose);
        stack.Children.Add(_field);

        var loud = new LoudnessSlider(slot.Loudness) { Margin = new Thickness(0, 8, 0, 0) };
        loud.Changed += v =>
        {
            _slot.Loudness = v;
            if (_player != null) _player.Volume = v / 100;
        };
        loud.Pressed += () => { if (_playing) Pause(); };
        loud.Committed += _save;
        stack.Children.Add(loud);

        Child = stack;
        Refresh();
    }

    bool HasFile => !string.IsNullOrEmpty(_slot.File);
    bool FileExists => HasFile && System.IO.File.Exists(_slot.File);

    void Refresh()
    {
        bool exists = FileExists;
        if (!HasFile)
        {
            _name.Text = "Click to pick a sound";
        }
        else
        {
            string name = IOPath.GetFileName(_slot.File)!;
            _name.Text = !exists ? name + " (not found)" : _failed ? name + " (can't play)" : name;
        }
        bool ok = exists && !_failed;
        _name.Foreground = ok ? UI.Text : UI.TextDim;
        _play.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        _change.Visibility = _remove.Visibility = HasFile ? Visibility.Visible : Visibility.Collapsed;
    }

    void Choose()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Choose the {_slot.Title.ToLowerInvariant()} sound",
            Filter = Filter,
            CheckFileExists = true,
        };
        var folder = HasFile ? IOPath.GetDirectoryName(_slot.File) : null;
        if (folder != null && Directory.Exists(folder)) dialog.InitialDirectory = folder;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        Stop();
        _slot.File = dialog.FileName;
        _failed = false;
        Refresh();
        _save();
        Play();
    }

    void Remove()
    {
        Stop();
        _slot.File = null;
        _failed = false;
        Refresh();
        _save();
    }

    void Play()
    {
        if (!FileExists || _failed) return;
        if (_player == null)
        {
            _player = new MediaPlayer();
            _player.MediaEnded += (_, _) => Stop();
            _player.MediaFailed += (_, _) =>
            {
                _failed = true;
                _opened = null;
                SetPlaying(false);
                Refresh();
            };
        }
        if (_opened != _slot.File)
        {
            _player.Open(new Uri(_slot.File!));
            _opened = _slot.File;
        }
        _player.Volume = _slot.Loudness / 100;
        _player.Play();
        SetPlaying(true);
    }

    void Pause()
    {
        _player?.Pause();
        SetPlaying(false);
    }

    void Stop()
    {
        _player?.Close();
        _opened = null;
        SetPlaying(false);
    }

    void SetPlaying(bool playing)
    {
        _playing = playing;
        _playIcon.Data = playing ? Icons.Stop : Icons.Play;
    }
}
