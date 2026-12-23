namespace Desktop.Services.Video;

/// <summary>Size of the picture the viewer sees, in pixels.</summary>
/// <remarks>A class, so that another thread always reads a matching pair.</remarks>
public sealed record PictureSize(int Width, int Height);
