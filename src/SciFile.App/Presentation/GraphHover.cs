namespace SciFile.App.Presentation;

// 每个权重对应一个焦点的整个一跳邻域。同一节点在两个邻域中出现时权重相加。
internal sealed class GraphHover
{
    private readonly Dictionary<long, double> _from = [];
    private readonly Dictionary<long, double> _weights = [];
    private long? _candidate;
    private double _due = double.PositiveInfinity;
    private double _start, _duration;
    public long? Target { get; private set; }
    public IReadOnlyDictionary<long, double> Weights => _weights;
    public double Amount => Math.Clamp(_weights.Values.Sum(), 0, 1);
    public bool Animating => _duration > 0;
    public bool Pending => double.IsFinite(_due);
    public double Wait(double now) => Math.Max(1, _due - now);
    public double Opacity(double normal, double weight = 0) =>
        1 - (1 - normal) * Math.Clamp(Amount - weight, 0, 1);

    public void PointAt(long? id, bool far, double now)
    {
        if (_candidate == id) return;
        _candidate = id;
        _due = id == Target ? double.PositiveInfinity :
            now + (id is null ? 95 : far ? 300 : Target.HasValue ? 50 : 0);
    }

    public void Exit(double now, bool dragging)
    {
        _candidate = null;
        _due = double.PositiveInfinity;
        if (Target.HasValue) Begin(null, now, dragging ? 100 : 180);
    }

    public bool Tick(double now)
    {
        if (now >= _due)
        {
            _due = double.PositiveInfinity;
            Begin(_candidate, now, !_candidate.HasValue ? 180 : Target.HasValue ? 100 : 120);
        }
        if (!Animating) return false;
        double t = Math.Clamp((now - _start) / _duration, 0, 1);
        double k = t * t * (3 - 2 * t);
        _weights.Clear();
        if (t < 1)
        {
            foreach (var (id, weight) in _from) _weights[id] = weight * (1 - k);
        }
        if (Target is long current && k > 0) _weights[current] = _weights.GetValueOrDefault(current) + k;
        if (t >= 1) _duration = 0;
        return true;
    }

    private void Begin(long? id, double now, double duration)
    {
        _from.Clear();
        foreach (var (key, value) in _weights) _from[key] = value;
        Target = id;
        _start = now;
        _duration = duration;
    }

    public void Clear()
    {
        _candidate = Target = null;
        _due = double.PositiveInfinity;
        _duration = 0;
        _from.Clear();
        _weights.Clear();
    }
}
