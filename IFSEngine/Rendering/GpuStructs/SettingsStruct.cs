#pragma warning disable CS0649

namespace IFSEngine.Rendering.GpuStructs;

internal struct SettingsStruct
{
    internal CameraStruct camera_params;

    internal float fog_effect;
    internal int itnum;//number of iterators
    internal int palettecnt;//how many colors in the palette
    internal int mark_area_in_focus;

    internal int warmup;//initial skipping / fuse
    internal float entropy;
    internal int splat_method;//0: nearest bin, 1: bilinear (tent) over 4 bins, 2: stochastic bilinear
    internal float jitter_max_radius;//maximum jitter in pixels, 0: no jitter
}
