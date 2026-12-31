using System.Collections;
using System.Collections.Specialized;

namespace NAITool;

public enum HistoryPage { None, Newer, Older }

public readonly record struct HistoryLocation(string? Date, string? Path = null, string? PendingId = null, int? CatalogIndex = null);

public sealed record HistoryRow(int Version, int CatalogIndex, string DateLabel, bool IsSeparator, IReadOnlyList<HistoryListItem> Items)
{
    public HistoryLocation Location
    {
        get
        {
            var first = Items.FirstOrDefault();
            return new HistoryLocation(DateLabel, first?.FilePath, first?.PendingId, CatalogIndex);
        }
    }
}

/// <summary>
/// Random-access data virtualization for the single shared ListView. Only requested rows are
/// materialized. IList indices are relative to FirstRow. Row identity and lookups use
/// catalog indices so prepending a page never renumbers cached or visible rows.
/// The gallery uses several cells per virtualized row, keeping full-width date separators.
/// All mutation and access is owned by the UI thread.
/// </summary>
public sealed class HistoryRowSource : IList, INotifyCollectionChanged
{
    private sealed record Group(string Date, string[] Files, HistoryListItem[] Pending, int Start, int Count);
    public const int PageSize = 64;
    public const int CacheLimit = 256;
    private readonly List<Group> _groups = [];
    private readonly Dictionary<string, Group> _groupsByDate = new(StringComparer.Ordinal);
    private readonly Dictionary<int, HistoryRow> _cache = [];
    private readonly Queue<int> _cacheOrder = [];
    private int _version;
    private int _columns = 1;
    private double _cellWidth = 220;
    private double _cellHeight = 140;
    public int FirstRow { get; private set; }
    public int Count { get; private set; }
    public int TotalCount { get; private set; }
    public bool HasNewer => FirstRow > 0;
    public bool HasOlder => FirstRow + Count < TotalCount;
    public int CachedRowCount => _cache.Count;
    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public void Reset(HistoryFileIndex files, IEnumerable<HistoryListItem> pending, int columns, double cellWidth, double cellHeight = 140,
        int loadedRows = int.MaxValue, HistoryLocation? focus = null)
    {
        bool sameColumns = _columns == Math.Max(1, columns);
        int previousCount = Count;
        _version++;
        _columns = Math.Max(1, columns);
        _cellWidth = Math.Max(24, cellWidth);
        _cellHeight = Math.Max(24, cellHeight);
        _groups.Clear();
        _groupsByDate.Clear();
        _cache.Clear();
        _cacheOrder.Clear();
        Count = 0;
        TotalCount = 0;
        var pendingByDate = pending.GroupBy(item => item.DateKey!).ToDictionary(group => group.Key, group => group.ToArray());
        var filesByDate = files.Days.ToDictionary(day => day.Date, day => day.Files);
        var dates = filesByDate.Keys.Union(pendingByDate.Keys).OrderByDescending(date => date, StringComparer.Ordinal);
        foreach (var date in dates)
        {
            var paths = filesByDate.GetValueOrDefault(date) ?? [];
            var waiting = pendingByDate.GetValueOrDefault(date) ?? [];
            int items = checked(paths.Length + waiting.Length);
            int rows = 1 + (items - 1) / _columns;
            var group = new Group(date, paths, waiting, TotalCount, rows + 1);
            _groups.Add(group);
            _groupsByDate.Add(date, group);
            TotalCount = checked(TotalCount + group.Count);
        }
        int target = focus is { } location ? Locate(location) : 0;
        // Preserve the loaded span across insertions and deletions. Date jumps and
        // column changes instead open one page on either side of the new position.
        int previousIndex = (focus?.CatalogIndex ?? -1) - FirstRow;
        if (sameColumns && (uint)previousIndex < (uint)previousCount)
        {
            FirstRow = Math.Max(0, target - previousIndex);
            Count = Math.Min(TotalCount - FirstRow, Math.Max(loadedRows, previousCount));
        }
        else
        {
            OpenWindow(target, Math.Max(0, loadedRows));
        }
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void OpenWindow(int target, int pageSize)
    {
        FirstRow = Math.Max(0, target - pageSize);
        Count = target - FirstRow + Math.Min(TotalCount - target, pageSize);
    }

    public int Locate(HistoryLocation location)
    {
        if (TotalCount == 0) return 0;
        int index = FindRow(location.Path, location.PendingId, location.Date);
        if (index >= 0) return index;
        if (location.CatalogIndex is int previous) return Math.Clamp(previous, 0, TotalCount - 1);
        if (location.Date == null) return 0;
        // Today may be empty, or the selected day may have no favorites.
        return (_groups.FirstOrDefault(group => string.CompareOrdinal(group.Date, location.Date) <= 0)
            ?? _groups[^1]).Start;
    }

    public void ResizeCells(double width, double height)
    {
        _cellWidth = Math.Max(24, width);
        _cellHeight = Math.Max(24, height);
        foreach (var row in _cache.Values)
            foreach (var item in row.Items) item.Resize(_cellWidth, _cellHeight);
    }

    // Prefetch two visible screens. The pixel extent is only an estimate for mixed-height rows.
    public HistoryPage NeededPage(int firstVisible, int lastVisible)
    {
        if (firstVisible < 0 || lastVisible < firstVisible || lastVisible >= Count) return HistoryPage.None;
        long threshold = 2L * (lastVisible - firstVisible + 1);
        int remaining = Count - lastVisible - 1;
        if (HasNewer && firstVisible <= threshold && (!HasOlder || firstVisible <= remaining))
            return HistoryPage.Newer;
        return HasOlder && remaining <= threshold ? HistoryPage.Older : HistoryPage.None;
    }

    // FindRow searches the entire catalog. Keyboard navigation and restored anchors can
    // target a row before the next viewport-driven page has been appended.
    public HistoryRow GetScrollTarget(int catalogIndex)
    {
        if ((uint)catalogIndex >= (uint)TotalCount) throw new ArgumentOutOfRangeException(nameof(catalogIndex));
        int index = catalogIndex - FirstRow;
        if (index < -PageSize || index - Count >= PageSize)
        {
            // A distant keyboard target must not emit thousands of individual additions.
            OpenWindow(catalogIndex, PageSize);
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
        else if (index < 0) LoadPage(HistoryPage.Newer, -index);
        else if (index >= Count) LoadPage(HistoryPage.Older, index - Count + 1);
        return GetRow(catalogIndex - FirstRow);
    }

    public void LoadPage(HistoryPage page, int rows = PageSize)
    {
        if (page == HistoryPage.None) return;
        bool prepend = page == HistoryPage.Newer;
        int additions = Math.Min(rows, prepend ? FirstRow : TotalCount - FirstRow - Count);
        for (int i = 0; i < additions; i++)
        {
            if (prepend) FirstRow--;
            int index = prepend ? 0 : Count;
            Count++;
            // Individual additions are supported by WinUI's collection adapter; no Reset
            // or range notification that could recycle the already displayed images.
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, GetRow(index), index));
        }
    }

