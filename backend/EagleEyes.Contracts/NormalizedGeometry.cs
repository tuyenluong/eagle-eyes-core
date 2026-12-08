using EagleEyes.Contracts.V1;

namespace EagleEyes.Contracts;

/// <summary>
/// The one and only place where geometry crosses between a vendor coordinate space and the
/// normalised 0-1 space the contract is written in (D8: "Geometry is stored in a normalised 0-1
/// space ... Dahua analytics use 0-8192 and models use pixels; convert at the edges").
/// </summary>
/// <remarks>
/// Nothing else in the solution may divide or multiply by a grid size. If a second provider shows
/// up with a different space, it gets a method here and nowhere else.
/// </remarks>
public static class NormalizedGeometry
{
    /// <summary>
    /// The coordinate space of Dahua built-in analytics: integers from 0 to 8192 inclusive
    /// (CCTV Cameras note: "Built-in analytics: <c>VideoAnalyseRule</c>, coordinates 0-8192").
    /// 8192 is the value that maps to 1.0, so the space has 8193 representable positions.
    /// </summary>
    public const int DahuaGridMax = 8192;

    /// <summary>Converts a Dahua grid coordinate (0 to 8192) into normalised 0-1 space.</summary>
    /// <param name="value">Grid coordinate, 0 to 8192 inclusive.</param>
    /// <returns>The normalised coordinate, 0.0 to 1.0 inclusive.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside 0 to 8192.</exception>
    public static double FromDahua(int value) => FromGrid(value, DahuaGridMax);

    /// <summary>Converts a normalised 0-1 coordinate into the Dahua grid space (0 to 8192).</summary>
    /// <param name="normalized">Normalised coordinate, 0.0 to 1.0 inclusive.</param>
    /// <returns>The nearest grid coordinate, 0 to 8192 inclusive.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside 0 to 1, or is not a number.</exception>
    public static int ToDahua(double normalized) => ToGrid(normalized, DahuaGridMax);

    /// <summary>
    /// Converts an integer coordinate in a 0 to <paramref name="gridMax"/> space into normalised
    /// 0-1 space. Pixel coordinates use the same call with the stream width or height as the grid
    /// maximum.
    /// </summary>
    /// <param name="value">Grid coordinate, 0 to <paramref name="gridMax"/> inclusive.</param>
    /// <param name="gridMax">The coordinate that maps to 1.0. Must be positive.</param>
    /// <returns>The normalised coordinate, 0.0 to 1.0 inclusive.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="gridMax"/> is not positive, or <paramref name="value"/> is outside the grid.
    /// </exception>
    public static double FromGrid(int value, int gridMax)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gridMax);
        if (value < 0 || value > gridMax)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"Coordinate is outside the 0 to {gridMax} grid, so it cannot be normalised.");
        }

        return value / (double)gridMax;
    }

    /// <summary>
    /// Converts a normalised 0-1 coordinate into the nearest integer coordinate of a
    /// 0 to <paramref name="gridMax"/> space.
    /// </summary>
    /// <param name="normalized">Normalised coordinate, 0.0 to 1.0 inclusive.</param>
    /// <param name="gridMax">The coordinate that 1.0 maps to. Must be positive.</param>
    /// <returns>The nearest grid coordinate, 0 to <paramref name="gridMax"/> inclusive.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="gridMax"/> is not positive, or <paramref name="normalized"/> is not a number
    /// or lies outside 0 to 1.
    /// </exception>
    public static int ToGrid(double normalized, int gridMax)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gridMax);
        if (!IsNormalized(normalized))
        {
            throw new ArgumentOutOfRangeException(
                nameof(normalized),
                normalized,
                "Coordinate is not in normalised 0 to 1 space, so it cannot be put on a grid.");
        }

        // Away from zero only matters on an exact .5, which lands between two grid positions;
        // either neighbour is equally correct and this keeps the choice deterministic.
        return (int)Math.Round(normalized * gridMax, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The largest error a normalised value can pick up by being put on a grid and read back:
    /// half a grid step, because <see cref="ToGrid"/> rounds to the nearest position. For the
    /// Dahua grid this is 1 / 16384, about 6.1e-5 of the frame, under a tenth of a pixel on a
    /// 1080p stream. It is the tolerance a round-trip test should accept.
    /// </summary>
    /// <param name="gridMax">The coordinate that 1.0 maps to. Must be positive.</param>
    /// <returns>Half of one grid step, in normalised units.</returns>
    public static double MaxGridRoundTripError(int gridMax)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(gridMax);
        return 0.5 / gridMax;
    }

    /// <summary>True when the value is a number inside 0 to 1 inclusive.</summary>
    /// <param name="value">The value to check.</param>
    /// <returns>True if the value is a usable normalised coordinate.</returns>
    public static bool IsNormalized(double value) =>
        double.IsFinite(value) && value >= 0.0 && value <= 1.0;

    /// <summary>Converts a Dahua analytics box (0 to 8192 on both axes) into the contract box.</summary>
    /// <param name="left">Left edge in grid units.</param>
    /// <param name="top">Top edge in grid units.</param>
    /// <param name="right">Right edge in grid units.</param>
    /// <param name="bottom">Bottom edge in grid units.</param>
    /// <returns>The same box in normalised 0-1 space.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Any edge is outside 0 to 8192.</exception>
    public static BoundingBox BoundingBoxFromDahua(int left, int top, int right, int bottom) =>
        new()
        {
            Left = FromDahua(left),
            Top = FromDahua(top),
            Right = FromDahua(right),
            Bottom = FromDahua(bottom),
        };

    /// <summary>
    /// Converts a contract box back into Dahua grid units, for example to write a rule back to a
    /// camera's built-in analytics.
    /// </summary>
    /// <param name="box">A box in normalised 0-1 space.</param>
    /// <returns>The four edges in grid units, each 0 to 8192.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="box"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Any edge is outside 0 to 1.</exception>
    public static (int Left, int Top, int Right, int Bottom) BoundingBoxToDahua(BoundingBox box)
    {
        ArgumentNullException.ThrowIfNull(box);
        return (ToDahua(box.Left), ToDahua(box.Top), ToDahua(box.Right), ToDahua(box.Bottom));
    }
}
