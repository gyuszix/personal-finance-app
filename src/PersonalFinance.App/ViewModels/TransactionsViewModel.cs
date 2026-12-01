using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using PersonalFinance.App.Services;
using PersonalFinance.Shared;
using PersonalFinance.Shared.DTOs;
using System.Collections.ObjectModel;
using System.Globalization;

namespace PersonalFinance.App.ViewModels;

public partial class TransactionsViewModel : ObservableObject
{
    private const string AllCategoriesOption = "All categories";
    private const int PageSize = 50;

    // Typing in the search or amount boxes waits this long for a pause
    // before reloading, so "starbucks" is one request, not nine.
    private static readonly TimeSpan TypingDebounce = TimeSpan.FromMilliseconds(350);

    private readonly ApiService _apiService;
    private readonly TransactionCacheService _cacheService;
    private string? _nextCursor;
    private bool _suppressFilterReload;

    // The filter the list on screen was loaded with. Load-more follows the
    // cursor with exactly this one, even if the boxes have changed since.
    private TransactionFilter _activeFilter = TransactionFilter.None;

    // Bumped by every first-page load. A response that comes back after a
    // newer load started is dropped, so a slow old search can't overwrite
    // the results of the one the user typed last.
    private int _loadGeneration;

    private CancellationTokenSource? _debounce;

    public TransactionsViewModel(ApiService apiService, TransactionCacheService cacheService)
    {
        _apiService = apiService;
        _cacheService = cacheService;

        // Only reload when transactions actually changed - reloading resets
        // the list to page 1, which would yank a user who'd scrolled down.
        WeakReferenceMessenger.Default.Register<TransactionsViewModel, SyncCompletedMessage>(this, (vm, message) =>
        {
            if (message.HasTransactionChanges)
                MainThread.BeginInvokeOnMainThread(() => vm.LoadTransactionsCommand.Execute(null));
        });
    }

    [ObservableProperty]
    private ObservableCollection<TransactionResponse> transactions = [];

    [ObservableProperty]
    private ObservableCollection<string> categories = [AllCategoriesOption];

    [ObservableProperty]
    private string selectedCategory = AllCategoriesOption;

    // ── Search and filters (#147) ────────────────────────────────────────────

    [ObservableProperty]
    private string searchText = string.Empty;

    [ObservableProperty]
    private ObservableCollection<AccountOption> accounts = [AccountOption.All];

    [ObservableProperty]
    private AccountOption selectedAccount = AccountOption.All;

    [ObservableProperty]
    private bool useDateRange;

    [ObservableProperty]
    private DateTime fromDate = DateTime.Today.AddMonths(-1);

    [ObservableProperty]
    private DateTime toDate = DateTime.Today;

    [ObservableProperty]
    private string minAmountText = string.Empty;

    [ObservableProperty]
    private string maxAmountText = string.Empty;

    // Why the current filter can't be applied (e.g. min > max). The list
    // keeps showing the last valid results meanwhile.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilterError))]
    private string filterError = string.Empty;

    public bool HasFilterError => FilterError.Length > 0;

    [ObservableProperty]
    private bool hasActiveFilters;

    // ── Load state ───────────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotLoading))]
    private bool isLoading;

    // Lets the Refresh button disable itself mid-load without needing a
    // negating value converter.
    public bool IsNotLoading => !IsLoading;

    [ObservableProperty]
    private bool isLoadingMore;

    [ObservableProperty]
    private bool hasMore;

    [ObservableProperty]
    private string errorMessage = string.Empty;

    [ObservableProperty]
    private bool hasError;

    [ObservableProperty]
    private bool isOffline;

    [ObservableProperty]
    private string offlineStatusText = string.Empty;

    [ObservableProperty]
    private bool isEmpty;

    // Explicit inverse of IsEmpty so the list and the empty-state message can
    // never both be visible in the row they share.
    [ObservableProperty]
    private bool hasTransactions;

    [ObservableProperty]
    private string emptyMessage = string.Empty;

