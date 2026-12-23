using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LocalAiServer.Models;
using LocalAiServer.Services;

namespace LocalAiServer;

/// <summary>
/// Popup model browser for the selected local AI engine (Basalt or llama.cpp):
/// lists the models for that engine that fit this PC's RAM/VRAM (plus
/// already-installed models with an "Installed" badge), opens focused on the
/// recommended model, and downloads the selected model into the Models folder.
/// Selecting an installed model turns Download into Delete (with confirmation).
/// While downloading, the button becomes Stop and cancels the operation;
/// unfinished files are removed.
/// </summary>
public partial class ModelDownloadWindow : Window
{
    private sealed class ModelRow
    {
        public required DownloadableModel Model { get; init; }
        public required bool IsRecommended { get; init; }
        public required bool IsInstalled { get; init; }
        public required bool IsInstalledOnly { get; init; }

        public string Title => $"{Model.Name}  ({Model.SizeText})";
        public string Detail => IsInstalledOnly
            ? Model.Description
            : $"{Model.Description} · {Model.Quant}";
        public Visibility RecommendedVisibility => IsRecommended ? Visibility.Visible : Visibility.Collapsed;
        public Visibility InstalledVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        public override string ToString() => Title;
    }

    private readonly EngineKind _engine;
    private readonly string _engineName;
    private readonly string _modelsFolder;
    private readonly double _ramGb;
    private readonly double _vramGb;
    private readonly ModelDownloadService _service;
    private CancellationTokenSource? _cts;
    private bool _downloading;

    /// <summary>Model downloaded in this dialog session, or null when nothing was downloaded.</summary>
    public DownloadableModel? DownloadedModel { get; private set; }

    /// <summary>Saved file path(s) for the downloaded model.</summary>
    public IReadOnlyList<string> DownloadedPaths { get; private set; } = Array.Empty<string>();

    public ModelDownloadWindow(
        EngineKind engine,
        string engineName,
        string modelsFolder,
        double ramGb,
        double vramGb,
        ModelDownloadService? service = null)
    {
        InitializeComponent();

        _engine = engine;
        _engineName = engineName;
        _modelsFolder = modelsFolder;
        _ramGb = ramGb;
        _vramGb = vramGb;
        _service = service ?? new ModelDownloadService();

        Title = $"Download models — {engineName}";
        HeaderTitleText.Text = $"Download models — {engineName}";

        LoadRows(selectId: null);

        WindowSettings.ApplyAlwaysOnTop(this);
        SourceInitialized += (_, _) => WindowTheme.ApplyTitleBar(this);
        Closed += (_, _) => _cts?.Cancel();
        Loaded += (_, _) => FocusSelectedRow();
    }

    /// <summary>Rebuilds the list from the catalog/compatible filter and installed files.</summary>
    private void LoadRows(string? selectId)
    {
        var items = ModelCatalog.BuildDownloadList(
            _engine, _ramGb, _vramGb, _modelsFolder);

        var rows = items
            .Select(item => new ModelRow
            {
                Model = item.Model,
                IsRecommended = item.IsRecommended,
                IsInstalled = item.IsInstalled,
                IsInstalledOnly = item.IsInstalledOnly
            })
            .ToList();

        // Keep the selection stable across reloads; otherwise open focused on the
        // recommended model for this PC.
        var selected = rows.FirstOrDefault(r => r.Model.Id == selectId)
                       ?? rows.FirstOrDefault(r => r.IsRecommended)
                       ?? rows.FirstOrDefault();

        ModelList.ItemsSource = rows;
        ModelList.SelectedItem = selected;
        if (selected is not null) ModelList.ScrollIntoView(selected);

        var recommendation = ModelCatalog.Recommend(_engine, _ramGb, _vramGb);
        if (rows.Count == 0)
        {
            StatusText.Text = $"No downloadable models are listed for {_engineName}.";
        }
        else if (recommendation is null)
        {
            StatusText.Text = "Pick a model, then press Download.";
        }
        else if (selected is { IsInstalled: true })
        {
            // Recommended and installed are independent: an installed model keeps
            // both badges side by side, and the status says it needs no download.
            StatusText.Text = selected.IsRecommended
                ? $"{selected.Model.Name} is already installed and recommended for this PC."
                : $"{selected.Model.Name} is already installed.";
        }
        else if (recommendation.FitsComfortably)
        {
            StatusText.Text = $"Recommended for this PC: {recommendation.Model.Name} ({recommendation.Model.SizeText}).";
        }
        else
        {
            StatusText.Text = $"No listed model fits this PC comfortably; showing the smallest: {recommendation.Model.Name} ({recommendation.Model.SizeText}).";
        }

        UpdateDownloadButton();
    }

