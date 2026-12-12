<h1 align="center"><img src="docs/title.png" alt="link-cs" width="281"></h1>

link-cs implements the **rewrite-bridge passthrough link protocol v1** (contract revision 9) for **C#/.NET and Unity mod developers**, enabling a game to act as a host or guest alongside other games. The protocol is defined by `docs/CONTRACT.md` in the
rewrite-bridge repository; this library is one implementation of it, next to the Rust crate,
[link-java](https://github.com/patodois/link-java) and [link-c](https://github.com/patodois/link-c), and they talk to
each other (see "Interop"). The API has the shape of link-java's `Link`.

**Adding this to a game.** Read the [guide to adding a game](https://github.com/patodois/rewrite-bridge/blob/main/docs/INTEGRATING.md) first: it says whether to build a host or a guest, and has a host loop and a guest loop built against this library and run against rewrite-bridge's `fake_host` and `fake_guest`. Build the DLL with `dotnet build RewriteLink.sln -c Release` and reference it; there is no NuGet package. Not run inside BepInEx or MelonLoader.

- `netstandard2.0`, so it loads in .NET Framework 4.6.1 and later, Mono, .NET and Unity's .NET Standard 2.0 profile.
  C# 7.3 language level, **no package dependencies**: the BCL (sockets, `MemoryMappedFile`, `Volatile`, `Thread.MemoryBarrier`) and, on Unix,
  libc through P/Invoke: `pread`, `preadv` and a read-only `open` for the readers (with managed fallbacks when the binding is missing),
  `mkdir`, `chmod`, `rename` and `link` for the endpoint file and the pixel file on runtimes without the .NET 7 calls, and `geteuid` with
  .NET's own `SystemNative_FStat` for the endpoint file's owner (revision 8; skipped where the runtime has neither).
- Everything binds and connects to `127.0.0.1` only. No threads are created: you call `Poll()`.
- The only `unsafe` code is in `PixelFile` (mapped writer/Windows pointers and pinned Unix I/O buffers).
- Licence: MIT OR Apache-2.0.

## Migrating pixel consumers to 0.3.0

`LinkEvent.Frame` is an unvalidated announcement. `Link` no longer filters frame numbers
before checking slots. Present frames with `reader.ReadLatest(frameReady, wantDepth)`;
`Read` remains an unordered inspection/re-read API. Set `wantDepth` to false to omit depth.
Only successful copies advance order; `SkippedStale` counts duplicate/older nonzero frames.
A null announcement returns null without changing counters. On a new channel, session loss,
or `reader.IsGone`, dispose the old reader and clear the cached image, even when opening a
replacement fails. Discard asynchronous results from replaced readers. This minor version
is intentionally incompatible with old presentation consumers despite unchanged signatures.
Unix uses bounded positional I/O, with a managed FileStream fallback if native pread cannot
be loaded; Windows retains a protected read-only map. See [PIXEL-IO.md](PIXEL-IO.md).


Unix runtimes without a permission-check API refuse `EndpointFile` instead of trusting an
unverifiable token file. Inspect `Link.LastError` after `Poll` to see this refusal (or a missing
endpoint); a successful connection clears it. This affects older .NET, Mono and Unity runtimes.
Use explicit trusted port/token configuration there. Endpoint writers can still create files
for readers on runtimes that can verify their permissions.

## A host

```csharp
using Patodois.RewriteLink;

var host = Link.Host(new LinkConfig("My Game"));          // listens on 127.0.0.1:47800
var events = new List<LinkEvent>();
while (running)                                           // your frame loop
{
    events.Clear();
    host.Poll(events);                                    // never blocks; sends the heartbeats
    foreach (var e in events)
        if (e is LinkEvent.Poses poses) Apply(poses.Values);
        else if (e is LinkEvent.Connected c) Console.WriteLine("guest: " + c.Peer.Game);
    if (host.IsConnected)
        host.SendCamera(Wire.Camera.LookAt(eye, target, 1.0f, 0.1f, 1000f, 1280, 720));   // once per rendered frame
}
host.Close();
```

## A guest

```csharp
var guest = Link.Guest(new LinkConfig("My Rewrite"));     // connects to 127.0.0.1:47800, retrying
while (running)
{
    events.Clear();
    guest.Poll(events);
    foreach (var e in events)
    {
        if (!guest.IsConnected) continue;                // the batch may end with Lost: answer nothing after it
        if (e is LinkEvent.Connected) guest.Spawn(1, "My Rewrite", "demo/cube", "Cube");
        else if (e is LinkEvent.Camera cam)               // the host's view, once per frame
        {
            var pose = Wire.Pose.Identity(1, Wire.NowUs());
            pose.Translation[1] = 1f;                     // metres, +Y up, in the host's world
            guest.SendPoses(new[] { pose });
        }
    }
}
guest.Close();
```

`demo/LinkDemo` is the longer one, the C# twin of link-java's `LinkDemo`: `dotnet LinkDemo.dll host|guest [--port N]
[--seconds S] [--frames] [--orbit] [--big-collision N]`.

## The API

| | |
|---|---|
| `Link.Host(cfg)`, `Link.Guest(cfg)` | Create one side. `LinkConfig` has `Game`, `ControlPort` (47800), `UdpPort`, `HeartbeatMs` (250, clamped to 10..10000), `TimeoutMs` (2000), `ReconnectMs`, `MaxCollisionTriangles`, and, from revision 6, `Token` and `EndpointFile` (below). |
| `Poll()`, `Poll(List<LinkEvent>)` | **Never blocks.** Handshake, reads both channels, heartbeats, at most `CollisionBurst` collision chunks (32, 8 on a stock Linux; revision 9, below), the watchdog. The second form appends to your list, so a frame loop allocates no list. |
| `SendCamera`, `SendPoses`, `SendCollision`, `SendFrame` | State datagrams. `SendCollision` takes 9 floats per triangle, copies them and queues the chunks (paced; a newer snapshot replaces the queued one); more than `Wire.MaxCollisionChunks` (4096) chunks, 925696 triangles, throws `ArgumentException` before anything is copied. `SendCamera` returns the `seq` a guest quotes in `FrameReady.CameraSeq`. |
| `Spawn`, `Despawn`, `SetFocus`, `AnnounceFrames` | Control messages. |
| `Disconnect(reason)`, `Close()` / `Dispose()` | `bye`, half-close, drain (CONTRACT 6.1). `Disconnect` ends the session and does not block; a guest then connects again by itself after `ReconnectMs`, and a host takes the next guest, so to stay disconnected call `Close`. `Close` may block for up to about 250 ms. |
| `IsConnected`, `Peer`, `Focus`, `ControlPort`, `UdpPort`, `Malformed`, `Stale`, `Foreign`, `UnknownEntity`, `SpawnIgnored`, `PoseTimeRaised`, `SendDropped`, `DatagramsSent/Received`, `LinesSent/Received`, `CollisionBurst` | State and statistics. `UdpPort` is the port of the current or next session: with `UdpPort` 0 configured it changes from one session to the next (revision 8). |
| `Tokens.Generate()` / `Link.GenerateToken()`, `Tokens.Equal(byte[], byte[])` | Revision 6: a new token (32 bytes of the OS CSPRNG as 64 lowercase hex digits), and the contract's constant-time comparison. |
| `Endpoint.Write(path, controlPort, token)`, `Endpoint.Read(path)` (an `EndpointInfo` with `ControlPort` and `Token`), `Endpoint.Delete(path)` | Revision 6: the endpoint file as a launcher or a test would use it. `Write` and `Read` throw `EndpointException` (the message never contains the token or the file's contents). |
| `PixelFile.Writer`, `PixelFile.Reader` | The pixel file with the seqlock, colour and the optional linear depth plane. Read a `Frame` datagram with `reader.ReadLatest(frameReady, wantDepth)`, which checks its width and height against the file and the slot header. |
| `Wire`, `Control`, `Quat` | The codecs and small helpers in the link's conventions (right-handed, +Y up, +Z front). |

Events are `LinkEvent.Connected`, `Lost`, `HandshakeFailed`, `Camera`, `Poses`, `Collision`, `Frame`, `Spawn`, `Despawn`,
`Focus`, `FrameChannel`. Every public method of `Link` takes the link's lock, so a game thread can send while a helper thread polls.
`PixelFile.Reader` is not thread-safe: use one reader per thread (`PixelFile.Writer` is, but one thread should do the writing).
Sending without a session throws `NotConnectedException`. One `Poll` can return an event and then `Lost` in the same batch (the peer's
line and its `bye` arrived together), so the session may already be over when you look at an event: answer an event only while
`IsConnected` is true, as the samples above do. A value the contract forbids throws `WireException`, and so do a required
string that is null (`Spawn` without a provider, a `Bye` without a reason), `Wire.Decode` with a length outside its buffer and
`Wire.Chunks` with a negative count or fewer floats than the count needs.

## Contract revision 9

Revision 9 (section 9.5) sizes the collision burst to the receive buffer: a `Poll` sends at most `Wire.CollisionBurst(granted)` collision
datagrams, `granted / 49152` from 1 to 32, where `granted` is the `ReceiveBufferSize` the system reports for the link's own UDP socket after the
request for 4 MiB (8 if it cannot be read). `Link.CollisionBurst` is the link's value, recomputed when a new session opens a new socket. A stock
Linux grants 425984 (`net.core.rmem_max` 212992, reported twice), so the burst is 8 there; macOS and Windows grant the 4 MiB and keep 32. Before,
the library divided by 12000 and kept 32 on a stock Linux, where 26 full chunks fill the buffer, so a 400-chunk snapshot never completed (the two
"review M2" tests failed there). Nothing on the wire changed.

## Contract revision 8

Revision 8 changes no message, field, datagram or file layout; it settles nine local rules (section 12 of the contract), all implemented here, each
with tests in `tests/RewriteLink.Tests/Rev8Tests.cs` beside the shared vectors:

- **Candidates** (section 2). While no session is live a host holds up to 4 connections that have not sent a complete first line. The first whose
  first line is an acceptable `hello` (the token first) becomes the session and the others are told `busy`; a refused first line closes that
  connection only; a fifth connection displaces the oldest, even one that has sent part of a line, with a `bye` of its own reason. Each poll reads
  the candidates it holds, oldest first, and then reads every connection it accepts at once. `busy` is answered only while a session is live.
- **Bounds per poll** (sections 2, 6.1). At most 8 accepts per poll (the listen backlog is 128), at most 16 sockets closing (one more closes the
  oldest at once, without its drain), at most 1024 datagrams read per poll with a session and 64 without.
- **The UDP socket** (section 2). During a session it is connected to the peer's address, so the system drops other senders' datagrams before
  they are read. It is never disconnected: when a session on it ends it is replaced by a new socket, on a new automatic port (`UdpPort` 0) or, for
  a fixed port, on the same port after the old one is closed (.NET refuses a second `Connect` on a socket, so the same socket is not connected
  again; if another process took the fixed port in that moment, the next session uses an automatic port and `LastError` says so). The next
  `hello` announces the new port. An unreachable peer port on a send or a receive (`ECONNREFUSED`, `WSAECONNRESET`) is a lost datagram.
- **Pose order** (sections 5, 7, 8, 9.4). `SendPoses` never sends an entity a `time_us` lower than the last one it sent it: it sends the last
  value plus one microsecond (the largest value stays itself), counts it in `PoseTimeRaised`, and leaves the caller's `Pose` as it was. A pose with
  `Wire.PoseTeleport`, and the first pose after `Spawn` (or `Despawn` and `Spawn`) of the entity, may carry any time. The receiver does the same: a
  teleport is used whatever its time, a second `spawn` of a live entity forgets the time of its last pose, and a plain older pose is still dropped.
- **Windows pixel paths** (section 9.6, item 5). Before any file call, `PixelFile.Reader.Open` accepts only a drive-letter path (`X:\...`,
  `X:/...` or `\\?\X:\...`) whose last component is not a device name (`CON`, `NUL`, `COM1`, ...), and then only a drive whose
  `DriveInfo.DriveType` is `Fixed` or `Ram`: no UNC path, device path or network drive is looked up. A directory link to a share inside an
  accepted path is not caught (the contract's optional check of the handle's final path is not made). A `PixelFile.Writer` whose file would not
  pass that check throws `NotSupportedException` and creates nothing: such a sender has no pixel channel.
- **Numbers** (section 8, "Syntax of a line" 9). A number literal anywhere in a line is refused exactly when its correctly rounded double is not
  finite: at or above 2^1024 - 2^970 in magnitude, decided on the digits against that value's 309 digits. `1.7976931348623158e308` and
  `1.797693134862315807e308` are accepted (revision 7's code refused them), `1.797693134862315808e308` is not.
- **A side that was not running** (sections 6, 7). A poll that finds more than a timeout since the previous poll restarts the watchdog, a
  candidate's wait for its first line and a guest's wait for the host's `hello` at that poll. Polling less often than the timeout is not conforming.
- **The files** (sections 6.2, 9.6). On Unix the pixel file is created with mode 0600 from the moment it exists at its path: on .NET 7+ by the
  runtime's exclusive open with `FileStreamOptions.UnixCreateMode` (found by reflection); elsewhere as the endpoint file is, in a 0700 directory
  beside it, set to 0600 before anything is written and given its name with `link`, which never replaces a file. The endpoint file's reader also
  refuses, on Unix, a file that does not belong to the process's effective user. .NET has no API for a file's owner; the library asks .NET's own
  native shim (`SystemNative_FStat`, which the runtime uses for its files on Unix) and trusts its answer only when the mode it reports agrees with
  `File.GetUnixFileMode` on the same handle. Where the runtime cannot tell (Mono, Unity, .NET Framework, or a shim it does not recognise), the file
  is judged by its mode alone; those runtimes refuse endpoint files anyway, since they cannot read the mode either.
- **Error texts and peer text** (sections 6.2, 8). The reason of a `bye` sent for a refused or malformed line, and the `HandshakeFailed` or `Lost`
  reason for it, are fixed texts that quote nothing from the line ("heartbeat_ms outside 10 to 10000", "unexpected character"). The peer's `bye`
  reason, the `game` of its `hello` and a `spawn` name reach the application with every character below U+0020 and U+007F replaced by a space;
  `provider`, `asset`, `path` and the token are handed on as sent.

## Authentication: the token and the endpoint file (contract revision 6, version 0.2.0)

A host may require a token, and hand it to the guest through a file that only the user can read. Both are off by default, and a host without a
token behaves exactly as in revision 5.

```csharp
// host: a token is made, the file is written after the control port is bound, and deleted by Close()
var host = Link.Host(new LinkConfig("My Game") { ControlPort = 0, EndpointFile = path });
// guest: before every connection attempt it reads the file and uses its port and token (no file: no attempt, it tries again after ReconnectMs)
var guest = Link.Guest(new LinkConfig("My Rewrite") { EndpointFile = path });
```

- `LinkConfig.Token`: for a host the token it requires, for a guest the one it sends in its `hello` (`"token"`). 1 to 256 bytes of UTF-8 (bytes, not
  characters), no U+0000, otherwise `Link.Host` and `Link.Guest` throw `ArgumentException` (the message never shows the token). A host with `EndpointFile`
  and no `Token` makes one with `Tokens.Generate()` and requires it.
- A host with a token checks it before anything else in the guest's `hello`, in constant time, and answers a missing, empty, too long or different one with
  `{"type":"bye","reason":"unauthorized"}` (and a `HandshakeFailed` event with the reason `unauthorized`), nothing more. A guest sees the same word in its
  `HandshakeFailed` reason and reads the file again before it retries. A host without a token ignores the field.
- `LinkConfig.EndpointFile`: a host writes `{"control_port":N,"token":"..."}` there after `Bind`, atomically and owner-only from the moment the data
  exists, and deletes it in `Close()`; if the file cannot be written, creating the host throws `EndpointException` and the port is closed. A reader refuses
  anything but a regular file of at most 4096 bytes with a valid `control_port` and `token`, and on Unix a file whose mode grants anything to the group or others,
  or, from revision 8, that belongs to another user (where the runtime can tell, see "Contract revision 8").
- Nothing prints a token: not `LinkConfig.ToString()`, `EndpointInfo.ToString()` or `Control.Hello.ToString()`, not an exception message, an event reason or a `bye`.
- What it protects against and what it does not (other users and processes that cannot read the file: yes; a squatter on the control port: yes, because the file is
  written only after the bind; processes of the same user and administrators: no; encryption: none) is in section 6.2 of the contract.

How the file is written on `netstandard2.0`: on Unix a directory with mode 0700 is made next to the target, the temporary file is created in it, set to 0600 before the
first byte is written, renamed over the target, and the directory is removed. On .NET 7+ the runtime's own calls do this (found by reflection); on Mono, Unity and the like,
libc's `mkdir`, `chmod` and `rename` (not `open` with a mode, which is a variadic argument that P/Invoke cannot pass on Apple arm64). The tests run both paths. On Windows the file is
created with `FileMode.CreateNew` beside the target and moved over it (`File.Replace`, or `File.Move` if the target is new, with a tiny window in between): the per-user ACL of
the directory (`%LOCALAPPDATA%`) is what keeps others out. The Windows path runs in CI on `windows-latest`: a host with an endpoint file writes it, a guest reads it and closing deletes it, and the endpoint vectors pass there (47 cases, 4 of them skip themselves on Windows: file modes and a FIFO). The test of the write and read round trip with the runtime's calls and with libc's is Unix only, and no test checks the directory's ACL.

The reader's permission check (`mode & 077`) uses `File.GetUnixFileMode`, available from .NET 7. Unix runtimes without either permission API refuse endpoint files rather than trust an unverifiable token. This includes older Mono/Unity/.NET runtimes; applications there can still supply an explicit port and token through their own trusted configuration. Like the pixel
reader, it tells a FIFO or device from a regular file by its size 0 before opening, and on Linux and macOS it opens the file with
`O_NONBLOCK`, so a FIFO put there after the check is refused instead of blocking the guest (see "Regular file check" below).

## Contract revision 5 (and 4)

Revision 5 keeps wire compatibility with revision 4 (protocol v1) and only makes the validation stricter; version 0.1.2 of the library followed it:

- a `\u0000` escape is an error in any string or key of a control line, wherever in the line it is (an unknown field, a nested value, a value
  that a later duplicate key overrides); a string handed to the control writer (`game`, `provider`, `asset`, `name`, a reason, a path) has
  U+0000 replaced by U+FFFD;
- a collision snapshot has at most `Wire.MaxCollisionChunks` = 4096 chunks (925696 triangles): a `chunk_count` above it makes the datagram
  malformed, `Wire.Encode` refuses it, and `Link.SendCollision` and `Wire.Chunks` refuse a bigger snapshot before they copy or allocate for it;
- the pixel file reader skips a `Frame` whose datagram width or height is 0 or above the file's, or whose slot header has a width or height of
  0, above the file's or different from the datagram's, before it copies a pixel (`Reader.Read(FrameReady, bool)` and
  `Reader.Read(frame, slot, width, height, wantDepth)`; the older `Read(frame, slot, wantDepth)` is kept so that existing programs still build, but it cannot compare with the datagram, checks the
  slot header against the file only and is **not conformant** to contract section 9.6). Frame 0 is always skipped. The slot is found by the number the datagram names; it does not have to be `frame % slots`;
- already the case and now written down in the contract: the last of a repeated key wins, a `null` optional field is absent, a `bye` without a
  reason is valid (its `Reason` is `""`), `protocol` and `min_protocol` are `u16`, the decoder delivers the values of a known kind as sent.

Revision 4, all of it implemented, each rule with a test that fails without it:

- paced collision, at most 32 chunks per `Poll` (revision 9: fewer if the OS granted a small receive buffer, 8 on a stock
  Linux), a newer snapshot replaces queued chunks; a 4 MiB UDP receive buffer is requested;
- a new `frame_channel` requires a new pixel reader and cleared cached pixels; datagrams are accepted only from `127.0.0.1:<peer port>`;
- poses only for spawned entities, at most 1024 live ones (`UnknownEntity`, `SpawnIgnored`); revision 8 adds the pose order above;
- `heartbeat_ms` 10 to 10000: out of range in a `hello` is a handshake error, in your own config it is clamped;
- the pixel file reader: an absolute path to a regular file, width and height at most 16384, at most 2^26 pixels,
  `stride == width * 4`, checked arithmetic for every size, a length check before each read and bounded Unix positional I/O (revision 7); the
  writer: created with `FileMode.CreateNew`, never resized or truncated, the same limits, deleted at the end;
- control lines of at most 65536 bytes, strict UTF-8, and a JSON reader that agrees with the reference on every case of the
  shared corpus (the same corpus as link-java and link-c; nothing outside it has been compared; number ranges are decided on the digits as
  revision 8 says, so the answer does not depend on the runtime's `double.Parse`);
- after `bye`: half-close, drain for at most 200 ms, close; a received `bye` wins over the reset that follows it (the test of this
  runs on Linux and macOS: on Windows a reset discards the unread `bye`, as the contract says).

What .NET cannot do, and what is done instead:

- **Regular file check.** There is no `lstat`/`fstat` and no non-blocking open in `netstandard2.0`. The reader refuses a symlink or
  directory by its attributes and a FIFO, device or socket by its size (0, where a pixel file needs at least 64 bytes), all before
  opening the file. On Linux and macOS (x86 and ARM) it then opens the file with libc's `open(path, O_RDONLY | O_NONBLOCK)`: a call
  with two named arguments, not the variadic mode argument that P/Invoke cannot pass on Apple arm64. A FIFO that a peer swaps in
  between the check and the open therefore opens at once and is refused because it cannot seek, and a device fails the length check;
  a test swaps one in at that moment. Elsewhere, or where the runtime cannot bind `open`, the file is opened as before, and a FIFO
  swapped in at that moment blocks the calling thread until a writer opens it. There is still no device/inode comparison of the
  handle with the path (the contract asks for one where there is `fstat`), so a regular file swapped in is read and checked like any other.
- **Seqlock ordering** is explained in the comment at the top of `PixelFile.cs`: `Volatile.Read` (acquire) and `Volatile.Write`
  (release), and `Thread.MemoryBarrier()` (a full fence, stronger than the contract's acquire and release fences) where the contract has a
  fence. 64-bit processes only (a 64-bit access to the lock word is atomic there); `PixelFile` throws on a big-endian machine.

Choices that the contract leaves open, made as in link-c: a collision snapshot of more than `MaxCollisionTriangles` (2097152, above what 4096
chunks can hold, so only a lower value of your own ever applies) is dropped and counted as malformed; a `hello` with `udp_port` 0 is rejected; one line goes to `Console.Error` per session when a peer
overflows the entity table.

## Loading it in BepInEx or MelonLoader

BepInEx and MelonLoader load managed mods into Unity games, and a mod is a class library. What I know and what follows from it;
**none of this has been run inside either of them**:

1. Reference `RewriteLink.dll` from your mod project (the file from `src/RewriteLink/bin/Release/netstandard2.0/`), and ship it next to
   your mod's DLL (for BepInEx in your plugin's folder under `BepInEx/plugins`; for MelonLoader check whether it wants it in `Mods` or
   `UserLibs`): the loader has to find it when your mod needs it.
2. Create the `Link` in your mod's start-up code, and call `Poll(List<LinkEvent>)` from the code that runs once per frame on the main
   thread (a BepInEx plugin's `Update()`, a MelonLoader mod's `OnUpdate()`). Poll never blocks, so it is safe there; the library starts no
   thread. Reuse the list you pass in.
3. Call `Close()` when the game quits (it can block for about 250 ms), not from a per-frame path.
4. Convert the game's coordinates to the link's (right-handed, +Y up, +Z front, metres) at the boundary, as CONTRACT.md section 4
   describes. Unity is left-handed with +Y up: the conversion is your mod's job, and the contract's example shows how to write one down.
5. `PixelFile` needs `System.IO.MemoryMappedFiles`, which `netstandard2.0` has, but I have not checked that every Unity runtime and API
   profile ships it. The sockets and control channel do not use it, so a mod that only needs poses, cameras and collision works without.
   The assembly contains `unsafe` code (verification is off in Mono's default setup; IL2CPP games are untested).

## Build and test

```
dotnet build RewriteLink.sln -c Release
dotnet run --project tests/RewriteLink.Tests -c Release       # a plain console runner: exits 1 if a test fails
```

The tests are the C# port of link-java's and link-c's: the worked example of CONTRACT.md section 11 byte for byte, the codecs, a fuzz of
malformed datagrams (20000 random buffers, every prefix of every valid one, 20000 mutations: only `WireException` may come out) and of
100000 mutated control lines, 30000 junk datagrams at a live host, the JSON corpus, live sessions over loopback, every revision 4, 5 and 8 case, and
the seqlock under contention (a writer thread lapping a two-slot file against a reader thread: the seqlock reader accepts no torn frame,
which is asserted; the same copy without the lock check is run alongside and the torn copies it gets are printed, not asserted), the revision 6 token and endpoint file (constant-time comparison, generation, writing and reading with
both the runtime's calls and libc's, a live host and guest through an endpoint file, a restarted host, secrecy), and the shared test vectors (see below).

## Shared test vectors

`tests/vectors/link/` holds the shared test vectors of the link protocol: control lines, datagrams, pixel files, scripted sessions
over real sockets and endpoint files, each with the section of CONTRACT.md it comes from. They are derived from the contract alone and every implementation
(Rust, Java, C and this one) runs the same files; `tests/vectors/link/README.md` describes the formats and `GAPS.md` what the contract
leaves open. The directory is a **copy** of `tests/vectors/link` in the rewrite-bridge repository, without its generator, pinned by digest:
`tests/RewriteLink.Tests/VectorTests.cs` checks every file against `SHA256SUMS`, that no other file is there, and that the SHA-256 of
`SHA256SUMS` equals its constant `VectorsDigest`. The copy is marked `-text` in `.gitattributes`, so no line-ending conversion touches it.

The runner runs with the other tests (`dotnet run --project tests/RewriteLink.Tests -c Release`). It lists all failing vectors together, with
id, section and basis. `RBL_VECTORS_DIR` points it at another copy, `RBL_VECTORS_SKIP_LARGE=1` skips the cases that need a sparse file of up
to 1 GiB (also useful on a filesystem without sparse files). Vectors this library is known to fail are in `KnownDisagreements` in
`VectorTests.cs`, each with the reason: a known vector is reported but does not fail the run, and one that starts to pass does, so the list
cannot go stale.

To update the vectors, run `scripts/sync-link-vectors.sh <path to this repository>` in the rewrite-bridge repository. It replaces
`tests/vectors/link/`, makes sure `.gitattributes` has the `-text` line and prints `VECTORS_DIGEST = ...`; put that value in `VectorsDigest`,
then run the tests and deal with new or changed vectors (a failing one either gets fixed or goes into `KnownDisagreements` with its reason).

## Interop

`tests/RewriteLink.InteropPeer` is this library's side of the scripted cross-language session of rewrite-bridge (`tests/interop/README.md`
there): one host and one guest process run handshake, spawn and focus, five lock-step frames with camera, poses, a collision snapshot and a
frame with depth through a real pixel file, then despawn and bye, and each prints a result line that the driver there compares. After
`dotnet build RewriteLink.sln -c Release`:

```
dotnet tests/RewriteLink.InteropPeer/bin/Release/net8.0/InteropPeer.dll host  --port 47810 --label cs
dotnet tests/RewriteLink.InteropPeer/bin/Release/net8.0/InteropPeer.dll guest --port 47810 --label cs
```

(start the host first; the guest retries until a host answers). With `--endpoint FILE` (revision 6) the host runs with `--port 0`, generates a token and writes `FILE`, and the
guest gives its library `FILE` instead of a port; `--expect-unauthorized` (host) and `--wrong-token` (guest) run the refusal scenario. The last stdout line is `RBL-INTEROP-RESULT {json}`, the exit status is 0
if every check passed. For the rewrite-bridge driver, set `RBL_PEER_CS="dotnet <path>/InteropPeer.dll"`.

`tests/interop.sh` runs the demo against itself and against the Rust `fake_host` / `fake_guest`, link-java's `LinkDemo` and link-c's `demo`,
in both roles, each pair twice: with the guest rendering a 320x240 frame with a depth plane for every camera, and with the host sending a
400-chunk (90400 triangles) collision snapshot every second. See the header of the script for the environment variables.

## Notes and limits

- Developed on macOS (arm64, .NET 8). The CI workflow builds the solution and runs the test project on Linux, macOS and
  `windows-latest` (.NET 8 SDK). The runner prints how many tests passed, were skipped and failed; a test that cannot run on the
  platform (Unix file modes, FIFOs, positional I/O on Windows) is reported as skipped, not passed. On Windows what runs includes
  the live sessions in one process over loopback (Winsock, non-blocking connect), the pixel file and the shared vectors, and the
  endpoint file through a host and a guest (`File.Replace`/`File.Move`). The demo host and guest against each other
  (`tests/interop.sh`) run on Linux and macOS only; that step is skipped on Windows. **Never run on Windows:** the two-process
  demo, the cross-language interop, a game process (Unity, Mono, IL2CPP), and Wine. No test checks the endpoint file's per-user ACL.
- Strings are UTF-16 in memory and UTF-8 on the wire; text that is not valid UTF-16 is sent with U+FFFD.
