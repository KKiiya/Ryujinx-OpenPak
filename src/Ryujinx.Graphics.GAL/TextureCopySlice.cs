namespace Ryujinx.Graphics.GAL
{
    /// <summary>
    /// One layer and mip level pair for a batched texture copy.
    /// </summary>
    public readonly struct TextureCopySlice
    {
        public readonly int SourceLayer;
        public readonly int DestinationLayer;
        public readonly int SourceLevel;
        public readonly int DestinationLevel;

        public TextureCopySlice(int sourceLayer, int destinationLayer, int sourceLevel, int destinationLevel)
        {
            SourceLayer = sourceLayer;
            DestinationLayer = destinationLayer;
            SourceLevel = sourceLevel;
            DestinationLevel = destinationLevel;
        }
    }
}
