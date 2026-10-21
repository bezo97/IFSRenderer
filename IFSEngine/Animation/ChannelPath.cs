using IFSEngine.Model;

namespace IFSEngine.Animation;

public static class ChannelPath
{
    public static string RealParam(IParamSource source, string parameter)
        => $"{source.ParamPathPrefix}.{nameof(IParamSource.RealParams)}.[{parameter}]";

    public static string Vec3Param(IParamSource source, string parameter, string component)
        => $"{source.ParamPathPrefix}.{nameof(IParamSource.Vec3Params)}.[{parameter}].{component}";
}
