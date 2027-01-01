using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using DayManager.Core.Enums;

namespace DayManager.App.Modules.Schedule;

public partial class MainViewModel
{
    // ================= 搜索 =================

    /// <summary>是否在搜索模式。</summary>
    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    /// <summary>搜索词。</summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>搜索结果（跨日期）。</summary>
    public ObservableCollection<ItemViewModel> SearchResults { get; } = new();

    /// <summary>有没有搜出结果。</summary>
    [ObservableProperty]
    public partial bool HasSearchResults { get; set; }

    /// <summary>搜索过了但没结果。</summary>
    [ObservableProperty]
    public partial bool HasNoSearchResults { get; set; }

    private CancellationTokenSource? _searchCancellation;

    [RelayCommand]
    private void OpenSearch()
    {
        IsSearchOpen = true;
        HasNoSearchResults = false;
    }

    [RelayCommand]
    private void CloseSearch()
    {
        IsSearchOpen = false;
        _searchCancellation?.Cancel();
        SearchText = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
        HasNoSearchResults = false;
    }

    partial void OnSearchTextChanged(string value) => _ = SearchAsync(debounce: true);

    [RelayCommand]
    private Task RunSearchAsync() => SearchAsync(debounce: false);

    private async Task SearchAsync(bool debounce)
    {
        _searchCancellation?.Cancel();
        HasNoSearchResults = false;
        var query = SearchText.Trim();
        if (!IsSearchOpen || query.Length == 0)
        {
            SearchResults.Clear();
            HasSearchResults = false;
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            if (debounce) await Task.Delay(250, token);
            var items = await _itemRepository.SearchAsync(query, token);
            token.ThrowIfCancellationRequested();
            SearchResults.Clear();
            foreach (var item in items) SearchResults.Add(new ItemViewModel(item));
            HasSearchResults = SearchResults.Count > 0;
            HasNoSearchResults = !HasSearchResults;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested) await ReportErrorAsync(ex);
        }
        finally
        {
            if (ReferenceEquals(_searchCancellation, cancellation)) _searchCancellation = null;
        }
    }

    // ================= 当前查看的那一天 =================

    // ================= 左右分栏的比例（可拖，记住） =================

    /// <summary>
    /// 左栏占多少（0.55–0.72）。默认 67%。
    ///
    /// 【为什么存 Preferences 而不是数据库】
    /// 它是"这台机器上这个窗口长什么样"，不是数据；换台机器重新拖一次也不心疼。
    /// 而且它要在页面构建时就可用，读 Preferences 是同步的，读库要等一次异步。
    /// </summary>
    private double _splitRatio = 0.67;

    private const string SplitRatioKey = "ui.splitRatio";

    /// <summary>左栏宽度（绑到 Grid.ColumnDefinitions）。</summary>
    public GridLength LeftColumnWidth => new(_splitRatio, GridUnitType.Star);

    /// <summary>右栏宽度。两边加起来是 1，分隔条本身占固定宽度。</summary>
    public GridLength RightColumnWidth => new(1 - _splitRatio, GridUnitType.Star);

    /// <summary>拖动分隔条时调用：ratio 是新的左栏占比（0–1），会被收进 0.55–0.72。</summary>
    public void SetSplitRatio(double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.55, 0.72);

        if (Math.Abs(clamped - _splitRatio) < 0.002)
        {
            return;
        }

        _splitRatio = clamped;
        OnPropertyChanged(nameof(LeftColumnWidth));
        OnPropertyChanged(nameof(RightColumnWidth));
    }

    /// <summary>松手时把比例存下来，下次打开还是这个样子。</summary>
    public void SaveSplitRatio() =>
        Preferences.Default.Set(SplitRatioKey, _splitRatio);

    private void LoadSplitRatio()
    {
        var saved = Preferences.Default.Get(SplitRatioKey, 0.67);
        if (Math.Abs(saved - 0.5) < 0.001) saved = 0.67;
        _splitRatio = Math.Clamp(saved, 0.55, 0.72);
    }
}
