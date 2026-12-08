using EagleEyes.Core;

namespace EagleEyes.Core.Tests;

public class CameraIdTests
{
    [Fact]
    public void Value_IsTrimmedAndLowerCased()
    {
        var id = new CameraId("  Cam-01 ");

        Assert.Equal("cam-01", id.Value);
    }

    [Fact]
    public void SameIdWithDifferentCase_AreEqual()
    {
        Assert.Equal(new CameraId("DOOR"), new CameraId("door"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankValue_Throws(string value)
    {
        Assert.Throws<ArgumentException>(() => new CameraId(value));
    }
}
