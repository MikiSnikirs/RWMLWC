using System.Collections.Generic;
using System.Linq;

namespace RWMLWC.Shared;

/// <summary>Чем список модов игрока отличается от списка сессии: отсутствующие, лишние, порядок.</summary>
public sealed class ModListDiff
{
    /// <summary>Есть в сессии, нет у игрока.</summary>
    public List<string> Missing { get; } = new();
    /// <summary>Есть у игрока, нет в сессии.</summary>
    public List<string> Extra { get; } = new();
    /// <summary>Общие моды стоят в другом порядке.</summary>
    public bool OrderDiffers { get; private set; }

    public bool Same => Missing.Count == 0 && Extra.Count == 0 && !OrderDiffers;

    public static ModListDiff Compare(IReadOnlyList<string> session, IReadOnlyList<string> mine)
    {
        var d = new ModListDiff();
        var s = new HashSet<string>(session);
        var m = new HashSet<string>(mine);
        d.Missing.AddRange(session.Where(id => !m.Contains(id)));
        d.Extra.AddRange(mine.Where(id => !s.Contains(id)));
        d.OrderDiffers = !session.Where(m.Contains).SequenceEqual(mine.Where(s.Contains));
        return d;
    }

    /// <summary>Коротко для игрока, например «нет у вас: 1, лишние: 2, другой порядок».</summary>
    public string Summary()
    {
        var parts = new List<string>();
        if (Missing.Count > 0) parts.Add("нет у вас: " + Missing.Count);
        if (Extra.Count > 0) parts.Add("лишние: " + Extra.Count);
        if (OrderDiffers) parts.Add("другой порядок");
        return string.Join(", ", parts);
    }
}
