The .proto files land here. Code generation (Grpc.Tools) is added by the card that defines the first service.

## Event stream catch-up

`VmsService.StreamEvents` is a server stream. A client that drops and reconnects must get the
events it missed, not a silent hole. The client relies on the rule below, so it is the contract.

**Decision: a server-assigned cursor.** Every stored event has a cursor: the `id` of its row in
`events`, assigned by SQLite at insert (`AUTOINCREMENT`, so it only goes up and is never reused,
even after retention deletes rows). The stream sends `StreamedEvent { cursor, event }`. To
reconnect, the client sends the `cursor` of the last item it received as
`StreamEventsRequest.resume_after`. The server replays every stored event with a greater cursor,
in cursor order, and then carries on live. `resume_after = 0` means live only, from now.

Why not the alternatives:

- **A timestamp** ("everything since `ts_utc` = T") silently loses events. `ts_utc` is frame time,
  and events arrive late and out of order (the ingestor stores them anyway, D16). An event with a
  frame time before T that arrives after the client disconnected would never be sent. Arrival time
  is no better: two events can share one, and the client would have to trust the server's clock.
- **A replay window** ("the last N minutes or N events") silently loses anything older than the
  window when the client was away longer than the window.

How the server keeps the hand-over between replay and live gap-free:

1. Subscribe to the in-process live feed first. Response headers are sent at this point.
2. Replay from the store everything with `cursor > resume_after`, in pages.
3. Forward live items, skipping any cursor already sent by the replay.

The ingestor publishes to the live feed only after the row is committed, and stores and publishes
under one lock, so the live feed is in cursor order.

What the client must do:

- Remember the `cursor` of the last item received, and reconnect with it as `resume_after`.
- Still dedupe on `event_id`. Delivery stays at-least-once (D6).
- Expect events in arrival order, not frame-time order. Place overlays by `ts_utc`/`pts` (D16).

Statuses:

- `FAILED_PRECONDITION`: `schema_version` is not one the server streams (today only `1`). Sent
  before any event.
- `RESOURCE_EXHAUSTED`: the client fell behind its live buffer (`EventStream:SubscriberBuffer`,
  default 1024 events) and was cut off, so that a slow reader never holds up ingestion. The message
  names the last cursor sent. Reconnect with that `resume_after`, and the store fills the gap.

Not covered yet: a client whose cursor is greater than anything stored (for example after the
database was replaced) gets live events only, with no error.

## Every request carries schema_version

Every request message has `uint32 schema_version = 1`. `0` (unset) is refused, as is any version the
server does not read. The server checks it before doing anything else, through the one helper
`SchemaVersionGate.Require` in the Service project, and answers `FAILED_PRECONDITION` naming the
received version and the supported ones. Any new rpc must carry the field and call the helper first.
