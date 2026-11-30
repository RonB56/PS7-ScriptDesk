using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PS7ScriptDesk.Shell.Editor;
using PS7ScriptDesk.Shell.Help;
using PS7ScriptDesk.Shell.Dialogs;

namespace PS7ScriptDesk.Shell
{
    public partial class FindReplaceWindow : Window
    {
        private readonly EditorFindReplaceController _controller;
        private readonly ObservableCollection<FindResultRow> _results = new();
        private bool _isRefreshingResults;
        private bool _showReplace;
        private readonly DispatcherTimer _searchDebounceTimer;
        private CancellationTokenSource? _searchCancellation;
        private int _searchGeneration;
        private bool _showStatusOnSearchCompletion;
        private FindReplaceReplacementPreview? _replacementPreview;
        private CancellationTokenSource? _replacementCancellation;
        private int _replacementGeneration;
        private bool _initializing = true;
        private double _heightBeforeResultsExpanded = 178;

        internal FindReplaceWindow(Window ownerWindow, EditorFindReplaceController controller, string initialFindText, string initialReplaceText, bool matchCase)
        {
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            InitializeComponent();
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

            Owner = ownerWindow;
            ResultsGrid.ItemsSource = _results;
            ReplacementPreviewGrid.ItemsSource = Array.Empty<FindReplaceReplacementPreviewRow>();
            FindTextBox.Text = initialFindText ?? string.Empty;
            ReplaceTextBox.Text = initialReplaceText ?? string.Empty;
            MatchCaseCheckBox.IsChecked = matchCase;
            RememberHistoryCheckBox.IsChecked = _controller.RememberHistory;
            HighlightAllCheckBox.IsChecked = _controller.HighlightAll;
            PinWindowButton.IsChecked = _controller.IsPinned;
            ShowInTaskbar = _controller.IsPinned;
            _initializing = false;

            Loaded += (_, _) =>
            {
                ContextHelp.ValidateWindowTopics(this);
                RefreshResults(showStatus: false);
                FindTextBox.Focus();
                FindTextBox.SelectAll();
            };
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible)
                {
                    CancelPendingPreview();
                    ClearReplacementPreview();
                }
            };
            Closing += (_, _) => CancelPendingPreview();
        }

        public string FindText
        {
            get => FindTextBox.Text;
            set => FindTextBox.Text = value ?? string.Empty;
        }

        public string ReplaceText
        {
            get => ReplaceTextBox.Text;
            set => ReplaceTextBox.Text = value ?? string.Empty;
        }

        public bool MatchCase
        {
            get => MatchCaseCheckBox.IsChecked == true;
            set => MatchCaseCheckBox.IsChecked = value;
        }

        public bool WholeWord
        {
            get => WholeWordCheckBox.IsChecked == true;
            set => WholeWordCheckBox.IsChecked = value;
        }

        public bool UseRegex
        {
            get => UseRegexCheckBox.IsChecked == true;
            set => UseRegexCheckBox.IsChecked = value;
        }

        public bool WrapAround
        {
            get => WrapAroundCheckBox.IsChecked == true;
            set => WrapAroundCheckBox.IsChecked = value;
        }

        private FindReplaceScope Scope => (ScopeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "SelectedText" => FindReplaceScope.SelectedText,
            "AllOpenScripts" => FindReplaceScope.AllOpenScripts,
            _ => FindReplaceScope.CurrentScript
        };

        public void SetMode(bool showReplace)
        {
            _showReplace = showReplace;
            Title = showReplace ? "Replace" : "Find";
            FindModeButton.IsChecked = !showReplace;
            ReplaceModeButton.IsChecked = showReplace;
            ReplaceRow.Visibility = showReplace ? Visibility.Visible : Visibility.Collapsed;
            ReplaceButton.IsEnabled = Scope == FindReplaceScope.CurrentScript;
            ReplaceAllButton.IsEnabled = Scope == FindReplaceScope.CurrentScript || _controller.CanApplyToSearchScope;
            Height = Math.Max(Height, ResultsExpander.IsChecked == true ? 345 : showReplace ? 185 : 155);

            if (showReplace)
            {
                ReplaceTextBox.Focus();
                ReplaceTextBox.SelectAll();
            }
            else
            {
                FindTextBox.Focus();
                FindTextBox.SelectAll();
            }
        }

        public void RefreshResultList()
        {
            RefreshResults(showStatus: false);
        }

        public void ShowStatus(string? message)
        {
            StatusText.Text = message ?? string.Empty;
        }

        private void FindNext_Click(object sender, RoutedEventArgs e)
        {
            StatusText.Text = string.Empty;
            if (Scope != FindReplaceScope.CurrentScript)
            {
                _controller.NavigateScopedResult(_results.ToArray(), FindText, ReplaceText, MatchCase, WholeWord, UseRegex,
                    backwards: false, wrapAround: WrapAround);
                return;
            }
            _controller.ExecuteFindNext(FindText, MatchCase, WholeWord, UseRegex, WrapAround);
            RefreshResults(showStatus: false);
        }

        private void FindPrev_Click(object sender, RoutedEventArgs e)
        {
            StatusText.Text = string.Empty;
            if (Scope != FindReplaceScope.CurrentScript)
            {
                _controller.NavigateScopedResult(_results.ToArray(), FindText, ReplaceText, MatchCase, WholeWord, UseRegex,
                    backwards: true, wrapAround: WrapAround);
                return;
            }
            _controller.ExecuteFindPrev(FindText, MatchCase, WholeWord, UseRegex, WrapAround);
            RefreshResults(showStatus: false);
        }

        private void Replace_Click(object sender, RoutedEventArgs e)
        {
            StatusText.Text = string.Empty;
            _controller.ExecuteReplace(FindText, ReplaceText, MatchCase, WholeWord, UseRegex, WrapAround);
            RefreshResults(showStatus: false);
        }

        private void ReplaceAll_Click(object sender, RoutedEventArgs e)
        {
            _controller.RecordSearchState(FindText, ReplaceText, MatchCase, WholeWord, UseRegex, WrapAround);
            _ = BuildReplacementPreviewAsync();
        }

        private void FindHistory_Click(object sender, RoutedEventArgs e)
            => OpenHistoryMenu(FindHistoryButton, _controller.FindHistory, value => FindTextBox.Text = value);

        private void ReplacementHistory_Click(object sender, RoutedEventArgs e)
            => OpenHistoryMenu(ReplacementHistoryButton, _controller.ReplacementHistory, value => ReplaceTextBox.Text = value);

        private void OpenHistoryMenu(Button button, IReadOnlyList<string> history, Action<string> select)
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            if (history.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = "No recent entries", IsEnabled = false });
            }
            else
            {
                foreach (var item in history)
                {
                    var entry = new MenuItem { Header = item, ToolTip = item, StaysOpenOnClick = false };
                    entry.Click += (_, _) => select(item);
                    menu.Items.Add(entry);
                }
            }

            menu.Items.Add(new Separator());
            var clear = new MenuItem { Header = "Clear Find/Replace history", IsEnabled = _controller.FindHistory.Count + _controller.ReplacementHistory.Count > 0 };
            clear.Click += (_, _) => _controller.ClearHistory();
            menu.Items.Add(clear);
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private void RememberHistory_Changed(object sender, RoutedEventArgs e)
        {
            if (!_initializing && IsLoaded) _controller.SetRememberHistory(RememberHistoryCheckBox.IsChecked == true);
        }

        private void HighlightAll_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing || !IsLoaded) return;
            _controller.SetHighlightAll(HighlightAllCheckBox.IsChecked == true);
            SearchOption_Changed(sender, e);
        }

        private void PinWindow_Changed(object sender, RoutedEventArgs e)
        {
            if (_initializing || !IsInitialized) return;
            var pinned = PinWindowButton.IsChecked == true;
            ShowInTaskbar = pinned;
            _controller.SetPinned(pinned);
        }

        private async Task BuildReplacementPreviewAsync()
        {
            ClearReplacementPreview();
            var generation = ++_replacementGeneration;
            var cancellation = new CancellationTokenSource();
            _replacementCancellation = cancellation;
            StatusText.Text = string.Empty;
            ApplySelectedButton.IsEnabled = false;
            ApplyAllButton.IsEnabled = false;
            CountText.Text = "Building replacement preview…";
            FindReplaceOperation? operation = null;
            try
            {
                operation = _controller.CaptureReplacementOperation(
                    FindText, ReplaceText, MatchCase, WholeWord, UseRegex, Scope, generation);
                var preview = await _controller.GetReplacementPreviewAsync(operation, cancellation.Token);
                if (!OwnsPreviewRequest(preview, generation, cancellation)) return;
                if (!_controller.IsCurrentReplacementPreview(preview))
                {
                    ShowStatus("The search, selection or document changed while the preview was being prepared. Build it again.");
                    return;
                }
                PublishReplacementPreview(preview);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (operation is not null) _controller.InvalidateReplacementOperation(operation.OperationId);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException or InvalidOperationException or TimeoutException)
            {
                if (generation != _replacementGeneration || !ReferenceEquals(_replacementCancellation, cancellation)) return;
                if (operation is not null) _controller.InvalidateReplacementOperation(operation.OperationId);
                CountText.Text = "Preview unavailable";
                ShowStatus(ex.Message);
            }
            finally
            {
                if (ReferenceEquals(_replacementCancellation, cancellation))
                {
                    _replacementCancellation = null;
                    ApplySelectedButton.IsEnabled = _replacementPreview?.Rows.Any(row => row.IsSelected) == true;
                    ApplyAllButton.IsEnabled = _replacementPreview is { TotalMatches: > 0, CanApplyAll: true };
                }
                cancellation.Dispose();
            }
        }

        private bool OwnsPreviewRequest(FindReplaceReplacementPreview preview, int generation, CancellationTokenSource cancellation)
            => !cancellation.IsCancellationRequested && generation == _replacementGeneration &&
               ReferenceEquals(_replacementCancellation, cancellation) &&
               preview.Operation?.Generation == generation;

        private void PublishReplacementPreview(FindReplaceReplacementPreview preview)
        {
            _replacementPreview = preview;
            ReplacementPreviewGrid.ItemsSource = preview.Rows;
            ReplacementPreviewPane.Visibility = Visibility.Visible;
            foreach (var row in preview.Rows) row.PropertyChanged += PreviewRow_PropertyChanged;
            UpdateSelectedReplacementCount();
            ResultsGrid.Visibility = Visibility.Collapsed;
            ResultsEmptyText.Visibility = preview.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ResultsEmptyText.Text = preview.TotalMatches == 0
                ? "No replacements are available."
                : preview.IsTruncated
                    ? $"Showing {preview.Rows.Count:N0} of {preview.TotalMatches:N0} replacements. Apply all will include every match."
                    : "Review each original and replacement line, then choose which changes to apply.";
            ResultsExpander.IsChecked = true;
            Height = Math.Max(Height, 345);
            CountText.Text = preview.IsTruncated
                ? $"{preview.TotalMatches:N0} replacements ({preview.Rows.Count:N0} previewed)"
                : preview.TotalMatches == 1 ? "1 replacement" : $"{preview.TotalMatches:N0} replacements";
            ApplySelectedButton.Visibility = Visibility.Visible;
            ApplyAllButton.Visibility = Visibility.Visible;
            ApplySelectedButton.IsEnabled = preview.Rows.Count > 0;
            ApplyAllButton.IsEnabled = preview.TotalMatches > 0 && preview.CanApplyAll;
        }

        private void ApplySelected_Click(object sender, RoutedEventArgs e)
        {
            if (_replacementPreview is null) return;
            var selected = _replacementPreview.Rows.Where(row => row.IsSelected).ToArray();
            var preview = _replacementPreview;
            if (selected.Length == 0) return;
            if (preview.Scope != FindReplaceScope.CurrentScript || selected.Length > 1)
            {
                var confirm = new IdeMessageDialog(this, "Apply selected replacements?",
                    BuildReplacementConfirmation(preview, selected.Length, selected.Select(row => row.DocumentName).Distinct(StringComparer.Ordinal).ToArray()),
                    primaryText: "Apply selected", secondaryText: "Cancel", destructive: ReplaceText.Length == 0,
                    intent: IdeMessageIntent.Confirmation);
                if (confirm.ShowDialog() != true) return;
            }
            try
            {
                var applied = _controller.ApplySelectedPreview(preview, selected);
                FinishReplacementApplication(applied, selected.Length);
            }
            catch (InvalidOperationException ex)
            {
                ShowStatus(ex.Message);
            }
        }

        private void SelectAllPreview_Click(object sender, RoutedEventArgs e)
        {
            if (_replacementPreview is null) return;
            foreach (var row in _replacementPreview.Rows) row.IsSelected = true;
        }

        private void ClearPreviewSelection_Click(object sender, RoutedEventArgs e)
        {
            if (_replacementPreview is null) return;
            foreach (var row in _replacementPreview.Rows) row.IsSelected = false;
        }

        private void PreviewRow_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(FindReplaceReplacementPreviewRow.IsSelected)) UpdateSelectedReplacementCount();
        }

        private void UpdateSelectedReplacementCount()
        {
            if (_replacementPreview is null) return;
            var selectedCount = _replacementPreview.Rows.Count(row => row.IsSelected);
            SelectedReplacementCount.Text = $"{selectedCount:N0} of {_replacementPreview.TotalMatches:N0} selected";
            ApplySelectedButton.IsEnabled = selectedCount > 0;
        }

        private void ApplyAll_Click(object sender, RoutedEventArgs e)
        {
            if (_replacementPreview is null) return;
            var preview = _replacementPreview;
            var dialog = new IdeMessageDialog(this, "Apply all replacements?",
                BuildReplacementConfirmation(preview, preview.TotalMatches, preview.SourceVersions is null
                    ? [preview.DocumentName]
                    : preview.AffectedDocumentNames ?? Array.Empty<string>()),
                primaryText: "Apply all", secondaryText: "Cancel", destructive: ReplaceText.Length == 0,
                intent: IdeMessageIntent.Confirmation);
            if (dialog.ShowDialog() != true) return;

            try
            {
                var applied = _controller.ApplyAllPreview(preview);
                FinishReplacementApplication(applied, preview.TotalMatches);
            }
            catch (InvalidOperationException ex)
            {
                ShowStatus(ex.Message);
            }
        }

        private static string BuildReplacementConfirmation(FindReplaceReplacementPreview preview, int replacementCount, IReadOnlyList<string> documentNames)
        {
            var affected = documentNames.Count == 0 ? "the active script" : string.Join(", ", documentNames.Take(4));
            if (documentNames.Count > 4) affected += $", and {documentNames.Count - 4} more";
            var operation = preview.Operation ?? throw new InvalidOperationException("The preview has no immutable operation identity.");
            var replacement = operation.ReplaceText.Length == 0 ? "remove the matched text" : $"replace it with “{operation.ReplaceText}”";
            return $"Apply {replacementCount:N0} replacement(s) in {documentNames.Count:N0} document(s) ({affected})?\n\nFind: {operation.FindText}\nReplace: {(operation.ReplaceText.Length == 0 ? "(empty — matched text will be removed)" : operation.ReplaceText)}\n\nEach document's changes are grouped for Undo. Files will not be saved automatically.";
        }

        private void FinishReplacementApplication(int? applied, int requested)
        {
            if (applied is null)
            {
                ShowStatus("The script changed after this preview. Refresh the preview before applying replacements.");
                return;
            }

            ShowStatus(applied == 0 ? "No selected replacements were applied." : $"Applied {applied:N0} of {requested:N0} replacement(s). Undo is available.");
            ClearReplacementPreview();
            RefreshResults(showStatus: false);
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            _controller.PersistWindowBounds(this);
            _controller.ClearSearchHighlights();
            CancelPendingSearch();
            Hide();
        }

        private void FindTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ClearReplacementPreview();
            RefreshResults(showStatus: false);
        }

        private void SearchOption_Changed(object sender, RoutedEventArgs e)
        {
            ClearReplacementPreview();
            RefreshResults(showStatus: false);
        }

        private void ReplaceTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ClearReplacementPreview();
        }

        private void ClearReplacementPreview()
        {
            if (!IsInitialized) return;
            CancelPendingPreview();
            _controller.InvalidateReplacementOperation();
            if (_replacementPreview is not null)
            {
                foreach (var row in _replacementPreview.Rows) row.PropertyChanged -= PreviewRow_PropertyChanged;
            }
            _replacementPreview = null;
            ApplySelectedButton.Visibility = Visibility.Collapsed;
            ApplyAllButton.Visibility = Visibility.Collapsed;
            ReplacementPreviewPane.Visibility = Visibility.Collapsed;
            ResultsGrid.Visibility = Visibility.Visible;
            ReplacementPreviewGrid.ItemsSource = Array.Empty<FindReplaceReplacementPreviewRow>();
        }

        private void CancelPendingPreview()
        {
            var pending = _replacementCancellation;
            if (pending is null) return;
            _replacementCancellation = null;
            _replacementGeneration++;
            pending.Cancel();
        }

        private void Scope_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!IsInitialized) return;
            ClearReplacementPreview();
            if (Scope == FindReplaceScope.SelectedText && !_controller.TryCaptureSelectedTextScope())
            {
                _controller.ClearSelectedTextScope();
                ScopeComboBox.SelectedIndex = 0;
                ShowStatus("Select text in the active script before choosing Selected text.");
                return;
            }

            if (Scope != FindReplaceScope.SelectedText) _controller.ClearSelectedTextScope();
            ReplaceButton.IsEnabled = Scope == FindReplaceScope.CurrentScript;
            ReplaceAllButton.IsEnabled = Scope == FindReplaceScope.CurrentScript || _controller.CanApplyToSearchScope;
            RefreshResults(showStatus: false);
        }

        private void FindMode_Click(object sender, RoutedEventArgs e) => SetMode(showReplace: false);

        private void ReplaceMode_Click(object sender, RoutedEventArgs e) => SetMode(showReplace: true);

        private void Help_Click(object sender, RoutedEventArgs e) => ContextHelp.OpenForFocusedElement(this);

        private void ResultsExpander_Expanded(object sender, RoutedEventArgs e)
        {
            _heightBeforeResultsExpanded = Height;
            ResultsPane.Visibility = Visibility.Visible;
            Height = Math.Max(Height, 345);
        }

        private void ResultsExpander_Collapsed(object sender, RoutedEventArgs e)
        {
            ResultsPane.Visibility = Visibility.Collapsed;
            if (IsLoaded)
            {
                Height = Math.Max(_heightBeforeResultsExpanded, _showReplace ? 185 : 155);
            }
        }

        private void ResultsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isRefreshingResults)
            {
                return;
            }

            JumpToSelectedResult();
        }

        private void ReplacementPreviewGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ReplacementPreviewGrid.SelectedItem is not FindReplaceReplacementPreviewRow row) return;
            _controller.NavigateToFindResult(new FindResultRow(0, row.Line, row.Column, row.Offset, row.Length,
                row.Original, row.DocumentId, row.DocumentRevision, row.DocumentName, documentPath: row.DocumentPath));
        }

        private void ResultsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            JumpToSelectedResult();
        }

        private void ResultsListBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                JumpToSelectedResult();
            }
        }

        private void RefreshResults(bool showStatus)
        {
            if (!IsInitialized)
            {
                return;
            }

            _searchGeneration++;
            _searchDebounceTimer.Stop();
            var pendingSearch = _searchCancellation;
            _searchCancellation = null;
            pendingSearch?.Cancel();

            _isRefreshingResults = true;
            _controller.ClearSearchHighlights();
            _results.Clear();
            ResultsEmptyText.Text = "Type search text to see matching lines here.";
            ResultsEmptyText.Visibility = Visibility.Visible;
            _showStatusOnSearchCompletion = showStatus;

            if (string.IsNullOrWhiteSpace(FindText))
            {
                CountText.Text = "0 matches";
                if (showStatus) ShowStatus("Enter text to find");
                _isRefreshingResults = false;
                return;
            }

            CountText.Text = "Searching…";
            _isRefreshingResults = false;
            _searchDebounceTimer.Start();
        }

        private async void SearchDebounceTimer_Tick(object? sender, EventArgs e)
        {
            _searchDebounceTimer.Stop();
            var generation = _searchGeneration;
            var cancellation = new CancellationTokenSource();
            _searchCancellation = cancellation;
            try
            {
                var results = await _controller.GetFindResultsAsync(
                    FindText, MatchCase, WholeWord, UseRegex, cancellation.Token, Scope, generation, ReplaceText);
                if (!FindReplaceSearchEngine.IsCurrentGeneration(results.QueryGeneration, _searchGeneration, cancellation.IsCancellationRequested))
                {
                    return;
                }

                if (!_controller.IsCurrentSearchSnapshot(results))
                {
                    RefreshResults(showStatus: false);
                    return;
                }

                PublishSearchResults(results);
            }
            catch (OperationCanceledException)
            {
                // A newer query superseded this immutable snapshot search.
            }
            catch (Exception ex) when (ex is ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException or InvalidOperationException or TimeoutException)
            {
                PublishSearchFailure(ex, generation);
            }
            finally
            {
                if (ReferenceEquals(_searchCancellation, cancellation))
                {
                    _searchCancellation = null;
                    _isRefreshingResults = false;
                }
                cancellation.Dispose();
            }
        }

        private void PublishSearchResults(FindReplaceSearchResults results)
        {
            _controller.UpdateSearchHighlights(results.Rows, HighlightAllCheckBox.IsChecked == true);
            _isRefreshingResults = true;
            foreach (var match in results.Rows) _results.Add(match);
            var ordinal = _controller.GetActiveResultOrdinal(results.Rows);
            CountText.Text = ordinal > 0
                ? $"{ordinal} of {results.TotalMatches:N0} matches"
                : results.TotalMatches == 1 ? "1 match" : $"{results.TotalMatches:N0} matches";
            if (results.IsTruncated) CountText.Text += $" (showing {results.Rows.Count:N0})";
            ResultsEmptyText.Visibility = results.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (results.Rows.Count == 0) ResultsEmptyText.Text = "No matches were found.";
            if (_showStatusOnSearchCompletion)
            {
                ShowStatus(results.TotalMatches == 0 ? "No matches were found" : $"Found {results.TotalMatches:N0} match(es)");
            }
            else if (StatusText.Text.StartsWith("Invalid regex:", StringComparison.OrdinalIgnoreCase) ||
                     StatusText.Text.StartsWith("Search timed out", StringComparison.OrdinalIgnoreCase))
            {
                ShowStatus(null);
            }
        }

        private void PublishSearchFailure(Exception exception, int generation)
        {
            if (generation != _searchGeneration) return;
            if (exception is System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                CountText.Text = "Search timed out";
                ResultsEmptyText.Text = "The search took too long. Simplify the query and try again.";
                ShowStatus("Search timed out. Narrow the query or use a simpler regular expression.");
                return;
            }

            if (exception is TimeoutException)
            {
                CountText.Text = "Search exceeded workload budget";
                ResultsEmptyText.Text = exception.Message;
                ShowStatus(exception.Message);
                return;
            }

            if (exception is ArgumentException)
            {
                CountText.Text = "Invalid search";
                ResultsEmptyText.Text = "The regular expression is not valid.";
                ShowStatus($"Invalid regex: {exception.Message}");
                return;
            }

            if (Scope == FindReplaceScope.SelectedText && exception.Message.Contains("selection", StringComparison.OrdinalIgnoreCase))
            {
                _controller.ClearSelectedTextScope();
                ScopeComboBox.SelectedIndex = 0;
            }

            CountText.Text = "Search unavailable";
            ResultsEmptyText.Text = exception.Message;
            ShowStatus(exception.Message);
        }

        private void CancelPendingSearch()
        {
            _searchDebounceTimer.Stop();
            _searchGeneration++;
            var pending = _searchCancellation;
            _searchCancellation = null;
            pending?.Cancel();
        }

        private void OnWindowActivated(object? sender, EventArgs e)
        {
            if (_replacementPreview is not null && !_controller.IsCurrentReplacementPreview(_replacementPreview))
            {
                ClearReplacementPreview();
                ShowStatus("The document changed. Build a new replacement preview before applying changes.");
            }
            RefreshResults(showStatus: false);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Activated += OnWindowActivated;
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            _controller.PersistWindowBounds(this);
            _controller.ClearSearchHighlights();
            CancelPendingSearch();
            CancelPendingPreview();
            Hide();
        }

        private void JumpToSelectedResult()
        {
            if (ResultsGrid.SelectedItem is not FindResultRow result)
            {
                return;
            }

            _controller.NavigateToFindResult(result);
        }

        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelPendingSearch();
                Hide();
                return;
            }

            if (e.Key == Key.F3)
            {
                e.Handled = true;
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                    FindPrev_Click(sender, new RoutedEventArgs());
                else
                    FindNext_Click(sender, new RoutedEventArgs());
                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.F)
            {
                e.Handled = true;
                SetMode(showReplace: false);
                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.H)
            {
                e.Handled = true;
                SetMode(showReplace: true);
                return;
            }

            if (e.Key == Key.F1)
            {
                e.Handled = true;
                ContextHelp.OpenForFocusedElement(this);
            }
        }

    }

    public sealed class FindResultRow
    {
        public FindResultRow(int number, int line, int column, int offset, int length, string preview, Guid? documentId = null, long documentRevision = -1, string documentName = "", int queryGeneration = 0, string? documentPath = null)
        {
            Number = number;
            Line = line;
            Column = column;
            Offset = offset;
            Length = length;
            Preview = preview ?? string.Empty;
            DocumentId = documentId;
            DocumentRevision = documentRevision;
            DocumentName = documentName ?? string.Empty;
            QueryGeneration = queryGeneration;
            DocumentPath = documentPath;
        }

        public int Number { get; }

        public int Line { get; }

        public int Column { get; }

        public int Offset { get; }

        public int Length { get; }

        public string Preview { get; }

        public Guid? DocumentId { get; }

        public long DocumentRevision { get; }

        public string DocumentName { get; }

        public string? DocumentPath { get; }

        public string DocumentToolTip => string.IsNullOrWhiteSpace(DocumentPath) ? DocumentName : $"{DocumentName}{Environment.NewLine}{DocumentPath}";

        public int QueryGeneration { get; }

        public string Location => string.IsNullOrEmpty(DocumentName) ? $"{Line}:{Column}" : $"{DocumentName} · {Line}:{Column}";
    }
}
