using System.Globalization;
using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>A frame rate as a fraction, so that 29.97 frames per second are exactly 30000/1001.</summary>
/// <param name="Numerator">The frames in <paramref name="Denominator"/> seconds; 0 when frames come as they are made.</param>
/// <param name="Denominator">The seconds.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct VideoFrameRate(int Numerator, int Denominator = 1)
{
    /// <summary>Gets the rate without a fixed number: a frame comes when there is one, as from a screencast.</summary>
    public static VideoFrameRate Variable { get; } = new(0);

    /// <summary>Gets a value indicating whether frames come as they are made.</summary>
    public bool IsVariable => Numerator == 0;

    /// <summary>Gets the frames per second, 0 for a variable rate.</summary>
    public double FramesPerSecond => IsVariable ? 0 : (double)Numerator / Denominator;

    /// <summary>A rate of whole frames per second.</summary>
    /// <param name="framesPerSecond">The frames per second.</param>
    public static implicit operator VideoFrameRate(int framesPerSecond) => new(framesPerSecond);

    /// <summary>A rate of whole frames per second.</summary>
    /// <param name="framesPerSecond">The frames per second.</param>
    /// <returns>The rate.</returns>
    public static VideoFrameRate FromInt32(int framesPerSecond) => framesPerSecond;

    /// <inheritdoc/>
    public override string ToString()
    {
        if (IsVariable)
        {
            return "variable";
        }

        return Denominator == 1
            ? Numerator.ToString(CultureInfo.InvariantCulture)
            : string.Create(CultureInfo.InvariantCulture, $"{Numerator}/{Denominator}");
    }

    /// <summary>Refuses a rate a stream cannot be offered with.</summary>
    /// <param name="rate">The rate.</param>
    /// <param name="parameter">The parameter it came through.</param>
    /// <exception cref="ArgumentOutOfRangeException">The rate is not positive.</exception>
    internal static void Require(VideoFrameRate rate, string parameter)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate.Numerator, parameter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate.Denominator, parameter);
    }
}
