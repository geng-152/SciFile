using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SciFile.App.ViewModels;

public sealed class FieldCellMap : INotifyPropertyChanged
{
    private readonly Dictionary<long, string> _values = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    [IndexerName("Item")]
    public string this[long fieldId]
    {
        get => _values.TryGetValue(fieldId, out string? v) ? v : string.Empty;
        set
        {
            if (!_values.TryGetValue(fieldId, out string? existing) || existing != value)
            {
                _values[fieldId] = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            }
        }
    }

    public void ApplyBatch(IReadOnlyDictionary<long, string> map)
    {
        foreach (var pair in map)
        {
            _values[pair.Key] = pair.Value;
        }
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }
}
