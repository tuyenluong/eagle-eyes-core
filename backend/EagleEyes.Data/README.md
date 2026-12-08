# EagleEyes.Data

POC subset of the VMS database: sites, cameras, camera_streams, recording_segments, events, clips,
snapshots, retention_policies. SQLite now, PostgreSQL later (D10).

## Decisions

- Timestamps: TEXT, fixed-width UTC ISO-8601 with microseconds (`2026-12-08T04:00:00.000000Z`). Fixed width
  makes text order equal time order, so the `(camera_id, started_at)` and `(camera_id, ts_utc)` indexes
  range-scan. PostgreSQL casts the text to `timestamptz` without changing any value.
  PostgreSQL move still needs: a provider swap, a migration set generated for Npgsql (the SQLite
  migrations are not portable as written), `ALTER COLUMN ... TYPE timestamptz USING col::timestamptz` for every
  timestamp column (or a bulk copy that parses the text), booleans/enums/bigints re-typed by the provider,
  `PRAGMA`s and the interceptor dropped, and a data copy tool. Autoincrement keys must have their sequences reset.
- Geometry: normalised 0-1 doubles in plain columns (`bbox_left/top/right/bottom`), CHECKed to the range (D8).
- Pts: `events.pts`, whole microseconds from the start of the stream, null when the provider sends none.
- Dedup: `events.event_id` is UNIQUE (alternate key `ux_events_event_id`), the database refuses the second insert (D6).
- Every connection must be opened through `EagleEyesDb.Options(path)`: WAL, `busy_timeout=5000`, foreign keys on.

## Apply migrations on a machine with no SDK

Build (on a machine with the SDK; the repo pins the tool in `.config/dotnet-tools.json`):

    dotnet tool restore
    dotnet ef migrations bundle --project backend/EagleEyes.Data --self-contained -r win-x64 --output efbundle.exe --force

Apply (no SDK, no runtime needed because the bundle is self-contained):

    efbundle.exe --connection "Data Source=C:\ProgramData\EagleEyes\vms.db"

Re-running is a no-op ("No migrations were applied"). Use `-r osx-arm64` for a Mac.
