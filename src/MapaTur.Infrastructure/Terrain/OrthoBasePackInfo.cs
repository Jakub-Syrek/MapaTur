namespace MapaTur.Infrastructure.Terrain;

/// <summary>
/// What a renderer needs to know about a base orthophoto sidecar before reading its pixels: where it is and
/// how big its texture and its level chain are. Produced by <see cref="OrthoBasePack.TryProbe"/>.
/// </summary>
/// <param name="SourcePath">The source mosaic the sidecar belongs to; pass it to <see cref="OrthoBasePack.TryLoad"/>.</param>
/// <param name="Width">Picture width in pixels.</param>
/// <param name="Height">Picture height in pixels.</param>
/// <param name="StorageWidth">Texture width: <paramref name="Width"/> rounded up to a whole block.</param>
/// <param name="StorageHeight">Texture height: <paramref name="Height"/> rounded up to a whole block.</param>
/// <param name="ChainBytes">Size of the whole level chain, the length of <see cref="OrthoBasePack.Chain"/>.</param>
public sealed record OrthoBasePackInfo(
    string SourcePath, int Width, int Height, int StorageWidth, int StorageHeight, int ChainBytes);