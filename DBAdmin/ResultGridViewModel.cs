using System.Globalization;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DBAdmin;

internal partial class ResultGridViewModel : ObservableObject
{
    private ResultSet? result;
    private string?[][] filtered = [];
    private const int PageSize = 50;
    private int sortColumn = -1;
    private bool descending;

    public void ToggleSort(int column)
    {
        descending = sortColumn == column && !descending;
        sortColumn = column;
        Apply();
    }

    public ListSortDirection? GetSortDirection(int column) =>
        column != sortColumn ? null : descending ? ListSortDirection.Descending : ListSortDirection.Ascending;

    public HashSet<string?[]> Selected { get; } = [];

    [ObservableProperty] private string search = "";
    [ObservableProperty] private int filterColumn = -1;
    [ObservableProperty] private string filterOperator = "Contains";
    [ObservableProperty] private string filterValue = "";
    [ObservableProperty] private int page;
    [ObservableProperty] private int pages;
    [ObservableProperty] private string pageLabel = "0 / 0";
    [ObservableProperty] private string?[][] visibleRows = [];
    [ObservableProperty] private string total = "";
    [ObservableProperty] private string cost = "";
    [ObservableProperty] private bool editMode;

    public IEnumerable<string?[]> FilteredRows => filtered;

    public void Reset(ResultSet? next, TimeSpan? elapsed)
    {
        result = next;
        Selected.Clear();
        sortColumn = -1;
        FilterColumn = -1;
        FilterValue = "";
        Cost = elapsed is { } time ? $"Time: {time.TotalMilliseconds:N0} ms" : "";
        Apply();
    }

    partial void OnSearchChanged(string value) => Apply();
    partial void OnFilterColumnChanged(int value) => Apply();
    partial void OnFilterOperatorChanged(string value) => Apply();
    partial void OnFilterValueChanged(string value) => Apply();

    private void Apply()
    {
        filtered = result?.Rows.Where(row =>
            (Search.Length == 0 || row.Any(cell => cell?.Contains(Search, StringComparison.OrdinalIgnoreCase) == true))
            && Matches(row)).ToArray() ?? [];
        if (sortColumn >= 0)
        {
            var comparer = Comparer<string?>.Create((a, b) => a is null ? b is null ? 0 : -1 : b is null ? 1 : Compare(a, b));
            filtered = (descending ? filtered.OrderByDescending(row => row[sortColumn], comparer)
                : filtered.OrderBy(row => row[sortColumn], comparer)).ToArray();
        }

        Pages = (filtered.Length + PageSize - 1) / PageSize;
        Total = result is null ? "" : $"Total: {filtered.Length:N0}" + (result.IsLimited ? "+" : "");
        Show(0);
    }

    private bool Matches(string?[] row)
    {
        if (FilterColumn < 0 || FilterColumn >= row.Length)
            return true;

        var value = row[FilterColumn];
        return FilterOperator switch
        {
            "Is NULL" => value is null,
            "=" => string.Equals(value, FilterValue, StringComparison.OrdinalIgnoreCase),
            "Greater than" => value is not null && Compare(value, FilterValue) > 0,
            "Less than" => value is not null && Compare(value, FilterValue) < 0,
            _ => FilterValue.Length == 0 || value?.Contains(FilterValue, StringComparison.OrdinalIgnoreCase) == true
        };
    }

    private static int Compare(string a, string b) =>
        decimal.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var left) &&
        decimal.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var right)
            ? left.CompareTo(right) : StringComparer.OrdinalIgnoreCase.Compare(a, b);

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void First() => Show(0);

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void Previous() => Show(Page - 1);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void Next() => Show(Page + 1);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private void Last() => Show(Pages - 1);

    private bool CanGoBack() => Page > 0;
    private bool CanGoForward() => Page + 1 < Pages;

    private void Show(int index)
    {
        Page = Math.Clamp(index, 0, Math.Max(0, Pages - 1));
        PageLabel = Pages == 0 ? "0 / 0" : $"{Page + 1} / {Pages}";
        VisibleRows = filtered.Skip(Page * PageSize).Take(PageSize).ToArray();
        FirstCommand.NotifyCanExecuteChanged();
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        LastCommand.NotifyCanExecuteChanged();
    }
}
