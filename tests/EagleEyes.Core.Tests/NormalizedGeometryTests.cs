using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;

namespace EagleEyes.Core.Tests;

/// <summary>
/// The contract is written in normalised 0-1 space (D8). Dahua built-in analytics are written in a
/// 0-8192 integer grid. These tests cover the conversion in both directions, the three interesting
/// coordinates (0, 8192, and outside), and the real round-trip error rather than a hope that it is
/// exact.
/// </summary>
public class NormalizedGeometryTests
{
    [Fact]
    public void Zero_is_the_left_edge_and_the_grid_maximum_is_the_right_edge()
    {
        Assert.Equal(0.0, NormalizedGeometry.FromDahua(0));
        Assert.Equal(1.0, NormalizedGeometry.FromDahua(NormalizedGeometry.DahuaGridMax));
        Assert.Equal(0.5, NormalizedGeometry.FromDahua(4096));
    }

    [Fact]
    public void The_edges_come_back_as_the_edges()
    {
        Assert.Equal(0, NormalizedGeometry.ToDahua(0.0));
        Assert.Equal(NormalizedGeometry.DahuaGridMax, NormalizedGeometry.ToDahua(1.0));
        Assert.Equal(4096, NormalizedGeometry.ToDahua(0.5));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(8193)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void A_grid_coordinate_outside_the_grid_is_refused(int value)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => NormalizedGeometry.FromDahua(value));

        Assert.Contains("0 to 8192", ex.Message);
    }

    [Theory]
    [InlineData(-0.0001)]
    [InlineData(1.0001)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A_coordinate_outside_the_normalised_space_is_refused(double value)
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => NormalizedGeometry.ToDahua(value));

        Assert.Contains("normalised 0 to 1", ex.Message);
    }

    [Fact]
    public void A_grid_size_of_zero_or_less_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NormalizedGeometry.FromGrid(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NormalizedGeometry.ToGrid(0.5, -1));
    }

    [Fact]
    public void Every_dahua_coordinate_survives_the_round_trip_exactly()
    {
        // grid -> normalised -> grid, for all 8193 positions. This direction IS exact, and not by
        // luck: 8192 is 2^13, so dividing an integer by it only changes the exponent of the double
        // and loses no mantissa bits. Asserting exactness here is therefore honest rather than
        // optimistic. A grid that is not a power of two (pixels, say) would need the tolerance used
        // in the test below.
        var worst = 0;
        var worstAt = -1;
        for (var value = 0; value <= NormalizedGeometry.DahuaGridMax; value++)
        {
            var back = NormalizedGeometry.ToDahua(NormalizedGeometry.FromDahua(value));
            var error = Math.Abs(back - value);
            if (error > worst)
            {
                worst = error;
                worstAt = value;
            }
        }

        Assert.Equal(0, worst);
        Assert.Equal(-1, worstAt);
    }

    [Fact]
    public void A_normalised_coordinate_survives_the_round_trip_to_within_half_a_grid_step()
    {
        // normalised -> grid -> normalised. This direction cannot be exact: the grid has 8193
        // positions and a double has far more, so landing on a grid position throws away whatever
        // lies between two of them. The error is bounded by half a step because ToGrid rounds to the
        // nearest position, and the tolerance accepted here is exactly that bound:
        // 0.5 / 8192 = 6.103515625e-05 of the frame, which is 0.12 pixels on a 1920-wide stream and
        // well under the width of a drawn overlay line.
        var tolerance = NormalizedGeometry.MaxGridRoundTripError(NormalizedGeometry.DahuaGridMax);
        const int samples = 100_000;

        var worst = 0.0;
        var worstAt = 0.0;
        for (var i = 0; i <= samples; i++)
        {
            var value = i / (double)samples;
            var back = NormalizedGeometry.FromDahua(NormalizedGeometry.ToDahua(value));
            var error = Math.Abs(back - value);
            if (error > worst)
            {
                worst = error;
                worstAt = value;
            }
        }

        Assert.True(
            worst <= tolerance,
            $"Worst round-trip error was {worst:E6} at {worstAt:F6}, above the accepted half-step tolerance of {tolerance:E6}.");

        // And the bound is tight, not generous: with 100001 samples something lands near a midpoint
        // between two grid positions, so the measured error reaches most of the half step. If this
        // ever fails low, the conversion stopped rounding to the nearest position.
        Assert.True(
            worst > tolerance * 0.9,
            $"Worst round-trip error was only {worst:E6}, far below the half-step tolerance of {tolerance:E6}. The tolerance is no longer describing the real error.");
    }

    [Fact]
    public void A_dahua_box_converts_into_the_contract_box_and_back()
    {
        var box = NormalizedGeometry.BoundingBoxFromDahua(0, 2048, 4096, 8192);

        Assert.Equal(new BoundingBox { Left = 0.0, Top = 0.25, Right = 0.5, Bottom = 1.0 }, box);
        Assert.Equal((0, 2048, 4096, 8192), NormalizedGeometry.BoundingBoxToDahua(box));
    }

    [Fact]
    public void A_dahua_box_outside_the_grid_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => NormalizedGeometry.BoundingBoxFromDahua(0, 0, 9000, 8192));
    }

    [Fact]
    public void A_contract_box_outside_the_normalised_space_is_refused()
    {
        var box = new BoundingBox { Left = 0.0, Top = 0.0, Right = 1.5, Bottom = 1.0 };

        Assert.Throws<ArgumentOutOfRangeException>(() => NormalizedGeometry.BoundingBoxToDahua(box));
    }

    [Fact]
    public void Pixel_coordinates_use_the_same_single_conversion()
    {
        // D8 also covers model output in pixels. It is the same call with the stream width as the
        // grid maximum, so there is still exactly one place that divides by a coordinate space.
        Assert.Equal(0.5, NormalizedGeometry.FromGrid(960, 1920));
        Assert.Equal(960, NormalizedGeometry.ToGrid(0.5, 1920));
    }
}
