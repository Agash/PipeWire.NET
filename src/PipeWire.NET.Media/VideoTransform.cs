namespace PipeWire.NET.Media;

/// <summary>How a picture has to be turned to be upright. Rotations are counter-clockwise.</summary>
public enum VideoTransform
{
    /// <summary>Not at all.</summary>
    None = 0,

    /// <summary>By 90 degrees.</summary>
    Rotate90 = 1,

    /// <summary>By 180 degrees.</summary>
    Rotate180 = 2,

    /// <summary>By 270 degrees.</summary>
    Rotate270 = 3,

    /// <summary>Mirrored left to right.</summary>
    Flipped = 4,

    /// <summary>Mirrored left to right, then by 90 degrees.</summary>
    Flipped90 = 5,

    /// <summary>Mirrored left to right, then by 180 degrees.</summary>
    Flipped180 = 6,

    /// <summary>Mirrored left to right, then by 270 degrees.</summary>
    Flipped270 = 7,
}