    private void UpdateDownloadButton()
    {
        if (DownloadButton is null) return;
        if (_downloading)
        {
            DownloadButton.Content = "Stop";
            DownloadButton.ToolTip = "Stop the download and remove the unfinished file.";
            DownloadButton.IsEnabled = true;
            if (TryFindResource("BaseButton") is Style stopStyle) DownloadButton.Style = stopStyle;
            return;
        }

        var row = ModelList.SelectedItem as ModelRow;
        if (row is { IsInstalled: true })
        {
            DownloadButton.Content = "Delete";
            DownloadButton.ToolTip = "Delete this downloaded model from the Models folder.";
            DownloadButton.IsEnabled = true;
            if (TryFindResource("BaseButton") is Style baseStyle) DownloadButton.Style = baseStyle;
        }
        else
        {
            DownloadButton.Content = "Download";
            DownloadButton.ToolTip = "Download the selected model into the Models folder.";
            DownloadButton.IsEnabled = row is not null;
            if (TryFindResource("AccentButton") is Style accentStyle) DownloadButton.Style = accentStyle;
        }
    }

    private void FocusSelectedRow()
    {
        ModelList.Focus();
        if (ModelList.SelectedItem is { } selected &&
            ModelList.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem container)
        {
            container.Focus();
            container.BringIntoView();
        }
    }

    private void ModelList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_downloading) return;
        UpdateDownloadButton();

        if (ModelList.SelectedItem is not ModelRow row) return;
        if (row.IsInstalled)
        {
            StatusText.Text = row.IsInstalledOnly
                ? $"{row.Model.Name} is already in the Models folder."
                : $"{row.Model.Name} is already installed.";
            return;
        }

        StatusText.Text = $"{row.Model.Name} ({row.Model.SizeText}) — saved to {_modelsFolder}.";
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            StatusText.Text = "Stopping…";
            _cts?.Cancel();
            return;
        }

        if (ModelList.SelectedItem is not ModelRow row)
        {
            StatusText.Text = "Select a model to download.";
            return;
        }
        if (row.IsInstalled)
        {
            DeleteSelectedModel(row);
            return;
        }

        _downloading = true;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        DownloadProgressBar.Visibility = Visibility.Visible;
        DownloadProgressBar.Value = 0;
        StatusText.Text = $"Preparing {row.Model.Name}…";

        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            if (!_downloading) return;
            StatusText.Text = p.Message;
            if (!p.IsIndeterminate) DownloadProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
        });

        try
        {
            var paths = await _service.DownloadAsync(
                row.Model, _modelsFolder, progress, _cts.Token);
            DownloadedModel = row.Model;
            DownloadedPaths = paths;
            DownloadProgressBar.Value = 100;
            _downloading = false;
            SetBusy(false);
            LoadRows(selectId: row.Model.Id);
            StatusText.Text = $"Downloaded {row.Model.Name} ({row.Model.SizeText}) to {_modelsFolder}.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Download stopped. The unfinished file was removed.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Download failed: " + ex.Message;
        }
        finally
        {
            _downloading = false;
            _cts?.Dispose();
            _cts = null;
            SetBusy(false);
            DownloadProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Deletes the selected downloaded model after a confirmation prompt, then
    /// refreshes the list so the row returns to Download.
    /// </summary>
    private void DeleteSelectedModel(ModelRow row)
    {
        var answer = ConfirmDialog.Ask(
            this,
            "Delete model",
            $"Delete the downloaded model \"{row.Model.Name}\" from the Models folder?\n\n" +
            "This permanently removes its model file(s) from disk.",
            approveText: "Delete",
            denyText: "Cancel");
        if (answer != ConfirmResult.Approve) return;

        var deleted = _service.DeleteModelFiles(row.Model, _modelsFolder, out var error);
        if (deleted == 0)
        {
            StatusText.Text = "Delete failed: " + (error ?? "No matching model files were found.");
            return;
        }

        if (DownloadedModel is not null &&
            string.Equals(DownloadedModel.Id, row.Model.Id, StringComparison.OrdinalIgnoreCase))
        {
            DownloadedModel = null;
            DownloadedPaths = Array.Empty<string>();
        }

        LoadRows(selectId: null);
        StatusText.Text = $"Deleted {row.Model.Name} ({deleted} file(s)).";
    }

    private void SetBusy(bool busy)
    {
        // Keep the dark list appearance while downloads run: blocking input with
        // IsHitTestVisible/Focusable avoids WPF's bright disabled ListBox background.
        ModelList.IsHitTestVisible = !busy;
        ModelList.Focusable = !busy;
        if (busy)
        {
            DownloadButton.Content = "Stop";
            DownloadButton.ToolTip = "Stop the download and remove the unfinished file.";
            DownloadButton.IsEnabled = true;
            if (TryFindResource("BaseButton") is Style stopStyle) DownloadButton.Style = stopStyle;
        }
        else
        {
            UpdateDownloadButton();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) _cts?.Cancel();
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (_downloading)
        {
            StatusText.Text = "Stopping…";
            _cts?.Cancel();
            return;
        }

        Close();
    }
}
