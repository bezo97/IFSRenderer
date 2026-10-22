using IFSEngine.Model;

namespace WpfDisplay.ViewModels;

public sealed record TransformListItemViewModel(TransformPlugin Transform, bool IsFavorite, int UseCount)
{
    public string UseCountText => UseCount > 1 ? $"({UseCount})" : string.Empty;
}
