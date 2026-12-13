using System.Collections.Generic;

namespace RmClient.Core.Protocol;

/// <summary>
/// Shared per-layer custom graphic storage enforcing global 24-bit figure name uniqueness across layers 0..9
/// and an atomic per-layer capacity cap of 256 figures.
/// </summary>
public sealed class GraphicLayerStore<T>
{
    public const int MaxFiguresPerLayer = 256;
    private static readonly IReadOnlyDictionary<uint, T> EmptyLayer = new Dictionary<uint, T>();

    private readonly Dictionary<uint, T>[] _layers;

    public GraphicLayerStore()
    {
        _layers = new Dictionary<uint, T>[GraphicCommandReader.MaxLayer + 1];
        for (var i = 0; i < _layers.Length; i++)
        {
            _layers[i] = new Dictionary<uint, T>();
        }
    }

    public int TotalCount
    {
        get
        {
            var total = 0;
            foreach (var layer in _layers)
            {
                total += layer.Count;
            }
            return total;
        }
    }

    public bool CanSet(int layer, uint nameKey) =>
        layer is >= 0 and <= GraphicCommandReader.MaxLayer
        && (_layers[layer].ContainsKey(nameKey) || _layers[layer].Count < MaxFiguresPerLayer);

    public bool TrySet(int layer, uint nameKey, T value)
    {
        if (!CanSet(layer, nameKey))
        {
            return false;
        }

        for (var i = 0; i < _layers.Length; i++)
        {
            if (i != layer)
            {
                _layers[i].Remove(nameKey);
            }
        }

        _layers[layer][nameKey] = value;
        return true;
    }

    public bool Delete(int layer, uint nameKey)
    {
        if (layer is < 0 or > GraphicCommandReader.MaxLayer)
        {
            return false;
        }
        var removed = false;
        for (var i = 0; i < _layers.Length; i++)
        {
            if (_layers[i].Remove(nameKey))
            {
                removed = true;
            }
        }
        return removed;
    }

    public bool ClearLayer(int layer)
    {
        if (layer is < 0 or > GraphicCommandReader.MaxLayer || _layers[layer].Count == 0)
        {
            return false;
        }

        _layers[layer].Clear();
        return true;
    }

    public bool ClearAll()
    {
        var hadAny = false;
        foreach (var layer in _layers)
        {
            if (layer.Count > 0)
            {
                hadAny = true;
                layer.Clear();
            }
        }
        return hadAny;
    }

    public IReadOnlyDictionary<uint, T> GetLayer(int layer) =>
        layer is >= 0 and <= GraphicCommandReader.MaxLayer ? _layers[layer] : EmptyLayer;
}
