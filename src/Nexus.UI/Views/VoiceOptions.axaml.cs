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
/// The part of an app's settings that picks who speaks: the engine, its voice, the volume, the Phonon download, the
/// Azure key and a test. It edits <see cref="Choice"/>, a copy, which the app saves with the rest of its settings.
/// </summary>
public partial class VoiceOptions : UserControl
{
    private const string DefaultVoice = "Default";

    private VoiceService? _voice;
    private string _sample = "";
    private bool _loading;
    private bool _loadingVoices;
    private bool _testing;

    /// <summary>One line of the engine list.</summary>
    private sealed record EngineItem(VoiceEngine Engine, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>One line of the voice list; no id is the engine's default.</summary>
    private sealed record VoiceItem(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>Creates the control; <see cref="Load"/> fills it.</summary>
    public VoiceOptions() => InitializeComponent();

    /// <summary>What is chosen now. Only the engine, the voices, the Azure key and the volume mean anything in it.</summary>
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
                new EngineItem(VoiceEngine.Azure, "Azure Speech (online, with your own key)"),
            }
            .Where(e => e.Engine is VoiceEngine.System || e.Engine == saved.Engine || voice.IsSupported(e.Engine))
            .ToArray();
        EngineCombo.ItemsSource = engines;
        EngineCombo.SelectedItem = engines.FirstOrDefault(e => e.Engine == saved.Engine) ?? engines[0];
        VolumeSlider.Value = saved.Volume;
        AzureKeyBox.Text = saved.AzureKey;
        AzureRegionBox.Text = saved.AzureRegion;
        _loading = false;
        VolumeSlider.ValueChanged += (_, _) => Choice.Volume = (int)VolumeSlider.Value;
        ShowEngine();
        // The saved key is in use already, so asking Azure for its voices sends nothing new.
        if (Choice.Engine == VoiceEngine.Azure && Choice.AzureAccount() is { } account && voice.Azure?.VoicesFor(account).Count == 0)
            LoadVoicesAsync(account).Forget("Voice: list Azure voices");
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
            VoiceEngine.Azure => "Microsoft's online voices, with a key from your own Azure account. The text of each callout is sent to Microsoft, "
                + "and nothing else from the game. The free tier covers 500,000 characters a month. The key is kept in the settings file on this PC."
                + (Choice.AzureAccount() is null ? " " + FallbackNote("until you enter a key and its region") : ""),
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

        var account = Choice.Engine == VoiceEngine.Azure ? Choice.AzureAccount() : null;
        AzurePanel.IsVisible = Choice.Engine == VoiceEngine.Azure;
        LoadVoicesButton.IsEnabled = account is not null && !_loadingVoices;

        var voices = VoiceItems(account);
        _loading = true;
        VoiceCombo.ItemsSource = voices;
        VoiceCombo.SelectedItem = voices.FirstOrDefault(v => v.Id == Choice.VoiceFor(Choice.Engine)) ?? voices[0];
        _loading = false;
        VoiceCombo.IsEnabled = voices.Length > 1;
        TestButton.IsEnabled = !_testing && _voice.IsSupported(Choice.Engine) && Choice.Engine switch
        {
            VoiceEngine.Phonon => installed,
            VoiceEngine.Azure => account is not null,
            _ => true,
        };
    }

    // The default first. Azure's list is online, so until it has been loaded the saved voice stands in for it.
    private VoiceItem[] VoiceItems(AzureAccount? account)
    {
        var fallback = new VoiceItem(null, DefaultVoice);
        if (Choice.Engine != VoiceEngine.Azure)
            return [fallback, .. _voice!.VoicesFor(Choice.Engine).Select(v => new VoiceItem(v, v))];

        var known = _voice!.Azure?.VoicesFor(account) ?? [];
        if (known.Count == 0 && Choice.AzureVoice is { } saved) known = [saved];
        return [fallback, .. known.Select(v => new VoiceItem(v, AzureSpeech.DisplayName(v)))];
    }

    private string FallbackNote(string when)
        => _voice?.IsSupported(VoiceEngine.System) == true ? $"Callouts use the Windows voice {when}." : $"There are no callouts {when}.";

    private void OnVoiceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || VoiceCombo.SelectedItem is not VoiceItem item) return;
        Choice.SetVoiceFor(Choice.Engine, item.Id);
    }

    private void OnAzureChanged(object? sender, TextChangedEventArgs e)
    {
        // Raised a moment after Load has filled the boxes, too: then nothing has changed.
        var (key, region) = (Entered(AzureKeyBox), Entered(AzureRegionBox));
        if ((key, region) == (Choice.AzureKey, Choice.AzureRegion)) return;
        Choice.AzureKey = key;
        Choice.AzureRegion = region;
        ShowStatus(null);
        ShowEngine();
    }

    private static string? Entered(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();

    private void OnRevealAzureKeyChanged(object? sender, RoutedEventArgs e) => AzureKeyBox.RevealPassword = RevealAzureKey.IsChecked == true;

    private void OnOpenAzurePortal(object? sender, RoutedEventArgs e) => SystemShell.Open(AzureSpeech.CreateResourcePage, "the Azure portal");

    private void OnLoadVoices(object? sender, RoutedEventArgs e)
    {
        if (Choice.AzureAccount() is { } account) LoadVoicesAsync(account).Forget("Voice: list Azure voices");
    }

    private async Task LoadVoicesAsync(AzureAccount account)
    {
        if (_voice?.Azure is not { } azure || _loadingVoices) return;
        _loadingVoices = true;
        ShowStatus(null);
        ShowEngine();
        string? problem = null;
        try
        {
            await azure.LoadVoicesAsync(account);
        }
        catch (Exception ex)
        {
            Failures.Report("Voice: list Azure voices", ex);
            problem = ex is OperationCanceledException ? "Azure Speech took too long to answer." : ex.Message;
        }
        _loadingVoices = false;
        if (Choice.Engine == VoiceEngine.Azure && Choice.AzureAccount() == account) ShowStatus(problem);
        ShowEngine();
    }

    private void OnTest(object? sender, RoutedEventArgs e) => TestAsync().Forget("Voice: test");

    private async Task TestAsync()
    {
        if (_voice is null) return;
        ShowStatus(null);
        _testing = true;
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
        _testing = false;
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
