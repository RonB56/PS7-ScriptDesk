using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PS7ScriptDesk.Shell.Editor;

internal partial class SnippetSelectorWindow : Window
{
    private readonly IReadOnlyList<PowerShellSnippetProvider.SnippetDefinition> _definitions;

    internal SnippetSelectorWindow(Window owner, IEnumerable<PowerShellSnippetProvider.SnippetDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(definitions);
        InitializeComponent();
        Owner = owner;
        _definitions = definitions.OrderBy(SourceOrder).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        CategoryFilter.ItemsSource = new[] { "All Categories" }
            .Concat(_definitions.Select(item => item.Category).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)).ToArray();
        CategoryFilter.SelectedIndex = 0;
        SourceFilter.ItemsSource = new[] { "All Sources", "Microsoft PowerShell", "ScriptDesk" };
        SourceFilter.SelectedIndex = 0;

        SearchBox.TextChanged += (_, _) =>
        {
            SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshResults();
        };
        CategoryFilter.SelectionChanged += (_, _) => RefreshResults();
        SourceFilter.SelectionChanged += (_, _) => RefreshResults();
        ResultsList.SelectionChanged += (_, _) => UpdatePreview();
        ResultsList.MouseDoubleClick += (_, _) => InsertSelected();
        PreviewKeyDown += Selector_PreviewKeyDown;
        Loaded += (_, _) =>
        {
            RefreshResults();
            SearchBox.Focus();
        };
    }

    internal PowerShellSnippetProvider.SnippetDefinition? SelectedDefinition { get; private set; }

    internal static IReadOnlyList<PowerShellSnippetProvider.SnippetDefinition> FilterAndRank(
        IEnumerable<PowerShellSnippetProvider.SnippetDefinition> definitions,
        string? query,
        string? category,
        string? source)
    {
        var normalized = (query ?? string.Empty).Trim();
        return definitions
            .Where(item => category is null or "All Categories" ||
                item.Category.Equals(category, StringComparison.OrdinalIgnoreCase))
            .Where(item => source is null or "All Sources" ||
                item.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
            .Select(item => (Definition: item, Score: GetSearchScore(item, normalized)))
            .Where(item => normalized.Length == 0 || item.Score >= 0)
            .OrderByDescending(item => normalized.Length == 0 ? 0 : item.Score)
            .ThenBy(item => SourceOrder(item.Definition))
            .ThenBy(item => item.Definition.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Definition)
            .ToArray();
    }

    private static int SourceOrder(PowerShellSnippetProvider.SnippetDefinition item) =>
        item.Source.Equals("Microsoft PowerShell", StringComparison.OrdinalIgnoreCase) ? 0 : 1;

    private static int GetSearchScore(PowerShellSnippetProvider.SnippetDefinition item, string query)
    {
        if (query.Length == 0) return 0;
        if (item.Name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 500;
        if (item.Prefixes.Any(prefix => prefix.Equals(query, StringComparison.OrdinalIgnoreCase))) return 450;
        if (item.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 400;
        if (item.Prefixes.Any(prefix => prefix.StartsWith(query, StringComparison.OrdinalIgnoreCase))) return 350;
        if (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 300;
        if (item.Prefixes.Any(prefix => prefix.Contains(query, StringComparison.OrdinalIgnoreCase))) return 250;
        if (item.Description.Contains(query, StringComparison.OrdinalIgnoreCase)) return 200;
        if (item.Category.Contains(query, StringComparison.OrdinalIgnoreCase)) return 150;
        if (item.Source.Contains(query, StringComparison.OrdinalIgnoreCase)) return 100;
        return -1;
    }

    private void Selector_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            InsertSelected();
        }
        else if (e.Key is Key.Up or Key.Down && SearchBox.IsKeyboardFocusWithin && ResultsList.Items.Count > 0)
        {
            e.Handled = true;
            ResultsList.SelectedIndex = Math.Clamp(ResultsList.SelectedIndex + (e.Key == Key.Up ? -1 : 1),
                0, ResultsList.Items.Count - 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
        }
    }

    private void RefreshResults()
    {
        var category = CategoryFilter.SelectedItem as string;
        var source = SourceFilter.SelectedItem as string;
        var items = FilterAndRank(_definitions, SearchBox.Text, category, source);
        ResultsList.ItemsSource = items;
        ResultsList.SelectedIndex = items.Count == 0 ? -1 : 0;
        ResultsList.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultCount.Text = items.Count == 1 ? "1 snippet" : $"{items.Count} snippets";
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (ResultsList.SelectedItem is not PowerShellSnippetProvider.SnippetDefinition definition)
        {
            PreviewTitle.Text = "Snippet preview";
            PreviewDescription.Text = string.Empty;
            CodePreview.Clear();
            return;
        }

        PreviewTitle.Text = $"{definition.Name}  ·  {definition.Source}";
        PreviewDescription.Text = definition.Description;
        PreviewDescription.ToolTip = definition.Description;
        CodePreview.Text = definition.BuildPreviewText();
    }

    private void InsertButton_Click(object sender, RoutedEventArgs e) => InsertSelected();

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void InsertSelected()
    {
        if (ResultsList.SelectedItem is not PowerShellSnippetProvider.SnippetDefinition definition) return;
        SelectedDefinition = definition;
        DialogResult = true;
    }
}

