namespace BeastSpace.Core;

public static class PhysicalSources
{
    // После перенумерации явное имя второго экрана может совпасть с основным.
    // Исправляем только однозначную коллизию полного набора дисплеев.
    public static void Resolve(IEnumerable<ScreenConfig> screens, string[] primaryFirst)
    {
        var physical = screens.Where(s => s.Enabled && s.Source == ScreenSource.Physical).ToArray();
        if (physical.Length != primaryFirst.Length || physical.Length < 2 ||
            physical.Count(s => s.SourceName == "") != 1) return;
        var collisions = physical.Where(s => s.SourceName == primaryFirst[0]).ToArray();
        if (collisions.Length != 1) return;
        var free = primaryFirst.Skip(1).Except(physical.Select(s => s.SourceName)).ToArray();
        if (free.Length == 1) collisions[0].SourceName = free[0];
    }
}