    // Pickers and the date range apply at once; typed boxes wait for a pause.
    // Rebuilding a picker's ItemsSource resets its selection, which lands in
    // these handlers too - _suppressFilterReload stops that counting as a
    // filter change and racing the load already under way.
    partial void OnSelectedCategoryChanged(string value) => FilterChanged(debounce: false);
    partial void OnSelectedAccountChanged(AccountOption value) => FilterChanged(debounce: false);
    partial void OnUseDateRangeChanged(bool value) => FilterChanged(debounce: false);
    partial void OnFromDateChanged(DateTime value) { if (UseDateRange) FilterChanged(debounce: false); }
    partial void OnToDateChanged(DateTime value) { if (UseDateRange) FilterChanged(debounce: false); }
    partial void OnSearchTextChanged(string value) => FilterChanged(debounce: true);
    partial void OnMinAmountTextChanged(string value) => FilterChanged(debounce: true);
    partial void OnMaxAmountTextChanged(string value) => FilterChanged(debounce: true);

    private void FilterChanged(bool debounce)
    {
        if (_suppressFilterReload) return;

        _debounce?.Cancel();
        if (!debounce)
        {
            _ = LoadFirstPageAsync();
            return;
        }

        var cts = _debounce = new CancellationTokenSource();
        _ = Task.Delay(TypingDebounce, cts.Token).ContinueWith(
            t => { if (!t.IsCanceled) MainThread.BeginInvokeOnMainThread(() => _ = LoadFirstPageAsync()); },
            TaskScheduler.Default);
    }

    // Reads the filter boxes. Null (with FilterError set) when they don't
    // make a valid filter yet.
    private TransactionFilter? BuildFilter()
    {
        var culture = CultureInfo.CurrentCulture;
        if (!TransactionFilter.TryParseAmount(MinAmountText, culture, out var min))
            return Invalid("The minimum amount isn't a number.");
        if (!TransactionFilter.TryParseAmount(MaxAmountText, culture, out var max))
            return Invalid("The maximum amount isn't a number.");

        var filter = new TransactionFilter
        {
            Category = SelectedCategory == AllCategoriesOption ? null : SelectedCategory,
            Search = TransactionFilter.NormaliseSearch(SearchText),
            AccountId = SelectedAccount?.AccountId,
            From = UseDateRange ? DateOnly.FromDateTime(FromDate) : null,
            To = UseDateRange ? DateOnly.FromDateTime(ToDate) : null,
            MinAmount = min,
            MaxAmount = max
        };

        if (filter.Validate() is { } problem) return Invalid(problem);

        FilterError = string.Empty;
        return filter;

        TransactionFilter? Invalid(string message)
        {
            FilterError = message;
            return null;
        }
    }

    [RelayCommand]
    private async Task ClearFiltersAsync()
    {
        _debounce?.Cancel();
        _suppressFilterReload = true;
        try
        {
            SearchText = string.Empty;
            SelectedCategory = AllCategoriesOption;
            SelectedAccount = AccountOption.All;
            UseDateRange = false;
            MinAmountText = string.Empty;
            MaxAmountText = string.Empty;
        }
        finally
        {
            _suppressFilterReload = false;
        }

        await LoadFirstPageAsync();
    }

    // Categorisation rules (#124).
    [RelayCommand]
    private Task OpenRulesAsync() => Shell.Current.GoToAsync("rules");

    [RelayCommand]
    public async Task LoadTransactionsAsync()
    {
        var previousCategory = SelectedCategory;
        var previousAccountId = SelectedAccount?.AccountId;

        _suppressFilterReload = true;
        try
        {
            await Task.WhenAll(LoadCategoriesAsync(), LoadAccountsAsync());

            // Replacing the collections clears the Pickers, so put the user's
            // filters back rather than silently resetting them on every refresh.
            SelectedCategory = previousCategory is not null && Categories.Contains(previousCategory)
                ? previousCategory
                : AllCategoriesOption;
            SelectedAccount = Accounts.FirstOrDefault(a => a.AccountId == previousAccountId) ?? AccountOption.All;
        }
        finally
        {
            _suppressFilterReload = false;
        }

        await LoadFirstPageAsync();
    }

