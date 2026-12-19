using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Meitou.Launcher;

/// <summary>
/// A draft of the two GitHub routes. Cancelling discards the choices and all pending checks.
/// </summary>
public sealed partial class NetworkOverlay : UserControl
{
    #region Preferences

    /// <summary>
    /// Whether the controls have received their initial selections.
    /// </summary>
    bool _ready;

    /// <summary>
    /// Returns the new preferences, or null for Cancel and Escape.
    /// </summary>
    internal event Action<GitHubProxy.Settings?>? Closed;

    /// <summary>
    /// The designer's empty panel.
    /// </summary>
    public NetworkOverlay() => InitializeComponent();

    /// <summary>
    /// Restores the last selection and both manual choices without applying or checking any intermediate state.
    /// </summary>
    internal NetworkOverlay(NetworkCheck check, Func<ReleaseAsset?> latest) : this()
    {
        _check = check;
        _latest = latest;
        var current = GitHubProxy.Current;
        Fill(InfoRouteBox, GitHubProxy.Options, current.Info);
        Fill(DownloadRouteBox, GitHubProxy.DownloadOptions, current.Download);

        if (current.Mode == GitHubProxy.Automatic) SmartMode.IsChecked = true;
        else if (current.Mode == GitHubProxy.Custom) CustomMode.IsChecked = true;
        else DirectMode.IsChecked = true;
    }

    /// <summary>
    /// Localises after attaching the overlay, then checks the selected pair.
    /// </summary>
    internal void Open()
    {
        LauncherText.TranslateTree(this, new Dictionary<Control, string>());
        _ready = true;
        if (SmartMode.IsChecked == true) SmartMode.Focus();
        else if (CustomMode.IsChecked == true) CustomMode.Focus();
        else DirectMode.Focus();

        ShowRoutes();
    }

    /// <summary>
    /// Shows translated direct access and literal host names. The selected value is the route, never its text.
    /// </summary>
    static void Fill(ComboBox box, IReadOnlyList<GitHubProxy.Mirror> routes, GitHubProxy.Mirror chosen)
    {
        var labels = new FuncDataTemplate<GitHubProxy.Mirror>((route, _) =>
            new TextBlock { Text = route.Label, TextWrapping = TextWrapping.Wrap });
        box.ItemTemplate = labels;
        box.SelectionBoxItemTemplate = labels;
        box.ItemsSource = routes;
        box.SelectedItem = chosen;
    }

    /// <summary>
    /// The mode and both retained manual choices, even when their controls are hidden.
    /// </summary>
    GitHubProxy.Settings Draft()
    {
        string mode = GitHubProxy.Direct.Id;
        if (SmartMode.IsChecked == true) mode = GitHubProxy.Automatic;
        else if (CustomMode.IsChecked == true) mode = GitHubProxy.Custom;

        return new(mode, (GitHubProxy.Mirror)InfoRouteBox.SelectedItem!, (GitHubProxy.Mirror)DownloadRouteBox.SelectedItem!);
    }

    /// <summary>
    /// Only the newly checked radio button starts a check.
    /// </summary>
    void Mode_Changed(object? sender, RoutedEventArgs e)
    {
        if (_ready && sender is RadioButton { IsChecked: true }) ShowRoutes();
    }