    public HistoryRow GetRow(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        int catalogIndex = FirstRow + index;
        if (_cache.TryGetValue(catalogIndex, out var cached)) return cached;
        int lo = 0, hi = _groups.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (_groups[mid].Start <= catalogIndex) lo = mid;
            else hi = mid - 1;
        }
        var group = _groups[lo];
        int row = catalogIndex - group.Start - 1;
        var cells = new List<HistoryListItem>(_columns);
        if (row >= 0)
        {
            int start = row * _columns;
            int end = Math.Min(start + _columns, group.Pending.Length + group.Files.Length);
            for (int i = start; i < end; i++)
            {
                // Snapshot pending state so resizing never mutates items in still-realized old rows.
                var item = i < group.Pending.Length
                    ? HistoryListItem.CreatePending(group.Pending[i].PendingId!, group.Date, _cellWidth, _cellHeight)
                    : HistoryListItem.CreateThumbnail(group.Files[i - group.Pending.Length], _cellWidth, _cellHeight);
                cells.Add(item);
            }
        }
        var result = new HistoryRow(_version, catalogIndex, group.Date, row < 0, cells);
        _cache.Add(catalogIndex, result);
        _cacheOrder.Enqueue(catalogIndex);
        while (_cache.Count > CacheLimit) _cache.Remove(_cacheOrder.Dequeue());
        return result;
    }

    public int FindRow(string? path, string? pendingId = null, string? date = null)
    {
        date ??= path == null ? null : Path.GetFileName(Path.GetDirectoryName(path));
        if (date == null || !_groupsByDate.TryGetValue(date, out var group)) return -1;
        if (pendingId != null)
        {
            int pendingIndex = Array.FindIndex(group.Pending, item => item.PendingId == pendingId);
            if (pendingIndex >= 0) return group.Start + 1 + pendingIndex / _columns;
            if (path == null) return -1;
        }
        if (path == null) return group.Start;
        int index = Array.FindIndex(group.Files, file => string.Equals(file, path, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? -1 : group.Start + 1 + (group.Pending.Length + index) / _columns;
    }

    public object? this[int index] { get => GetRow(index); set => throw new NotSupportedException(); }
    public int IndexOf(object? value)
    {
        if (value is not HistoryRow row || row.Version != _version) return -1;
        int index = row.CatalogIndex - FirstRow;
        return (uint)index < (uint)Count ? index : -1;
    }
    public bool Contains(object? value) => IndexOf(value) >= 0;
    public bool IsReadOnly => true;
    public bool IsFixedSize => false;
    public bool IsSynchronized => false;
    public object SyncRoot => this;
    public IEnumerator GetEnumerator() { for (int i = 0; i < Count; i++) yield return GetRow(i); }
    public void CopyTo(Array array, int index) { for (int i = 0; i < Count; i++) array.SetValue(GetRow(i), index + i); }
    public int Add(object? value) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, object? value) => throw new NotSupportedException();
    public void Remove(object? value) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
