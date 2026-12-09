using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EagleEyes.Data.Tests;

/// <summary>Site default and per-camera override of the recording mode.</summary>
public sealed class RecordingModeSchemaTests : IDisposable
{
    private const string PreviousMigration = "20261209160130_CameraStreamPathAndRemoval";
    private static readonly DateTimeOffset T0 = new(2026, 12, 9, 4, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new(migrate: false);

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Existing_camera_reads_as_VMS_after_the_upgrade()
    {
        using (var db = _db.NewContext())
        {
            db.GetService<IMigrator>().Migrate(PreviousMigration);
        }
        using (var c = _db.OpenRaw())
        {
            Seeder.SiteAndCameras(c, 2, T0);
        }

        using (var db = _db.NewContext())
        {
            db.Database.Migrate();
            Assert.Empty(db.Database.GetPendingMigrations());
            var site = db.Sites.Single();
            var cameras = db.Cameras.OrderBy(x => x.CameraId).ToList();
            Assert.Equal(RecordingMode.VMS, site.RecordingMode);
            Assert.Equal(2, cameras.Count);
            Assert.All(cameras, cam =>
            {
                Assert.Null(cam.RecordingModeOverride);
                Assert.Equal(RecordingMode.VMS, RecordingModes.Effective(cam.RecordingModeOverride, site.RecordingMode));
            });
        }
    }

    [Fact]
    public void Site_default_and_camera_override_round_trip()
    {
        using (var db = _db.NewContext())
        {
            db.Database.Migrate();
            db.Sites.Add(new Site { SiteId = "s", Name = "s", CreatedAt = T0, RecordingMode = RecordingMode.NVR });
            db.Cameras.Add(new Camera { CameraId = "a", SiteId = "s", Name = "a", CreatedAt = T0 });
            db.Cameras.Add(new Camera { CameraId = "b", SiteId = "s", Name = "b", CreatedAt = T0, RecordingModeOverride = RecordingMode.Hybrid });
            db.SaveChanges();
        }
        using (var db = _db.NewContext())
        {
            var site = db.Sites.Single();
            Assert.Equal(RecordingMode.NVR, site.RecordingMode);
            Assert.Equal(RecordingMode.NVR, RecordingModes.Effective(db.Cameras.Single(x => x.CameraId == "a").RecordingModeOverride, site.RecordingMode));
            Assert.Equal(RecordingMode.Hybrid, RecordingModes.Effective(db.Cameras.Single(x => x.CameraId == "b").RecordingModeOverride, site.RecordingMode));
        }
    }
}
