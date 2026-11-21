using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace Jolta;

/// <summary>Lightweight row view-model materialized only for cached pages.</summary>
public sealed class ThreadItem : INotifyPropertyChanged
{
    public ThreadRow Row { get; }
    private bool _isFocused;
    private GraphiteTheme _theme;

    public ThreadItem(ThreadRow row, GraphiteTheme theme, bool isFocused)
    {
        Row = row;
        _theme = theme;
        _isFocused = isFocused;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public long ThreadId => Row.ThreadId;
    public bool IsUnread => Row.UnreadCount > 0;
    public string SenderDisplay => string.IsNullOrEmpty(Row.FromName) ? Row.FromAddr : Row.FromName;
    public string CountDisplay => Row.MessageCount > 1 ? Row.MessageCount.ToString() : "";
    public Visibility CountVisibility => Row.MessageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string SubjectDisplay => string.IsNullOrEmpty(Row.Subject) ? "(no subject)" : Row.Subject;
    public string SnippetDisplay => string.IsNullOrEmpty(Row.Snippet) ? "" : "  " + Row.Snippet;
    public string DateDisplay => GraphiteTheme.ShortDate(Row.Date);
    public Visibility UnreadDotVisibility => IsUnread ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StarVisibility => Row.Flagged ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClipVisibility => Row.HasAttachments ? Visibility.Visible : Visibility.Collapsed;

    public bool IsFocused
    {
        get => _isFocused;
        set
        {
            if (_isFocused == value) return;
            _isFocused = value;
            RaiseVisualChanges();
        }
    }

    public void UpdateTheme(GraphiteTheme theme)
    {
        _theme = theme;
        RaiseVisualChanges();
    }

    private void RaiseVisualChanges()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFocused)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FocusVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DateVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBackground)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PrimaryBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SecondaryBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TertiaryBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccentBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccentTextBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StarBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SeparatorBrush)));
    }

    public Visibility FocusVisibility => _isFocused ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DateVisibility => _isFocused ? Visibility.Collapsed : Visibility.Visible;
    public Brush RowBackground => _isFocused ? _theme.FocusFillBrush : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    public Brush PrimaryBrush => IsUnread ? _theme.TextBrush : _theme.Text2Brush;
    public Brush SecondaryBrush => _theme.Text2Brush;
    public Brush TertiaryBrush => _theme.Text3Brush;
    public Brush AccentBrush => _theme.AccentBrush;
    public Brush AccentTextBrush => _theme.AccentTextBrush;
    public Brush StarBrush => _theme.StarBrush;
    public Brush SeparatorBrush => _theme.Line2Brush;
    public FontWeight RowWeight => IsUnread ? FontWeights.SemiBold : FontWeights.Normal;
}

/// <summary>
/// Virtualized random-access IList backing WinUI 3 ListView.
/// Pages 100 rows at a time from the Rust core with a bounded 16-page LRU cache,
/// so a 100k-message mailbox never loads whole mailboxes across FFI.
/// </summary>
public sealed class PagedThreadSource : IList, INotifyCollectionChanged
{
    public const int PageSize = 100;
    private const int MaxCachedPages = 16;

    private readonly Core _core;
    private readonly ListSort _sort = new(SortKey.Date, false);
    private string _query;
    private GraphiteTheme _theme;
    private int _count;
    private int _focusedIndex = -1;

    private readonly Dictionary<int, ThreadItem[]> _pages = new();
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruNodes = new();

    public int PagesFetched { get; private set; }

    public PagedThreadSource(Core core, string query, GraphiteTheme theme)
    {
        _core = core;
        _query = query;
        _theme = theme;
        Reload(query);
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public string Query => _query;
    public int FocusedIndex => _focusedIndex;
    public int CachedPageCount => _pages.Count;

    public void Reload(string query)
    {
        _query = query;
        _pages.Clear();
        _lru.Clear();
        _lruNodes.Clear();
        _focusedIndex = -1;
        _count = (int)_core.ListCount(_query, _sort);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void SetTheme(GraphiteTheme theme)
    {
        _theme = theme;
        foreach (var page in _pages.Values)
        {
            foreach (var item in page) item.UpdateTheme(theme);
        }
    }

    public void SetFocusedIndex(int index)
    {
        if (index == _focusedIndex) return;
        int prev = _focusedIndex;
        _focusedIndex = index;
        if (TryGetCached(prev, out var prevItem)) prevItem.IsFocused = false;
        if (TryGetCached(index, out var nextItem)) nextItem.IsFocused = true;
    }

    public ThreadItem? GetItem(int index)
    {
        if (index < 0 || index >= _count) return null;
        int pageIndex = index / PageSize;
        int offsetInPage = index - pageIndex * PageSize;
        var page = GetOrFetchPage(pageIndex);
        return offsetInPage < page.Length ? page[offsetInPage] : null;
    }

    private bool TryGetCached(int index, out ThreadItem item)
    {
        item = null!;
        if (index < 0 || index >= _count) return false;
        int pageIndex = index / PageSize;
        int offset = index - pageIndex * PageSize;
        if (_pages.TryGetValue(pageIndex, out var page) && offset < page.Length)
        {
            item = page[offset];
            return true;
        }
        return false;
    }

    private ThreadItem[] GetOrFetchPage(int pageIndex)
    {
        if (_pages.TryGetValue(pageIndex, out var cached))
        {
            Touch(pageIndex);
            return cached;
        }

        uint offset = (uint)(pageIndex * PageSize);
        var rows = _core.QueryPage(_query, _sort, offset, PageSize);
        PagesFetched++;
        var items = new ThreadItem[rows.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            int globalIdx = pageIndex * PageSize + i;
            items[i] = new ThreadItem(rows[i], _theme, globalIdx == _focusedIndex);
        }

        _pages[pageIndex] = items;
        var node = _lru.AddFirst(pageIndex);
        _lruNodes[pageIndex] = node;

        while (_pages.Count > MaxCachedPages && _lru.Last is { } oldest)
        {
            int evict = oldest.Value;
            _lru.RemoveLast();
            _lruNodes.Remove(evict);
            _pages.Remove(evict);
        }

        return items;
    }

    private void Touch(int pageIndex)
    {
        if (_lruNodes.TryGetValue(pageIndex, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    // IList implementation for WinUI 3 ListView virtualization
    public int Count => _count;
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    public object? this[int index]
    {
        get => GetItem(index);
        set => throw new NotSupportedException();
    }

    public int IndexOf(object? value)
    {
        if (value is not ThreadItem target) return -1;
        foreach (var (pageIndex, page) in _pages)
        {
            for (int i = 0; i < page.Length; i++)
            {
                if (ReferenceEquals(page[i], target) || page[i].ThreadId == target.ThreadId)
                    return pageIndex * PageSize + i;
            }
        }
        return -1;
    }

    public bool Contains(object? value) => IndexOf(value) >= 0;

    public IEnumerator GetEnumerator()
    {
        for (int i = 0; i < _count; i++)
        {
            yield return GetItem(i);
        }
    }

    public void CopyTo(Array array, int index) => throw new NotSupportedException();
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
