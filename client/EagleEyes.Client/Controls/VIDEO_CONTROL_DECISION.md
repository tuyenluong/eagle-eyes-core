# Where the video control lives

Decision: a reusable `VideoView` control lives in this project under `Controls/`
(`EagleEyes.Client.Controls.VideoView`), exposing one dependency property, `StreamPath`.

Why:
- Both cards that need video ("Camera wall" and "Playback, overlay and alarm list") are in this client
  and consume the same control, so it must not live inside either view.
- The playback card draws overlays on top of it; a UserControl in the same assembly lets it do that
  without a public API across assemblies.
- A separate project is premature before the rendering technology (LibVLCSharp, FFmpeg, ...) is chosen.
  If a native dependency makes it heavy, `Controls/` can be extracted into `EagleEyes.Client.Video`
  without changing callers, because they only use `<controls:VideoView StreamPath="..."/>`.

Rules for the implementer: no gRPC types, no view-model references; it takes a stream path (resolved
against the media server by the control or an injected service) and nothing else. Today it is a placeholder.
