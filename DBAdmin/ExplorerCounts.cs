using System.Data.Common;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Documents;

namespace DBAdmin;

public partial class MainWindow
{
    private static void SetExplorerCount(TextBlock label, long count, string unit)
    {
        if (label.Inlines.LastInline is Run { Tag: "ExplorerCount" } oldCount)
            label.Inlines.Remove(oldCount);
        var name = label.Text;
        var number = count.ToString("N0", CultureInfo.GetCultureInfo("en-US"));
        var suffix = new Run($" ({number})") { Tag = "ExplorerCount" };
        suffix.SetResourceReference(TextBlock.ForegroundProperty, "WpfUi.TextMuted");
        label.Inlines.Add(suffix);
        label.ToolTip = $"{name} · {number} {unit}";
    }

    private async Task LoadRowCountsAsync(ExplorerConnection owner, string catalog,
        IReadOnlyList<(DatabaseObject Table, TextBlock Label)> labels)
    {
        var cancellation = owner.TableCounts.Token;
        if (string.IsNullOrEmpty(owner.Profile.ProtectedCredentials))
            return;

        try
        {
            await owner.TableCountGate.WaitAsync(cancellation);
            try
            {
                await Task.Run(async () =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    var credentials = ConnectionProfiles.Read(owner.Profile);
                    await using var reader = await OpenDatabaseAsync(owner.Profile, credentials, owner.Tunnel?.Port);
                    if (reader.ShowDatabaseRoot && reader.Database != catalog)
                        await reader.SwitchCatalogAsync(catalog);

                    foreach (var (table, label) in labels)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        long count;
                        try { count = await reader.CountTableRowsAsync(table, cancellation); }
                        catch (DbException) when (!cancellation.IsCancellationRequested) { continue; }
                        await Dispatcher.InvokeAsync(() => SetExplorerCount(label, count, "rows"),
                            System.Windows.Threading.DispatcherPriority.Background, cancellation);
                    }
                }, cancellation);
            }
            finally { owner.TableCountGate.Release(); }
        }
        catch (Exception error) when (error is OperationCanceledException or DbException or InvalidOperationException
            or FormatException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            // A count is optional when a table, connection, or the explorer is no longer available.
        }
    }
}
