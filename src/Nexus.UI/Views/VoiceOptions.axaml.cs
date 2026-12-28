using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Nexus.Core.Settings;
using Nexus.Core.Telemetry;
using Nexus.Core.Voice;
using Nexus.UI.Shell;

namespace Nexus.UI.Views;

/// <summary>
/// The part of an app's settings that picks who speaks: the engine, its voice, the volume, the Phonon download and a
/// test. It edits <see cref="Choice"/>, a copy, which the app saves with the rest of its settings.
/// </summary>
public partial class VoiceOptions : UserControl
{
    private const string DefaultVoice = "Default";

    private VoiceService? _voice;
    private string _sample = "";
    private bool _loading;

    /// <summary>One line of the engine list.</summary>
    private sealed record EngineItem(VoiceEngine Engine, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>Creates the control; <see cref="Load"/> fills it.</summary>
    public VoiceOptions() => InitializeComponent();

    /// <summary>What is chosen now. Only the engine, the voices and the volume mean anything in it.</summary>
    public VoiceSettings Choice { get; } = new();

    /// <summary>Show the saved choices.</summary>
    /// <param name="voice">The app's voice.</param>
    /// <param name="saved">What is saved.</param>
    /// <param name="sample">What "Test voice" says.</param>
    public void Load(VoiceService voice, VoiceSettings saved, string sample)
    {
        ArgumentNullException.ThrowIfNull(voice);
        ArgumentNullException.ThrowIfNull(saved);
        _voice = voice;
        _sample = sample;
        Choice.CopyVoiceFrom(saved);

        _loading = true;
        var engines = new[]
            {
                new EngineItem(VoiceEngine.System, OperatingSystem.IsWindows() ? "Windows voices" : "None on this system"),
                new EngineItem(VoiceEngine.Phonon, "Phonon (offline, runs on this PC)"),
            }
            .Where(e => e.Engine is VoiceEngine.System || e.Engine == saved.Engine || voice.IsSupported(e.Engine))
            .ToArray();
        EngineCombo.ItemsSource = engines;
        EngineCombo.SelectedItem = engines.FirstOrDefault(e => e.Engine == saved.Engine) ?? engines[0];
        VolumeSlider.Value = saved.Volume;
        _loading = false;
        VolumeSlider.ValueChanged += (_, _) => Choice.Volume = (int)VolumeSlider.Value;
        ShowEngine();
    }

    private void OnEngineChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || EngineCombo.SelectedItem is not EngineItem item) return;
        Choice.Engine = item.Engine;
        ShowStatus(null);
        ShowEngine();
    }

    private void ShowEngine()
    {
        if (_voice is null) return;
        var pack = _voice.Phonon;
        var installed = pack is { IsInstalled: true };
        var downloading = pack is { IsDownloading: true };
        EngineHint.Text = Choice.Engine switch
        {
            VoiceEngine.Phonon when pack is { IsSupported: false } => "Phonon does not run on this PC: it needs a processor with AVX2.",
            VoiceEngine.Phonon => "Natural English voices from Gradium that run on this PC. Nothing you hear is sent anywhere."
                + (installed ? "" : " They need one download from GitHub and Hugging Face. " + FallbackNote("until then")),
            _ when _voice.IsSupported(VoiceEngine.System) => "The voices installed in Windows. They work offline.",
            _ => "There is no built-in voice on this system. Pick another engine to hear callouts.",
        };

        PhononPanel.IsVisible = Choice.Engine == VoiceEngine.Phonon && pack is { IsSupported: true };
        DownloadButton.IsVisible = !installed && !downloading;
        DownloadButton.Content = $"Download the voices ({(pack?.DownloadBytes ?? 0) / 1_000_000} MB)";
        RemoveButton.IsVisible = installed;
        CancelButton.IsVisible = DownloadProgress.IsVisible = downloading;
        DownloadProgress.Value = pack?.DownloadProgress ?? 0;
        if (Choice.Engine == VoiceEngine.Phonon && pack?.DownloadError is { } error) ShowStatus($"The download failed: {error}");

        var voices = _voice.VoicesFor(Choice.Engine);
        _loading = true;
        VoiceCombo.ItemsSource = voices.Prepend(DefaultVoice).ToArray();
        VoiceCombo.SelectedItem = voices.FirstOrDefault(v => v == Choice.VoiceFor(Choice.Engine)) ?? DefaultVoice;
        _loading = false;
        VoiceCombo.IsEnabled = voices.Count > 0;
        TestButton.IsEnabled = _voice.IsSupported(Choice.Engine) && (Choice.Engine != VoiceEngine.Phonon || installed);
    }

    private string FallbackNote(string when)
        => _voice?.IsSupported(VoiceEngine.System) == true ? $"Callouts use the Windows voice {when}." : $"There are no callouts {when}.";

    private void OnVoiceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || VoiceCombo.SelectedItem is not string name) return;
        Choice.SetVoiceFor(Choice.Engine, name == DefaultVoice ? null : name);
    }

    private void OnTest(object? sender, RoutedEventArgs e) => TestAsync().Forget("Voice: test");

    private async Task TestAsync()
    {
        if (_voice is null) return;
        ShowStatus(null);
        TestButton.IsEnabled = false;
        try
        {
            await _voice.TestAsync(_sample, Choice);
        }
        catch (Exception ex)
        {
            Failures.Report("Voice: test", ex);
            ShowStatus($"That didn't work: {ex.Message}");
        }
        ShowEngine();
    }

    private void OnDownload(object? sender, RoutedEventArgs e)
    {
        ShowStatus(null);
        _voice?.Phonon?.StartDownload();
    }

    private void OnCancelDownload(object? sender, RoutedEventArgs e) => _voice?.Phonon?.CancelDownload();

    // The download outlives this window, so its state is read from the pack, also by the next window.
    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_voice?.Phonon is not { } pack) return;
        pack.DownloadChanged += OnDownloadChanged;
        ShowEngine();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_voice?.Phonon is { } pack) pack.DownloadChanged -= OnDownloadChanged;
    }

    private void OnDownloadChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_voice?.Phonon is not { } pack) return;
        if (pack.IsDownloading && CancelButton.IsVisible) DownloadProgress.Value = pack.DownloadProgress; // only the bar moved
        else ShowEngine();
    });

    private void OnRemove(object? sender, RoutedEventArgs e)
    {
        try
        {
            _voice?.Phonon?.Remove();
        }
        catch (Exception ex)
        {
            Failures.Report("Voice: delete download", ex);
            ShowStatus($"The voices could not be deleted: {ex.Message}");
        }
        ShowEngine();
    }

    private void ShowStatus(string? text)
    {
        StatusLine.Text = text;
        StatusLine.IsVisible = text is not null;
    }
}
