using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

/// <summary>
/// A real decoder may raise frames and errors on any thread while the UI thread changes the view.
/// Background threads fire current and stale callbacks on every decoder while the test thread pages,
/// switches layout, toggles fullscreen, ticks and disposes; the wall must stay consistent.
/// </summary>
public sealed class CrossThreadTests
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private static readonly string[] Cameras = Enumerable.Range(1, 20).Select(i => $"cam-{i:D2}").ToArray();

    private const int FiringThreads = 4;

    [Fact]
    public void ViewChangesRacingDecoderCallbacksKeepTilesAndDecodersConsistent()
    {
        var time = new ManualTimeProvider();
        var factory = new FakeDecoderFactory();
        var wall = new CameraWall(factory, time, Timings);
        wall.SetCameras(Cameras);
        var decoders = factory.Created.ToArray();
        Assert.Equal(CameraWall.MaxTiles, decoders.Length);

        using var firing = new CallbackFiring(decoders);
        var layouts = new[] { 9, 4, 1, 4 };
        for (var i = 0; i < 3000; i++)
        {
            switch (i % 6)
            {
                case 0: wall.NextPage(); break;
                case 1: wall.SetLayout(layouts[i / 6 % layouts.Length]); break;
                case 2:
                    if (wall.FullscreenTile is not null)
                    {
                        wall.ExitFullscreen();
                    }
                    else if (wall.Tiles[0].CameraId is not null)
                    {
                        wall.EnterFullscreen(0);
                    }
                    break;
                case 3: time.Advance(TimeSpan.FromSeconds(4)); wall.Tick(); break;
                case 4: wall.PreviousPage(); break;
                default: wall.Tick(); break;
            }
            if (i % 100 == 99)
            {
                using (firing.Pause())
                {
                    AssertConsistent(wall, decoders);
                }
            }
        }
        firing.StopAndRethrow();

        Assert.True(firing.Fired > 0);
        AssertConsistent(wall, decoders);

        wall.Dispose();
        Assert.All(decoders, d => Assert.False(d.IsOpen));
    }

    [Fact]
    public void DisposeRacingDecoderCallbacksLeavesEveryDecoderClosed()
    {
        for (var round = 0; round < 40; round++)
        {
            var time = new ManualTimeProvider();
            var factory = new FakeDecoderFactory();
            var wall = new CameraWall(factory, time, Timings);
            wall.SetCameras(Cameras);
            var decoders = factory.Created.ToArray();
            var states = new List<TileState>();
            foreach (var tile in wall.Tiles)
            {
                tile.Machine.StateChanged += (_, e) => { lock (states) { states.Add(e.NewState); } };
            }

            using var firing = new CallbackFiring(decoders);
            firing.WaitUntilFired(50);
            wall.Dispose();
            lock (states)
            {
                states.Clear();
            }
            Thread.Sleep(2);
            firing.StopAndRethrow();

            Assert.All(decoders, d => Assert.False(d.IsOpen));
            Assert.All(decoders, d => Assert.True(d.IsDisposed));
            lock (states)
            {
                Assert.Empty(states);
            }
            Assert.Throws<ObjectDisposedException>(() => wall.NextPage());
        }
    }

    [Fact]
    public async Task DisposeWaitsForACallbackAlreadyInsideTheWall()
    {
        var cancel = TestContext.Current.CancellationToken;
        var time = new BlockingTimeProvider();
        var factory = new FakeDecoderFactory();
        var wall = new CameraWall(factory, time, Timings, layout: 1);
        wall.SetCameras(Cameras);
        var decoder = factory.ForSlot(0);
        decoder.EmitFrame();
        Assert.Equal(TileState.Playing, wall.Tiles[0].State);

        // The next frame blocks inside the tile while it reads the clock, after its token was accepted.
        time.BlockNextCallOnOtherThread();
        var callback = new Thread(() => decoder.EmitFrame(decoder.LastToken)) { IsBackground = true };
        callback.Start();
        Assert.True(time.Entered.Wait(TimeSpan.FromSeconds(1), cancel));

        var dispose = Task.Run(wall.Dispose, cancel);
        var first = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMilliseconds(100), cancel));
        Assert.False(first == dispose, "Dispose returned while a callback was still inside the wall");

        time.Release.Set();
        await dispose.WaitAsync(TimeSpan.FromSeconds(1), cancel);
        Assert.True(callback.Join(TimeSpan.FromSeconds(1)));
        Assert.False(decoder.IsOpen);
        Assert.True(decoder.IsDisposed);
    }

    private static void AssertConsistent(CameraWall wall, FakeDecoder[] decoders)
    {
        var visible = wall.Tiles;
        foreach (var decoder in decoders)
        {
            var tile = decoder.Slot < visible.Count ? visible[decoder.Slot] : null;
            if (tile is null || tile.State is TileState.Idle or TileState.Failed)
            {
                Assert.False(decoder.IsOpen, $"slot {decoder.Slot} decoder open while tile is {tile?.State}");
                continue;
            }
            Assert.True(decoder.IsOpen, $"slot {decoder.Slot} decoder closed while tile is {tile.State}");
            Assert.Equal(tile.CameraId, decoder.CameraId);
            Assert.Equal(tile.Stream, decoder.Stream);
        }
        if (wall.FullscreenTile is { } full)
        {
            Assert.All(visible.Where(t => t.Index != full), t => Assert.Equal(TileState.Idle, t.State));
        }
    }

    /// <summary>Threads that raise frames and errors on every decoder, with the latest token or a stale one.</summary>
    private sealed class CallbackFiring : IDisposable
    {
        private readonly Thread[] _threads;
        private readonly List<Exception> _errors = [];
        private readonly ReaderWriterLockSlim _pause = new();
        private volatile bool _stop;
        private int _fired;

        public CallbackFiring(FakeDecoder[] decoders)
        {
            _threads = Enumerable.Range(0, FiringThreads).Select(seed => new Thread(() => Run(decoders, seed))
            {
                IsBackground = true,
            }).ToArray();
            foreach (var thread in _threads)
            {
                thread.Start();
            }
        }

        public int Fired => Volatile.Read(ref _fired);

        public void WaitUntilFired(int count) => SpinWait.SpinUntil(() => Fired >= count, TimeSpan.FromSeconds(1));

        public void StopAndRethrow()
        {
            _stop = true;
            foreach (var thread in _threads)
            {
                thread.Join();
            }
            lock (_errors)
            {
                if (_errors.Count > 0)
                {
                    throw new AggregateException(_errors);
                }
            }
        }

        /// <summary>Holds every firing thread between callbacks until the returned scope is disposed.</summary>
        public IDisposable Pause()
        {
            _pause.EnterWriteLock();
            return new Resume(_pause);
        }

        public void Dispose()
        {
            StopAndRethrow();
            _pause.Dispose();
        }

        private sealed class Resume(ReaderWriterLockSlim pause) : IDisposable
        {
            public void Dispose() => pause.ExitWriteLock();
        }

        private void Run(FakeDecoder[] decoders, int seed)
        {
            var random = new Random(seed);
            try
            {
                while (!_stop)
                {
                    var decoder = decoders[random.Next(decoders.Length)];
                    var token = decoder.LastToken - (random.Next(4) == 0 ? 1 : 0);
                    _pause.EnterReadLock();
                    try
                    {
                        if (random.Next(2) == 0)
                        {
                            decoder.EmitError("decoder thread error", token);
                        }
                        else
                        {
                            decoder.EmitFrame(token);
                        }
                    }
                    finally
                    {
                        _pause.ExitReadLock();
                    }
                    Interlocked.Increment(ref _fired);
                }
            }
            catch (Exception ex)
            {
                lock (_errors)
                {
                    _errors.Add(ex);
                }
            }
        }
    }

    /// <summary>A fixed clock that can hold one read made off the test thread until the test releases it.</summary>
    private sealed class BlockingTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly int _testThread = Environment.CurrentManagedThreadId;
        private int _armed;

        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public void BlockNextCallOnOtherThread() => Volatile.Write(ref _armed, 1);

        public override DateTimeOffset GetUtcNow()
        {
            if (Environment.CurrentManagedThreadId != _testThread && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(2));
            }
            return _now;
        }
    }
}
