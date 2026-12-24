namespace BeastSpace.Core;

public enum AudioMode { Off, All, Apps }

/// <summary>Куда и какой звук вести.</summary>
public sealed class AudioConfig
{
    public AudioMode Mode { get; set; }
    /// <summary>Пусто — в очки, где бы они ни были подключены; иначе номер устройства вывода этого компьютера.</summary>
    public string Output { get; set; } = "";
    /// <summary>Имена процессов без .exe.</summary>
    public List<string> Apps { get; set; } = [];
    public double Volume { get; set; } = 100;
    /// <summary>Пока звук идёт в наушники, здесь его не слышно.</summary>
    public bool Silence { get; set; } = true;
    /// <summary>Устройство, которое выключила программа: после сбоя его надо включить обратно.</summary>
    public string MutedDevice { get; set; } = "";

    public void Normalize()
    {
        Output ??= "";
        MutedDevice ??= "";
        Apps = [.. (Apps ?? []).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).Take(32)];
        Volume = double.IsFinite(Volume) ? Math.Clamp(Volume, 0, 200) : 100;
        if (!Enum.IsDefined(Mode)) Mode = AudioMode.Off;
    }
}

public readonly record struct ProcessEntry(uint Id, uint Parent, string Name);

public static class AudioApps
{
    /// <summary>
    /// Процессы, с деревьев которых надо брать звук: выбранные по имени, но без потомков уже выбранных —
    /// иначе звук браузера с десятком процессов сложился бы сам с собой.
    /// </summary>
    public static List<uint> Roots(IReadOnlyList<ProcessEntry> processes, IReadOnlyCollection<string> apps, uint self)
    {
        var names = new HashSet<string>(apps, StringComparer.OrdinalIgnoreCase);
        var byId = processes.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First());
        bool Chosen(ProcessEntry p) => names.Contains(p.Name) && p.Id != self;
        bool Covered(ProcessEntry p)
        {
            var seen = new HashSet<uint> { p.Id };
            while (byId.TryGetValue(p.Parent, out var parent) && seen.Add(parent.Id))
            {
                if (Chosen(parent)) return true;
                p = parent;
            }
            return false;
        }
        return [.. processes.Where(p => Chosen(p) && !Covered(p)).Select(p => p.Id).Order()];
    }
}

/// <summary>Складывает звук нескольких программ в порции по 10 мс: стерео, 48 кГц, 16 бит.</summary>
public sealed class AudioMix
{
    public const int Rate = 48000, Channels = 2, Chunk = Rate / 100 * Channels;
    private readonly Dictionary<uint, List<short>> _sources = [];

    public void Add(uint source, ReadOnlySpan<short> samples)
    {
        if (!_sources.TryGetValue(source, out var queue)) _sources[source] = queue = [];
        queue.AddRange(samples);
        // Отставший источник не копит задержку дольше 100 мс.
        if (queue.Count > Chunk * 10) queue.RemoveRange(0, queue.Count - Chunk * 10);
    }

    public void Remove(uint source) => _sources.Remove(source);

    /// <summary>
    /// Порция готова, когда набралась у всех звучащих источников или кто-то ушёл вперёд на 30 мс: молчащая программа
    /// не присылает ничего, и ждать её нельзя.
    /// </summary>
    public bool Take(Span<short> into, float volume)
    {
        int most = 0;
        bool all = true;
        foreach (var q in _sources.Values)
        {
            most = Math.Max(most, q.Count);
            if (q.Count is > 0 and < Chunk) all = false;
        }
        if (most < Chunk || !all && most < Chunk * 3) return false;
        Span<int> sum = stackalloc int[Chunk];
        sum.Clear();
        foreach (var q in _sources.Values)
        {
            int n = Math.Min(Chunk, q.Count);
            for (int i = 0; i < n; i++) sum[i] += q[i];
            q.RemoveRange(0, n);
        }
        for (int i = 0; i < Chunk; i++) into[i] = (short)Math.Clamp((int)MathF.Round(sum[i] * volume), short.MinValue, short.MaxValue);
        return true;
    }
}
