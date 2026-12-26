namespace BeastSpace.Core;

/// <summary>
/// Не даёт бесконечно навязывать дисплею режим, который Windows не держит: каждая попытка перестраивает и заставляет мигать все мониторы.
/// После двух попыток программа работает в том режиме, какой есть.
/// </summary>
public sealed class ModeKeeper
{
    public const int Limit = 2;
    public static readonly TimeSpan Rest = TimeSpan.FromMinutes(10);
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Device, string Mode), (int Tries, DateTime At)> _tries = [];

    /// <returns>Номер попытки или 0, если пробовать больше не надо.</returns>
    public int Try(string device, string mode, DateTime now)
    {
        lock (_gate)
        {
            var (tries, at) = _tries.GetValueOrDefault((device, mode));
            if (tries > 0 && now - at >= Rest) tries = 0;
            if (tries >= Limit) return 0;
            _tries[(device, mode)] = (++tries, now);
            return tries;
        }
    }

    /// <summary>Человек запустил вывод или сменил видеорежим: можно пробовать заново.</summary>
    public void Forget() { lock (_gate) _tries.Clear(); }
}
