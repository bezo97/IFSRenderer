#nullable enable
using System;
using System.Collections.Generic;

namespace IFSEngine.Animation;

public class Dopesheet
{
    public Dictionary<string, Channel> Channels { get; init; } = [];
    public TimeSpan Length { get; set; } = TimeSpan.FromSeconds(10);
    public int Fps { get; set; } = 30;
    public TimeSpan Timestep => TimeSpan.FromSeconds(1.0 / Fps);
    public int FrameCount => (int)(Length.Ticks / Timestep.Ticks) + 1;

    /// <summary>
    /// When true, frames before the first keyframe and after the last keyframe will be extrapolated in a way to make the animation loop seamlessly.
    /// </summary>
    public bool IsLooping { get; set; } = false;

    private double keyframeEpsilon => 0.99 / Fps;

    public void AddOrUpdateChannel(string name, string path, TimeOnly time, double value)
    {
        var t = time.ToTimeSpan().TotalSeconds;
        if (Channels.TryGetValue(path, out var channel))
        {
            if (channel.Keyframes.Find(k => Math.Abs(k.t - t) < keyframeEpsilon) is var kf and not null)
            {
                kf.Value = value;
            }
            else
            {
                channel.Keyframes.Add(new Keyframe
                {
                    t = t,
                    Value = value
                });
            }
        }
        else
        {
            Channels[path] = new Channel(name, new Keyframe
            {
                t = t,
                Value = value
            });
        }
    }

}
