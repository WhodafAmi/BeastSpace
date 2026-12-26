using System.Numerics;
using BeastSpace.Core;
using BeastSpace.Platform;
using Xunit;

namespace BeastSpace.Tests;

public class LevelGuardTests
{
    /// <summary>Beast глазами программы: кнопка сразу меняет настройку и только потом сообщает о ней, на краю шкалы молчит, на команды не отвечает.</summary>
    private sealed class Beast : GlassesLink
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<ushort, int> _values = new() { [0x122] = 5, [0x201] = 7, [0x330] = 3, [0x143] = 0 };
        private readonly Dictionary<ushort, int> _max = new() { [0x122] = 8, [0x201] = 15, [0x330] = 8, [0x143] = 1 };
        /// <summary>Сколько ближайших команд потеряется.</summary>
        public int Lose;
        public bool Held;
        public int this[ushort id] { get { lock (_gate) return _values[id]; } set { lock (_gate) _values[id] = value; } }

        public void Press(ushort id, int by)
        {
            int value;
            lock (_gate)
            {
                value = Math.Clamp(_values[id] + by, 0, _max[id]);
                if (value == _values[id]) return;
                _values[id] = value;
            }
            OnReported((ushort)(0x7000 + id), value);
        }

        public override async Task PostAsync(ushort id, byte[] payload)
        {
            if (Interlocked.Decrement(ref Lose) >= 0) return;
            await Task.Delay(5);
            this[id] = payload[0];
        }
        public override async Task<VitureFrame?> RequestAsync(ushort id, byte[] payload, int timeoutMs = 800)
        {
            await Task.Delay(2);
            return id >= 0x3000 ? new VitureFrame((ushort)(id + 0x2000), [0, (byte)this[(ushort)(id - 0x3000)]]) : throw new InvalidOperationException("Возврат не должен ждать ответа.");
        }
        public override Task HoldButtonsAsync(bool on) { Held = on; return Task.CompletedTask; }

        public override int ProductId => 0x1201;
        public override double ImuRate => 500;
        public override bool ImuRunning => true;
        public override float Temperature => 30;
        public override bool BiasReady => true;
        public override Vector3 GyroBias => default;
        public override HeadPose Pose => default;
        public override SensorAdjustment? Adjustment => null;
        public override Task<bool> StartImuAsync(int rateCode) => Task.FromResult(true);
        public override void Recalibrate() { }
        public override Task<bool> AdjustAsync(SensorAdjustment adjustment) => Task.FromResult(false);
        public override void Dispose() { }
    }

    private const ushort Light = 0x122, Sound = 0x201, Film = 0x330, Dof = 0x143;

    private static async Task<(Beast Beast, LevelGuard Guard, List<GlassesButton> Seen)> StartAsync(int light = 5)
    {
        var beast = new Beast { [Light] = light };
        var guard = new LevelGuard { SettleMs = 40 };
        var seen = new List<GlassesButton>();
        beast.Reported += (id, value) => { if (guard.OnReport(beast, id, value) is { } p) lock (seen) seen.Add(p.Button); };
        await guard.StartAsync(beast);
        return (beast, guard, seen);
    }

    [Fact]
    public async Task Buttons_click_and_the_settings_stay()
    {
        var (beast, guard, seen) = await StartAsync();
        await guard.HoldAsync(beast);
        Assert.True(beast.Held);
        beast.Press(Light, 1);
        await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.Equal(5, beast[Light]);
        // Быстрая серия: второе нажатие раньше возврата.
        beast.Press(Light, 1);
        beast.Press(Light, 1);
        beast.Press(Film, -1);
        beast.Press(Sound, -1);
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Equal((5, 3, 7), (beast[Light], beast[Film], beast[Sound]));
        Assert.Equal([GlassesButton.LeftPlus, GlassesButton.LeftPlus, GlassesButton.LeftPlus, GlassesButton.RightMinus, GlassesButton.LeftMinus], seen);
    }

    [Fact]
    public async Task Lost_command_is_repeated()
    {
        var (beast, guard, _) = await StartAsync();
        await guard.HoldAsync(beast);
        beast.Lose = 2;
        beast.Press(Film, 1);
        Assert.Equal(4, beast[Film]);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.Equal(3, beast[Film]);
    }

    [Fact]
    public async Task First_press_right_after_the_mode_starts_is_a_press_too()
    {
        var (beast, guard, seen) = await StartAsync();
        var hold = guard.HoldAsync(beast);
        beast.Press(Light, 1);
        await hold;
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Equal([GlassesButton.LeftPlus], seen);
        Assert.Equal(5, beast[Light]);
    }

    [Fact]
    public async Task At_the_edge_buttons_still_work_and_the_edge_comes_back()
    {
        var (beast, guard, seen) = await StartAsync(8);
        await guard.HoldAsync(beast);
        Assert.Equal(7, beast[Light]);
        beast.Press(Light, 1);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await guard.ReleaseAsync(beast);
        // Запоздалое эхо возврата не становится выбором человека.
        guard.OnReport(beast, VitureProtocol.ReportBrightness, 7);
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Equal([GlassesButton.LeftPlus], seen);
        Assert.Equal(8, beast[Light]);
        Assert.False(beast.Held);
    }

    [Fact]
    public async Task Outside_the_modes_buttons_are_ordinary()
    {
        var (beast, guard, seen) = await StartAsync();
        beast.Press(Light, 1);
        beast.Press(Film, 1);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Empty(seen);
        Assert.Equal((6, 4), (beast[Light], beast[Film]));
        await guard.HoldAsync(beast);
        // Ползунок в окне — выбор человека, его не отменяют.
        beast[Light] = 3;
        guard.OnSent(beast, VitureProtocol.SetBrightness, 3);
        beast.Press(Light, -1);
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Equal((3, 4), (beast[Light], beast[Film]));
        // R1 включает встроенный 3DoF — он тоже гаснет.
        beast.Press(Dof, 1);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.Equal(0, beast[Dof]);
        Assert.Equal([GlassesButton.LeftMinus, GlassesButton.Mode], seen);
    }

    [Fact]
    public async Task One_volume_press_heard_twice_is_one_click()
    {
        var (beast, guard, seen) = await StartAsync();
        Assert.Null(guard.OnReport(beast, VitureProtocol.SystemVolume, 1));
        await guard.HoldAsync(beast);
        void System(int up) { if (guard.OnReport(beast, VitureProtocol.SystemVolume, up) is { } p) seen.Add(p.Button); }
        beast.Press(Sound, 1);
        System(1);
        System(0);
        beast.Press(Sound, -1);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal([GlassesButton.LeftPlus, GlassesButton.LeftMinus], seen);
        Assert.Equal(7, beast[Sound]);
        // Два быстрых щелчка, пришедшие только из Windows, остаются двойным щелчком.
        System(1);
        System(1);
        Assert.Equal(4, seen.Count);
    }
}