    private async Task LoadFirstPageAsync()
    {
        var filter = BuildFilter();
        HasActiveFilters = filter is { IsEmpty: false } || HasFilterError;
        if (filter is null) return;

        var generation = ++_loadGeneration;

        IsLoading = true;
        ErrorMessage = string.Empty;
        HasError = false;
        IsOffline = false;
        IsEmpty = false;

        try
        {
            var result = await _apiService.GetTransactionsAsync(null, PageSize, filter);
            if (generation != _loadGeneration) return;

            _activeFilter = filter;
            Transactions = new ObservableCollection<TransactionResponse>(result.Items);
            _nextCursor = result.NextCursor;
            HasMore = result.HasMore;

            // Only the unfiltered first page is cached - it's the most useful
            // "last known" snapshot to fall back to when offline.
            if (filter.IsEmpty)
            {
                await _cacheService.ReplaceTransactionsAsync(result.Items);
            }
        }
        catch (Exception)
        {
            if (generation != _loadGeneration) return;

            var cached = await _cacheService.GetCachedTransactionsAsync();
            var lastSyncedAt = await _cacheService.GetLastSyncedAtAsync();

            _activeFilter = filter;
            Transactions = new ObservableCollection<TransactionResponse>(cached);
            _nextCursor = null;
            HasMore = false;
            IsOffline = true;
            OfflineStatusText = lastSyncedAt.HasValue
                ? $"Offline - showing transactions from {lastSyncedAt.Value.ToLocalTime():g}"
                : "Offline - no cached transactions available";
            if (!filter.IsEmpty) OfflineStatusText += " (filters need a connection)";
        }
        finally
        {
            if (generation == _loadGeneration) IsLoading = false;
        }

        UpdateEmptyState(filter);
    }

    // An empty list means something different depending on how we got here,
    // and a blank screen doesn't tell the user which case they're in.
    private void UpdateEmptyState(TransactionFilter filter)
    {
        IsEmpty = Transactions.Count == 0;
        HasTransactions = !IsEmpty;
        if (!IsEmpty) return;

        EmptyMessage = IsOffline
            ? "No cached transactions to show while offline."
            : !filter.IsEmpty
                ? "No transactions match these filters."
                : "No transactions yet. Connect a bank on the Accounts tab to import them.";
    }

    [RelayCommand]
    public async Task LoadMoreTransactionsAsync()
    {
        if (IsLoading || IsLoadingMore || !HasMore || _nextCursor is null) return;

        IsLoadingMore = true;
        var generation = _loadGeneration;

        try
        {
            var result = await _apiService.GetTransactionsAsync(_nextCursor, PageSize, _activeFilter);

            // The filters changed while this page was in flight; it belongs
            // to a list that's no longer on screen.
            if (generation != _loadGeneration) return;

            foreach (var transaction in result.Items) Transactions.Add(transaction);
            _nextCursor = result.NextCursor;
            HasMore = result.HasMore;
        }
        catch (Exception)
        {
            if (generation != _loadGeneration) return;

            // Losing the connection mid-scroll shouldn't strand the pager.
            // Stop requesting further pages and let the user retry via Refresh.
            HasMore = false;
            ErrorMessage = "Couldn't load more transactions. Tap Refresh to try again.";
            HasError = true;
        }
        finally
        {
            // Must be in a finally: if this flag is left set, the guard at the
            // top of this method blocks paging for the rest of the session.
            IsLoadingMore = false;
        }
    }

    private async Task LoadCategoriesAsync()
    {
        try
        {
            var categories = await _apiService.GetCategoriesAsync();
            Categories = new ObservableCollection<string>(
                new[] { AllCategoriesOption }.Concat(categories));
        }
        catch (Exception)
        {
            // Offline - the filter picker just keeps whatever categories it already had.
        }
    }

    private async Task LoadAccountsAsync()
    {
        try
        {
            var summary = await _apiService.GetAccountsSummaryAsync();
            if (summary is null) return;
            Accounts = new ObservableCollection<AccountOption>(
                new[] { AccountOption.All }.Concat(summary.Accounts
                    .OrderBy(a => a.BankName).ThenBy(a => a.Subtype ?? a.AccountType)
                    .Select(a => new AccountOption(a.AccountId, $"{a.BankName} · {a.Subtype ?? a.AccountType}"))));
        }
        catch (Exception)
        {
            // Offline - keep whatever accounts the picker already had.
        }
    }
}

// An entry in the account filter picker. Picker shows ToString().
public sealed record AccountOption(int? AccountId, string Name)
{
    public static AccountOption All { get; } = new(null, "All accounts");
    public override string ToString() => Name;
}
