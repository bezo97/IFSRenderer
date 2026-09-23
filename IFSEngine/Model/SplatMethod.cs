namespace IFSEngine.Model;

public enum SplatMethod
{
    // cheap, low quality
    NearestBin = 0,
    // 4x more histogram writes
    Bilinear = 1,
    // single histogram write, but more variance
    StochasticBilinear = 2
}
