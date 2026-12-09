using EagleEyes.Core.Nvr;

namespace EagleEyes.Core.Tests.Nvr;

public class NvrChannelMapperTests
{
    private static NvrChannel Ch(string id) => new(new NvrChannelId(id), "name " + id, true);

    [Fact]
    public void FirstImport_CreatesOneCameraPerChannel()
    {
        var result = NvrChannelMapper.Import([], [Ch("1"), Ch("2")]);

        Assert.Equal(2, result.Added.Count);
        Assert.Equal(["nvr-1", "nvr-2"], result.Mappings.Select(m => m.Camera.Value));
    }

    [Fact]
    public void ReImport_AddsNothingAndKeepsMappings()
    {
        var first = NvrChannelMapper.Import([], [Ch("1"), Ch("2")]);

        var second = NvrChannelMapper.Import(first.Mappings.ToList(), [Ch("1"), Ch("2")]);

        Assert.Empty(second.Added);
        Assert.Equal(first.Mappings, second.Mappings);
    }

    [Fact]
    public void ReImport_KeepsRenamedCamera()
    {
        var existing = new[] { new NvrChannelMapping(new NvrChannelId("1"), new CameraId("lobby")) };

        var result = NvrChannelMapper.Import(existing, [Ch("1")]);

        Assert.Equal("lobby", Assert.Single(result.Mappings).Camera.Value);
    }

    [Fact]
    public void NewChannel_IsAddedAlongsideExisting()
    {
        var first = NvrChannelMapper.Import([], [Ch("1")]);

        var second = NvrChannelMapper.Import(first.Mappings.ToList(), [Ch("1"), Ch("2")]);

        Assert.Equal("2", Assert.Single(second.Added).Channel.Value);
        Assert.Equal(2, second.Mappings.Count);
    }

    [Fact]
    public void ChannelListedTwice_CountsOnce()
    {
        var result = NvrChannelMapper.Import([], [Ch("1"), Ch("1")]);

        Assert.Single(result.Mappings);
    }

    [Fact]
    public void ChannelGone_IsOrphanedButKept()
    {
        var first = NvrChannelMapper.Import([], [Ch("1"), Ch("2")]);

        var second = NvrChannelMapper.Import(first.Mappings.ToList(), [Ch("1")]);

        Assert.Equal("2", Assert.Single(second.Orphaned).Channel.Value);
        Assert.Equal(2, second.Mappings.Count);
    }

    [Fact]
    public void GeneratedCameraIdAlreadyTaken_Throws()
    {
        var existing = new[] { new NvrChannelMapping(new NvrChannelId("9"), new CameraId("nvr-1")) };

        Assert.Throws<ArgumentException>(() => NvrChannelMapper.Import(existing, [Ch("1")]));
    }

    [Fact]
    public void DuplicateExistingMapping_Throws()
    {
        var existing = new[]
        {
            new NvrChannelMapping(new NvrChannelId("1"), new CameraId("a")),
            new NvrChannelMapping(new NvrChannelId("2"), new CameraId("A")),
        };

        Assert.Throws<ArgumentException>(() => NvrChannelMapper.Import(existing, []));
    }
}
