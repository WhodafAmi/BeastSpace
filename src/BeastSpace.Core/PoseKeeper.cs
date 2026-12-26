using System.Numerics;
using BeastSpace.Platform;

namespace BeastSpace.Core;

/// <summary>
/// Следит, чтобы экраны не уезжали, когда поза пропадает и появляется снова. После переподключения очков датчик считает поворот
/// от нового нуля, а центр остаётся прежним: без поправки все экраны оказались бы сбоку или за спиной.
/// </summary>
public sealed class PoseKeeper
{
    private HeadPose _last = new(Quaternion.Identity, default, 0, false);
    private bool _seen, _lost;

    /// <returns>Поза для кадра. Пока датчик молчит — последняя известная, с Valid = false.</returns>
    public HeadPose Take(in HeadPose pose, ViewController view, bool includePitch)
    {
        if (!pose.Valid)
        {
            _lost = _seen;
            return _last with { AngularVelocity = default, Valid = false };
        }
        // Вывод мог начаться раньше датчика: настоящий центр известен только сейчас.
        if (!_seen) view.Recenter(pose.Orientation, includePitch);
        else if (_lost) view.Carry(_last.Orientation, pose.Orientation);
        (_seen, _lost, _last) = (true, false, pose);
        return pose;
    }
}

/// <summary>Замечает, что очки надели: пока они лежат на столе, центр указывает куда попало.</summary>
public sealed class WearWatch
{
    /// <summary>Короче — человек только поправил очки, центр остаётся его.</summary>
    public const double Away = 30;
    private bool? _worn;
    private bool _ever;
    private double _since;

    /// <returns>true — очки только что надели, пора взять новый центр.</returns>
    public bool Update(bool worn, double now)
    {
        if (worn == _worn) return false;
        bool put = worn && _worn == false && (!_ever || now - _since >= Away);
        (_worn, _since, _ever) = (worn, now, _ever || worn);
        return put;
    }
}