    /// <summary>
    /// Rechecks the pair after a manual change.
    /// </summary>
    void Route_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_ready && CustomMode.IsChecked == true) ShowRoutes();
    }

    /// <summary>
    /// Shows the same two rows in every mode. Only manual mode replaces the route labels with combo boxes.
    /// </summary>
    void ShowRoutes()
    {
        bool custom = CustomMode.IsChecked == true;
        InfoRouteBox.IsVisible = DownloadRouteBox.IsVisible = custom;
        InfoRouteText.IsVisible = DownloadRouteText.IsVisible = !custom;
        RoutesHeading.Text = custom ? LauncherText.Translate("Choose routes") : LauncherText.Translate("Current routes");
        var (info, download) = GitHubProxy.Routes(Draft());
        InfoRouteText.Text = info.Label;
        DownloadRouteText.Text = download.Label;

        _ = CheckAsync(info, download);
    }

    /// <summary>
    /// Commits the draft through the owner of the launcher configuration.
    /// </summary>
    void Save_Click(object? sender, RoutedEventArgs e) => Finish(Draft());

    /// <summary>
    /// Leaves the current preferences unchanged.
    /// </summary>
    void Cancel_Click(object? sender, RoutedEventArgs e) => Finish(null);

    /// <summary>
    /// Escape dismisses a combo box first, then the overlay.
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || InfoRouteBox.IsDropDownOpen || DownloadRouteBox.IsDropDownOpen) return;

        e.Handled = true;
        Finish(null);
    }

    /// <summary>
    /// Stops requests before the owner removes the panel.
    /// </summary>
    void Finish(GitHubProxy.Settings? settings)
    {
        _ready = false;
        StopCheck();
        Closed?.Invoke(settings);
    }

    #endregion

    #region Live checks

    /// <summary>
    /// Network reads shared with the launcher.
    /// </summary>
    readonly NetworkCheck? _check;

    /// <summary>
    /// The newest known game ZIP, which may become available while the overlay is open.
    /// </summary>
    readonly Func<ReleaseAsset?>? _latest;

    /// <summary>
    /// The only check allowed to update the status text.
    /// </summary>
    CancellationTokenSource? _pending;

    /// <summary>
    /// Cancels both tasks on close or before the next check.
    /// </summary>
    internal void StopCheck() => _pending?.Cancel();

    /// <summary>
    /// Checks again, including any new automatic choices made by a background refresh.
    /// </summary>
    void Check_Click(object? sender, RoutedEventArgs e) => ShowRoutes();

    /// <summary>
    /// Debounces rapid changes and cancels outstanding reads when a different route is chosen.
    /// </summary>
    async Task CheckAsync(GitHubProxy.Mirror info, GitHubProxy.Mirror download)
    {
        StopCheck();
        using var request = new CancellationTokenSource();
        _pending = request;
        CheckButton.IsEnabled = false;
        CheckSummary.Text = "";
        ShowPending(InfoStatus);
        ShowPending(DownloadStatus);
        try
        {
            await Task.Delay(350, request.Token);
            await CheckBothAsync(info, download, request.Token);
            if (!request.IsCancellationRequested) CheckSummary.Text = DateTime.Now.ToString("T");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // The dialog closed or another check superseded this one.
        }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                CheckButton.IsEnabled = true;
            }
        }
    }

    /// <summary>
    /// Runs the checks independently when there is a known package, otherwise lets the version query supply one.
    /// </summary>
    async Task CheckBothAsync(GitHubProxy.Mirror info, GitHubProxy.Mirror download, CancellationToken ct)
    {
        var listing = ShowResultAsync(InfoStatus, _check!.InfoAsync(info, ct), ct);
        var asset = _latest!() ?? (await listing).Package;
        ct.ThrowIfCancellationRequested();
        var package = ShowResultAsync(DownloadStatus, _check.DownloadAsync(download, asset, ct), ct);

        await Task.WhenAll(listing, package);
    }

    /// <summary>
    /// A neutral colour until this route has responded.
    /// </summary>
    static void ShowPending(TextBlock label)
    {
        label.Text = LauncherText.Translate("Checking...");
        label.Foreground = Brush.Parse("#afa68b");
    }

    /// <summary>
    /// Presents the result as soon as it arrives without waiting for the other row.
    /// </summary>
    static async Task<NetworkCheck.Result> ShowResultAsync(TextBlock label, Task<NetworkCheck.Result> task, CancellationToken ct)
    {
        var result = await task;
        ct.ThrowIfCancellationRequested();
        label.Text = result.Message;
        label.Foreground = Brush.Parse(result.Available ? "#a3c597" : "#ee9a80");

        return result;
    }

    #endregion
}
