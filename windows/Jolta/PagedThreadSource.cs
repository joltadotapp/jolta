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
    public ThreadRow Row { get; private set; }
    private bool _isFocused;
    private bool _isPicked;
    private bool _listHasKeyboard;
    private GraphiteTheme _theme;

    public ThreadItem(ThreadRow row, GraphiteTheme theme, bool isFocused, bool isPicked, bool listHasKeyboard)
    {
        Row = row;
        _theme = theme;
        _isFocused = isFocused;
        _isPicked = isPicked;
        _listHasKeyboard = listHasKeyboard;
    }

    public bool UpdateRow(ThreadRow row)
    {
        if (Equals(Row, row)) return false;
        Row = row;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        return true;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public long ThreadId => Row.ThreadId;
    public bool IsUnread => Row.UnreadCount > 0;
    public bool IsVip => Row.Vip;
    public string SenderDisplay => string.IsNullOrEmpty(Row.FromName) ? Row.FromAddr : Row.FromName;
    public string CountDisplay => Row.MessageCount > 1 ? Row.MessageCount.ToString() : "";
    public Visibility CountVisibility => Row.MessageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
    public string SubjectDisplay => string.IsNullOrEmpty(Row.Subject) ? "(no subject)" : Row.Subject;
    public string SnippetDisplay => string.IsNullOrEmpty(Row.Snippet) ? "" : "  " + Row.Snippet;
    public string DateDisplay => GraphiteTheme.ShortDate(Row.Date);
    public Visibility StarVisibility => Row.Flagged ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClipVisibility => Row.HasAttachments ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NeedsReplyVisibility => Row.NeedsReply ? Visibility.Visible : Visibility.Collapsed;

    public string InvitationChipText => Row.Invitation switch
    {
        InvitationState.Unanswered => "RSVP",
        InvitationState.Answered a => a.Response switch
        {
            EventResponse.Accepted => "Accepted",
            EventResponse.Tentative => "Maybe",
            EventResponse.Declined => "Declined",
            _ => "Invited",
        },
        InvitationState.Cancelled => "Cancelled",
        _ => "",
    };

    public Visibility InvitationChipVisibility =>
        !string.IsNullOrEmpty(InvitationChipText) ? Visibility.Visible : Visibility.Collapsed;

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

    public bool IsPicked
    {
        get => _isPicked;
        set
        {
            if (_isPicked == value) return;
            _isPicked = value;
            RaiseVisualChanges();
        }
    }

    public bool ListHasKeyboard
    {
        get => _listHasKeyboard;
        set
        {
            if (_listHasKeyboard == value) return;
            _listHasKeyboard = value;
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
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPicked)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowsCaret)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FocusVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(KeyHintsVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DateVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UnreadDotVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VipVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBackground)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PickBorder)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PrimaryBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SecondaryBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TertiaryBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccentBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccentTextBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StarBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SeparatorBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChipBorderBrush)));
    }

    public bool ShowsCaret => _isFocused && _listHasKeyboard;
    public Visibility FocusVisibility => ShowsCaret ? Visibility.Visible : Visibility.Collapsed;
    public Visibility KeyHintsVisibility => ShowsCaret && !_isPicked ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DateVisibility => KeyHintsVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    // Lead slot priority matches macOS: caret > VIP seal > unread dot.
    public Visibility VipVisibility => !ShowsCaret && IsVip ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnreadDotVisibility => !ShowsCaret && !IsVip && IsUnread ? Visibility.Visible : Visibility.Collapsed;

    public Brush RowBackground => (_isFocused || _isPicked) ? _theme.FocusFillBrush : _theme.TransparentBrush;
    public Brush PickBorder => _isPicked ? _theme.AccentBrush : _theme.TransparentBrush;
    public Brush PrimaryBrush => IsUnread ? _theme.TextBrush : _theme.Text2Brush;
    public Brush SecondaryBrush => _theme.Text2Brush;
    public Brush TertiaryBrush => _theme.Text3Brush;
    public Brush AccentBrush => _theme.AccentBrush;
    public Brush AccentTextBrush => _theme.AccentTextBrush;
    public Brush StarBrush => _theme.StarBrush;
    public Brush SeparatorBrush => _theme.Line2Brush;
    public Brush ChipBorderBrush => _theme.LineBrush;
    public FontWeight SubjectWeight => IsUnread ? FontWeights.SemiBold : FontWeights.Medium;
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
    private ListSort _sort = new(SortKey.Date, false);
    private string _query;
    private GraphiteTheme _theme;
    private int _count;
    private int _focusedIndex = -1;
    private bool _listHasKeyboard = true;
    private readonly HashSet<long> _pickedThreadIds = new();

    private readonly Dictionary<int, ThreadItem[]> _pages = new();
    private readonly LinkedList<int> _lru = new();
    private readonly Dictionary<int, LinkedListNode<int>> _lruNodes = new();

    public int PagesFetched { get; private set; }

    public PagedThreadSource(Core core, string query, ListSort sort, GraphiteTheme theme)
    {
        _core = core;
        _query = query;
        _sort = sort;
        _theme = theme;
        Reload(query, sort);
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public string Query => _query;
    public ListSort Sort => _sort;
    public int FocusedIndex => _focusedIndex;
    public int CachedPageCount => _pages.Count;
    public IReadOnlyCollection<long> PickedThreadIds => _pickedThreadIds;

    public void Reload(string query, ListSort? sort = null)
    {
        _query = query;
        if (sort is not null) _sort = sort;
        _pages.Clear();
        _lru.Clear();
        _lruNodes.Clear();
        _focusedIndex = -1;
        _count = (int)_core.ListCount(_query, _sort);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    /// <summary>
    /// Refreshes the list without firing a destructive CollectionChanged.Reset whenever
    /// possible (same count, or incremental growth/shrinkage during background sync and
    /// everyday triage). Keeps WinUI 3 ListView containers alive with zero flicker.
    /// Returns true only if a full Reset was required.
    /// </summary>
    public bool RefreshInPlace()
    {
        int oldCount = _count;
        int newCount = (int)_core.ListCount(_query, _sort);
        int delta = newCount - oldCount;

        // Large structural jump (e.g. > 200 rows added or > 20 removed at once): full Reset.
        if (delta > 200 || delta < -20 || oldCount == 0 || newCount == 0)
        {
            if (oldCount == 0 && newCount == 0) return false;
            _pages.Clear();
            _lru.Clear();
            _lruNodes.Clear();
            _focusedIndex = -1;
            _count = newCount;
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return true;
        }

        // 1. Update all currently cached pages in place from fresh core data.
        var cachedIndices = _pages.Keys.OrderBy(k => k).ToArray();
        var freshTailItems = new Dictionary<int, ThreadItem>();
        var removedTailItems = new Dictionary<int, ThreadItem>();
        foreach (int pageIndex in cachedIndices)
        {
            if (!_pages.TryGetValue(pageIndex, out var existing)) continue;
            uint offset = (uint)(pageIndex * PageSize);
            if (offset >= newCount)
            {
                for (int i = 0; i < existing.Length; i++) removedTailItems[pageIndex * PageSize + i] = existing[i];
                EvictPage(pageIndex);
                continue;
            }

            var freshRows = _core.QueryPage(_query, _sort, offset, PageSize);
            PagesFetched++;

            int overlap = Math.Min(existing.Length, freshRows.Length);
            for (int i = 0; i < overlap; i++)
            {
                existing[i].UpdateRow(freshRows[i]);
                existing[i].IsPicked = _pickedThreadIds.Contains(freshRows[i].ThreadId);
            }

            if (freshRows.Length != existing.Length)
            {
                for (int i = overlap; i < existing.Length; i++) removedTailItems[pageIndex * PageSize + i] = existing[i];
                var resized = new ThreadItem[freshRows.Length];
                Array.Copy(existing, resized, overlap);
                for (int i = overlap; i < freshRows.Length; i++)
                {
                    int globalIdx = pageIndex * PageSize + i;
                    var added = new ThreadItem(
                        freshRows[i],
                        _theme,
                        isFocused: globalIdx == _focusedIndex,
                        isPicked: _pickedThreadIds.Contains(freshRows[i].ThreadId),
                        listHasKeyboard: _listHasKeyboard);
                    resized[i] = added;
                    freshTailItems[globalIdx] = added;
                }
                _pages[pageIndex] = resized;
            }
        }

        // 2. Incrementally notify WinUI 3 ListView of tail additions/removals so visible containers never tear down.
        if (delta > 0)
        {
            for (int i = oldCount; i < newCount; i++)
            {
                _count = i + 1;
                var item = freshTailItems.TryGetValue(i, out var ready) ? ready : GetItem(i);
                CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, item, i));
            }
        }
        else if (delta < 0)
        {
            for (int i = oldCount - 1; i >= newCount; i--)
            {
                removedTailItems.TryGetValue(i, out var removed);
                _count = i;
                CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, i));
            }
            if (_focusedIndex >= _count) _focusedIndex = _count - 1;
        }

        return false;
    }

    private void EvictPage(int pageIndex)
    {
        if (_lruNodes.TryGetValue(pageIndex, out var node))
        {
            _lru.Remove(node);
            _lruNodes.Remove(pageIndex);
        }
        _pages.Remove(pageIndex);
    }

    public void SetTheme(GraphiteTheme theme)
    {
        _theme = theme;
        foreach (var page in _pages.Values)
        {
            foreach (var item in page) item.UpdateTheme(theme);
        }
    }

    public void SetListHasKeyboard(bool hasKeyboard)
    {
        if (_listHasKeyboard == hasKeyboard) return;
        _listHasKeyboard = hasKeyboard;
        foreach (var page in _pages.Values)
        {
            foreach (var item in page) item.ListHasKeyboard = hasKeyboard;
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

    public void SetPickedThreadIds(IEnumerable<long> threadIds)
    {
        _pickedThreadIds.Clear();
        foreach (var id in threadIds) _pickedThreadIds.Add(id);
        foreach (var page in _pages.Values)
        {
            foreach (var item in page) item.IsPicked = _pickedThreadIds.Contains(item.ThreadId);
        }
    }

    public bool TogglePickedAt(int index)
    {
        var item = GetItem(index);
        if (item is null) return false;
        if (!_pickedThreadIds.Remove(item.ThreadId))
        {
            _pickedThreadIds.Add(item.ThreadId);
        }
        item.IsPicked = _pickedThreadIds.Contains(item.ThreadId);
        return item.IsPicked;
    }

    public void ClearPicked()
    {
        if (_pickedThreadIds.Count == 0) return;
        _pickedThreadIds.Clear();
        foreach (var page in _pages.Values)
        {
            foreach (var item in page) item.IsPicked = false;
        }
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
            items[i] = new ThreadItem(
                rows[i],
                _theme,
                isFocused: globalIdx == _focusedIndex,
                isPicked: _pickedThreadIds.Contains(rows[i].ThreadId),
                listHasKeyboard: _listHasKeyboard);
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
