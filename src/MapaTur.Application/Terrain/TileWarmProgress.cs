namespace MapaTur.Application.Terrain;

/// <summary>
/// How far an <see cref="AsyncWarmingTileLoader"/> is with its background warms. A frame-thread consumer that
/// received stand-in values for cold tiles compares two snapshots to learn that a warm began, and waits for
/// <see cref="Busy"/> to clear before it samples again.
/// </summary>
/// <param name="Started">Background warms started since the loader was created.</param>
/// <param name="Finished">Background warms that have ended, with a tile or without one.</param>
public readonly record struct TileWarmProgress(long Started, long Finished)
{
    /// <summary>True while a started warm has not finished.</summary>
    public bool Busy => this.Finished < this.Started;
}