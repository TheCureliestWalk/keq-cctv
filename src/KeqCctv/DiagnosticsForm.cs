using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;

namespace KeqCctv;

internal sealed class DiagnosticsForm : Window
{
    private readonly ObservableCollection<ConnectionResult> rows = [];
    private readonly CancellationTokenSource stop = new();

    public DiagnosticsForm(Window owner, Settings settings, string? ffmpeg)
    {
        Owner = owner;
        Title = "Test recorder";
        Width = 1200;
        Height = 490;
        MinWidth = 660;
        MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (System.Windows.Media.Brush)FindResource("Panel");
        Foreground = (System.Windows.Media.Brush)FindResource("Text");
        var panel = new DockPanel { Margin = new Thickness(18) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        header.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        var progress = new TextBlock { Text = "Checking camera connections. Trigger a test event while the check runs.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        header.Children.Add(progress);
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var export = new Button { Content = "Export CSV", IsEnabled = false, Margin = new Thickness(0, 0, 6, 0) };
        export.Click += (_, _) =>
        {
            var dialog = new SaveFileDialog { FileName = "Keq-CCTV-diagnostics.csv", Filter = "CSV report|*.csv",
                AddExtension = true, OverwritePrompt = true };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                var version = typeof(DiagnosticsForm).Assembly.GetName().Version?.ToString(3) ?? "";
                File.WriteAllText(dialog.FileName, RecorderDiagnostics.Csv(rows, version), new UTF8Encoding(true));
                progress.Text = "Diagnostic report saved.";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { progress.Text = "The report could not be saved to the selected file."; }
        };
        var close = new Button { Content = "Close", IsCancel = true };
        close.Click += (_, _) => Close();
        actions.Children.Add(export);
        actions.Children.Add(close);
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);

        var table = new DataGrid
        {
            ItemsSource = rows, AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            Background = (System.Windows.Media.Brush)FindResource("Field"), Foreground = Foreground,
            RowBackground = Background, BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, RowHeight = 45
        };
        var headings = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
        headings.Setters.Add(new Setter(Control.BackgroundProperty, (System.Windows.Media.Brush)FindResource("Surface")));
        headings.Setters.Add(new Setter(Control.ForegroundProperty, Foreground));
        headings.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6)));
        table.ColumnHeaderStyle = headings;

        void Column(string title, string property, double width) => table.Columns.Add(new DataGridTextColumn
        {
            Header = title, Binding = new Binding(property), Width = new DataGridLength(width)
        });
        Column("Camera", nameof(ConnectionResult.Camera), 120);
        Column("Channel", nameof(ConnectionResult.Channel), 62);
        Column("Network", nameof(ConnectionResult.Network), 175);
        Column("Login protection", nameof(ConnectionResult.LoginStatus), 285);
        Column("RTSP access", nameof(ConnectionResult.Access), 185);
        Column("Video", nameof(ConnectionResult.Video), 210);
        Column("First frames (ms)", nameof(ConnectionResult.FirstFrames), 175);
        Column("NVR index", nameof(ConnectionResult.Index), 205);
        Column("NVR replay", nameof(ConnectionResult.Replay), 205);
        Column("ONVIF subscription", nameof(ConnectionResult.Subscription), 200);
        Column("ONVIF delivery", nameof(ConnectionResult.Delivery), 235);
        panel.Children.Add(table);
        Content = panel;

        var started = false;
        Loaded += async (_, _) =>
        {
            if (started) return;
            started = true;
            try
            {
                using var limit = new SemaphoreSlim(2);
                var testRun = new AccessTestRun();
                var active = new Dictionary<Guid, string>();
                void Update() => progress.Text = $"{rows.Count} of {settings.Cameras.Count} checked" +
                    (active.Count > 0 ? $". Testing {string.Join(", ", active.Values)}. Trigger a test event on those channels." : ".");
                await Task.WhenAll(settings.Cameras.Select(async camera =>
                {
                    await limit.WaitAsync(stop.Token);
                    active[camera.Id] = camera.Name;
                    Update();
                    try
                    {
                        var result = await RecorderDiagnostics.Test(camera, settings, ffmpeg, stop.Token, testRun);
                        if (stop.IsCancellationRequested) return;
                        rows.Add(result);
                        export.IsEnabled = true;
                    }
                    finally
                    {
                        active.Remove(camera.Id);
                        if (!stop.IsCancellationRequested) Update();
                        limit.Release();
                    }
                }));
                if (!stop.IsCancellationRequested)
                    progress.Text = $"{rows.Count} channels checked. ONVIF delivery reports the event types observed during each check.";
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { stop.Dispose(); }
        };
        Closed += (_, _) =>
        {
            if (!started) { stop.Dispose(); return; }
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        };
    }
}
