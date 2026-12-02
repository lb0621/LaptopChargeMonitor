using ChargeMonitor.Core.Models;

namespace ChargeMonitor.Core.History;

/// <summary>固定容量的环形缓冲，默认存 60 分钟 @1s，内存约 1 MB，不随运行时长增长。</summary>
public sealed class HistoryBuffer
{
    private readonly PowerSnapshot[] _items;
    private int _start;
    private int _count;

    public HistoryBuffer(int capacity = 3600)
    {
        Capacity = Math.Max(60, capacity);
        _items = new PowerSnapshot[Capacity];
    }

    public int Capacity { get; }
    public int Count => _count;

    public void Add(PowerSnapshot snapshot)
    {
        int index = (_start + _count) % Capacity;
        _items[index] = snapshot;

        if (_count < Capacity)
            _count++;
        else
            _start = (_start + 1) % Capacity;
    }

    /// <summary>按时间正序返回副本。</summary>
    public List<PowerSnapshot> ToList()
    {
        var list = new List<PowerSnapshot>(_count);
        for (int i = 0; i < _count; i++)
            list.Add(_items[(_start + i) % Capacity]);
        return list;
    }

    public void Clear()
    {
        Array.Clear(_items, 0, _items.Length);
        _start = 0;
        _count = 0;
    }
}
