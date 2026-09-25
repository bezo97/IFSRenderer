#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

using IFSEngine.Animation.ChannelDrivers;

namespace IFSEngine.Animation;

public class Channel
{
    public string Name { get; set; } = "Unnamed channel";
    public List<Keyframe> Keyframes { get; init; } = [];
    public AudioChannelDriver? AudioChannelDriver { get; set; } = null;
    //TODO: add other channel drivers: clamp, wrap, repeat

    public Channel() { }
    public Channel(string name, Keyframe keyframe)
    {
        Name = name;
        Keyframes.Add(keyframe);
    }

    /// <param name="t">Time of the evaluation in seconds.</param>
    /// <param name="loopPeriod">
    /// When set to animation length, the sections before the first and after the last keyframe are interpolated in a way to make the animation loop seamlessly.
    /// Leave it null to hold the value of the first and the last keyframe outside of their range.
    /// </param>
    public double EvaluateAt(double t, double? loopPeriod = null)
    {
        var keyframes = Keyframes.OrderBy(k => k.t).ToList();
        double eval;

        if (keyframes.Count > 1 && loopPeriod > 0 && (t < keyframes[0].t || t > keyframes[^1].t))
        {//looping animation: outside of the keyframes the value travels from the last keyframe to the first one, a period later
            double period = loopPeriod.Value;
            double secondsSinceLastKeyframe = t - keyframes[^1].t;
            if (t < keyframes[0].t)
                secondsSinceLastKeyframe += period;

            double secondsToTheFirstKeyframeOfTheNextCycle = (keyframes[0].t + period) - keyframes[^1].t;
            eval = Interpolate(keyframes[^1], keyframes[0],
                Math.Clamp(secondsSinceLastKeyframe / secondsToTheFirstKeyframeOfTheNextCycle, 0.0, 1.0),
                keyframes[^2], keyframes[1]);
        }
        else if (t >= keyframes.Last().t)
            eval = keyframes.Last().Value;
        else if (t <= keyframes.First().t)
            eval = keyframes.First().Value;
        else
        {//between keyframes
            var previousKeyframe = keyframes.Where(c => c.t <= t).MaxBy(c => c.t)!;
            var nextKeyframe = keyframes.Where(c => c.t > t).MinBy(c => c.t)!;
            bool looping = loopPeriod > 0;
            var p0 = keyframes.ElementAtOrDefault(keyframes.IndexOf(previousKeyframe) - 1) ?? (looping ? keyframes[^1] : previousKeyframe);
            var p3 = keyframes.ElementAtOrDefault(keyframes.IndexOf(nextKeyframe) + 1) ?? (looping ? keyframes[0] : nextKeyframe);
            eval = Interpolate(previousKeyframe, nextKeyframe, (t - previousKeyframe.t) / (nextKeyframe.t - previousKeyframe.t), p0, p3);
        }

        if (AudioChannelDriver is not null)
        {
            eval = AudioChannelDriver.Apply(eval, t);
        }

        return eval;
    }

    /// <summary>
    /// Gives the value between two keyframes at a time normalized between them. <paramref name="p0"/> and <paramref name="p3"/> are the neighbors of the section, used by the smooth interpolation.
    /// </summary>
    private static double Interpolate(Keyframe previousKeyframe, Keyframe nextKeyframe, double tNorm, Keyframe p0, Keyframe p3)
    {
        //easing
        double tEasing = previousKeyframe.EasingDirection switch
        {
            EasingDirection.In => Math.Pow(tNorm, previousKeyframe.EasingPower),
            EasingDirection.Out => 1.0 - Math.Pow(tNorm, previousKeyframe.EasingPower),
            EasingDirection.InOut => InOutPowerEasing(tNorm, previousKeyframe.EasingPower, nextKeyframe.EasingPower),
            _ => throw new NotImplementedException(),
        };

        //interpolation
        if (previousKeyframe.InterpolationMode == InterpolationMode.Linear)
            return (1.0 - tEasing) * previousKeyframe.Value + tEasing * nextKeyframe.Value;
        else if (previousKeyframe.InterpolationMode == InterpolationMode.Constant)
            return previousKeyframe.Value;
        else if (previousKeyframe.InterpolationMode == InterpolationMode.CatmullRom)
            return CatmullRom(p0.Value, previousKeyframe.Value, nextKeyframe.Value, p3.Value, tEasing);
        else throw new NotImplementedException();
    }

    private static double InOutPowerEasing(double t, double pow1, double pow2)
    {
        if (t < 0.5)
            return Math.Pow(t * 2.0, pow1) / 2.0;
        return 1.0 - Math.Pow((1.0 - t) * 2.0, pow2) / 2.0;
    }

    private static double CatmullRom(double p0, double p1, double p2, double p3, double t)
    {
        var h1 = 2 * t * t * t - 3 * t * t + 1;
        var h2 = -2 * t * t * t + 3 * t * t;
        var h3 = t * t * t - 2 * t * t + t;
        var h4 = t * t * t - t * t;
        var t1 = (p2 - p0) / 2;
        var t2 = (p3 - p1) / 2;
        return h1 * p1 + h2 * p2 + h3 * t1 + h4 * t2;
    }

}
