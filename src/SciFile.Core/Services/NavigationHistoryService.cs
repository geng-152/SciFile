namespace SciFile.Core.Services;

/// <summary>会话内浏览历史；新分支丢弃前进记录，限制容量以免长会话无限增长。</summary>
public sealed class NavigationHistoryService<T>(int capacity = 100)
{
    private readonly List<(string Key, T State)> _entries = [];
    private int _index = -1;
    public bool CanGoBack => _index > 0;
    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;
    public void Clear() { _entries.Clear(); _index = -1; }
    public void Visit(string key, T state)
    {
        if (_index >= 0 && _entries[_index].Key == key) { UpdateCurrent(state); return; }
        if (CanGoForward) _entries.RemoveRange(_index + 1, _entries.Count - _index - 1);
        _entries.Add((key, state));
        if (_entries.Count > Math.Max(2, capacity)) _entries.RemoveAt(0);
        _index = _entries.Count - 1;
    }
    public void UpdateCurrent(T state)
    {
        if (_index >= 0) _entries[_index] = (_entries[_index].Key, state);
    }
    public T Back() => CanGoBack ? _entries[--_index].State : throw new InvalidOperationException("没有后退记录");
    public T Forward() => CanGoForward ? _entries[++_index].State : throw new InvalidOperationException("没有前进记录");
}
