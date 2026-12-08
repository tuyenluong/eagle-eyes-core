using System.Reflection;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;

namespace EagleEyes.Core.Tests;

/// <summary>
/// The four seams: that they carry a version, that an unknown version is refused out loud, and that
/// this project still contains no implementation of any of them.
/// </summary>
public class SeamContractTests
{
    private static readonly Type[] SeamInterfaces =
    [
        typeof(IAiEventSource),
        typeof(IObjectStore),
        typeof(IMediaServerControl),
        typeof(IRecorder),
    ];

    /// <summary>
    /// A stand-in that declares whichever version the test wants. It lives in the TEST project on
    /// purpose: `Contracts` and `Core` must not contain an implementation of a seam.
    /// </summary>
    private sealed class StubObjectStore(int version) : IObjectStore
    {
        public SeamVersion Version { get; } = new(version);

        public Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A stub, not an implementation.");

        public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A stub, not an implementation.");
    }

    [Fact]
    public void Every_seam_carries_a_version()
    {
        Assert.All(SeamInterfaces, seam =>
        {
            Assert.True(
                typeof(ISeam).IsAssignableFrom(seam),
                $"{seam.Name} does not extend ISeam, so nothing forces it to declare a version.");

            var current = seam.GetField("CurrentVersion", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(current);
            Assert.True(current.IsLiteral, $"{seam.Name}.CurrentVersion should be a constant.");
            Assert.Equal(1, current.GetRawConstantValue());
        });
    }

    [Fact]
    public void A_matching_version_is_accepted()
    {
        var store = new StubObjectStore(IObjectStore.CurrentVersion);

        SeamCompatibility.EnsureSupported<IObjectStore>(store, IObjectStore.CurrentVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(99)]
    public void An_unknown_version_is_refused_with_a_clear_error(int declaredVersion)
    {
        var store = new StubObjectStore(declaredVersion);

        var ex = Assert.Throws<UnsupportedSeamVersionException>(
            () => SeamCompatibility.EnsureSupported<IObjectStore>(store, IObjectStore.CurrentVersion));

        // The message has to say which seam, which implementation, what it claimed and what we
        // speak. Anything less and the operator is left reading a stack trace.
        Assert.Equal("IObjectStore", ex.SeamName);
        Assert.Equal(nameof(StubObjectStore), ex.ImplementationName);
        Assert.Equal(new SeamVersion(declaredVersion), ex.ActualVersion);
        Assert.Equal(new SeamVersion(IObjectStore.CurrentVersion), ex.SupportedVersion);
        Assert.Contains("IObjectStore", ex.Message);
        Assert.Contains(nameof(StubObjectStore), ex.Message);
        Assert.Contains($"v{declaredVersion}", ex.Message);
        Assert.Contains("v1", ex.Message);
        Assert.Contains("Refusing to use it", ex.Message);
    }

    [Fact]
    public void A_missing_implementation_is_refused_rather_than_ignored()
    {
        Assert.Throws<ArgumentNullException>(
            () => SeamCompatibility.EnsureSupported<IObjectStore>(null!, IObjectStore.CurrentVersion));
    }

    [Fact]
    public void The_seams_have_no_implementation_in_contracts_or_core()
    {
        // The card's scope is explicit: "any implementation at all" is out. If a real MinIO client
        // or an FFmpeg wrapper ever lands in these two assemblies, this fails.
        Assembly[] assemblies = [typeof(ISeam).Assembly, typeof(AiEventValidator).Assembly];

        var implementations = assemblies
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsInterface: false, IsAbstract: false })
            .Where(t => SeamInterfaces.Any(seam => seam.IsAssignableFrom(t)))
            .Select(t => t.FullName)
            .ToArray();

        Assert.Empty(implementations);
    }

    [Fact]
    public void The_version_reads_the_way_the_error_messages_read()
    {
        Assert.Equal("v1", new SeamVersion(1).ToString());
    }

    [Fact]
    public void The_ai_event_source_hands_over_the_proto_type_rather_than_a_copy_of_it()
    {
        // "The `.proto` is the source of the gRPC types; no hand-written duplicate." The adapter
        // seam yields the generated AiEvent, so the MQTT seam and the gRPC seam cannot drift apart.
        var method = typeof(IAiEventSource).GetMethod(nameof(IAiEventSource.ReadEventsAsync));

        Assert.Equal(typeof(IAsyncEnumerable<AiEvent>), method!.ReturnType);
        Assert.Equal("EagleEyes.Contracts.V1.AiEvent", typeof(AiEvent).FullName);
    }
}
