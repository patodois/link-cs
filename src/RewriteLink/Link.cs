using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Patodois.RewriteLink
{
    /// <summary>There is no session: connect first (the guest keeps trying; the host waits for a guest).</summary>
    public sealed class NotConnectedException : InvalidOperationException
    {
        public NotConnectedException() : base("not connected") { }
    }

    /// <summary>
    /// One side of a passthrough link (host or guest), protocol v1, contract revision 8. Create it with <see cref="Host"/> or <see cref="Guest"/>,
    /// then call <see cref="Poll()"/> regularly, more often than the timeout (a side that polls less often is not conforming: its peer hears no
    /// heartbeat); it never blocks. Every public method takes the link's lock, so a game thread may send while a helper thread polls. Everything
    /// binds and connects to 127.0.0.1 only.
    /// </summary>
    public sealed class Link : IDisposable
    {
        private const long ConnectTimeoutMs = 1000;

        // The bounds of CONTRACT.md section 2 (revision 8), at the reference values the shared tests assume.
        /// <summary>Host: connections accepted at most per poll; the others wait in the system's backlog for the next poll.</summary>
        internal const int MaxAcceptsPerPoll = 8;
        /// <summary>Host: connections held at most while no session is live, each until its first complete line; a new one displaces the oldest.</summary>
        internal const int MaxCandidates = 4;
        /// <summary>Sockets held at most while they close (the drain of section 6.1); one more closes the oldest at once, without its drain.</summary>
        internal const int MaxClosing = 16;
        /// <summary>Datagrams read at most per poll while a session is live; the rest wait in the socket for the next poll.</summary>
        internal const int MaxDatagramsPerPoll = 1024;
        /// <summary>Datagrams read, and discarded, at most per poll while no session is live; none of them can be the peer's.</summary>
        internal const int MaxDatagramsWithoutSession = 64;
        /// <summary>The listen backlog: room for the connections that wait while a poll accepts at most <see cref="MaxAcceptsPerPoll"/>.</summary>
        private const int ListenBacklog = 128;

        /// <summary>A guest's states. A host is Idle or Live: the connections it holds before a session are its candidates.</summary>
        private enum State { Idle, Connecting, Handshake, Live }

        // ---------------------------------------------------------------- the control connection

        /// <summary>A control connection: non-blocking socket, line reader and write queue.</summary>
        private sealed class Ctl
        {
            public Socket Sock;
            public byte[] RBuf = new byte[0];
            public int RStart, RLen;
            public byte[] WBuf = new byte[0];
            public int WLen;
            public string Fatal; // the stream is unusable (line too long, not UTF-8)
            public string End;   // the peer closed or the read failed: applies after the last complete line
            public string WriteFailed; // a write failed: nothing more is written; the next poll handles the lines read and ends the session

            public Ctl(Socket s)
            {
                Sock = s;
                s.Blocking = false;
                try { s.NoDelay = true; } catch (SocketException) { }
            }

            public bool Queue(Control c)
            {
                byte[] line = Control.Utf8.GetBytes(c.ToLine());
                if (line.Length > Wire.MaxLine) return false;
                if (WLen + line.Length > WBuf.Length) Array.Resize(ref WBuf, Math.Max(WBuf.Length * 2, WLen + line.Length));
                Buffer.BlockCopy(line, 0, WBuf, WLen, line.Length);
                WLen += line.Length;
                return true;
            }

            /// <summary>
            /// Writes as much as the socket takes without blocking. A failed write is remembered in <see cref="WriteFailed"/>, the unsent bytes
            /// are dropped and nothing more is written; the session ends at the next poll, after the lines already received (CONTRACT.md 6.1: a
            /// received bye decides). Returns the reason only for the backlog rule (CONTRACT.md 7), which ends the session at once; else null.
            /// </summary>
            public string Flush()
            {
                if (WriteFailed != null) return null;
                string err = FlushTo(Sock, WBuf, ref WLen);
                if (err == WriteFailedReason) { WriteFailed = err; WLen = 0; return null; }
                return err;
            }

            public const string WriteFailedReason = "control write failed";

            public static string FlushTo(Socket s, byte[] wbuf, ref int wlen)
            {
                int off = 0;
                while (off < wlen)
                {
                    SocketError err;
                    int n;
                    try { n = s.Send(wbuf, off, wlen - off, SocketFlags.None, out err); }
                    catch (SocketException) { return WriteFailedReason; }
                    catch (ObjectDisposedException) { return WriteFailedReason; }
                    if (err == SocketError.WouldBlock || err == SocketError.InProgress) break;
                    if (err != SocketError.Success) return WriteFailedReason;
                    if (n <= 0) break;
                    off += n;
                }
                if (off > 0)
                {
                    Buffer.BlockCopy(wbuf, off, wbuf, 0, wlen - off);
                    wlen -= off;
                }
                return wlen > Wire.MaxPendingControl ? "peer stopped reading the control channel" : null;
            }

            /// <summary>Reads what is there; a closed or failed stream is remembered in <see cref="End"/>.</summary>
            public void Fill()
            {
                if (End != null || Fatal != null) return;
                if (RStart > 0)
                {
                    Buffer.BlockCopy(RBuf, RStart, RBuf, 0, RLen - RStart);
                    RLen -= RStart;
                    RStart = 0;
                }
                while (true)
                {
                    if (RLen > 4 * Wire.MaxLine) break; // let the caller process what it has first
                    if (RBuf.Length - RLen < 8192) Array.Resize(ref RBuf, Math.Max(16384, RBuf.Length * 2));
                    SocketError err;
                    int n;
                    try { n = Sock.Receive(RBuf, RLen, 8192, SocketFlags.None, out err); }
                    catch (SocketException) { End = "control read failed"; break; }
                    catch (ObjectDisposedException) { End = "control read failed"; break; }
                    if (err == SocketError.WouldBlock || err == SocketError.InProgress) break;
                    if (err != SocketError.Success) { End = "control read failed"; break; }
                    if (n == 0) { End = "connection closed"; break; }
                    RLen += n;
                }
            }

            /// <summary>The next complete line (with its newline), or null if there is none or the stream is unusable (<see cref="Fatal"/>).</summary>
            public string NextLine()
            {
                int nl = Array.IndexOf(RBuf, (byte)'\n', RStart, RLen - RStart);
                if (nl < 0)
                {
                    if (RLen - RStart >= Wire.MaxLine) Fatal = "control line too long";
                    return null;
                }
                int n = nl + 1 - RStart;
                if (n > Wire.MaxLine) { Fatal = "control line too long"; return null; }
                string s;
                try { s = Control.Utf8Strict.GetString(RBuf, RStart, n); }
                catch (DecoderFallbackException) { Fatal = "control line is not UTF-8"; return null; }
                RStart += n;
                return s;
            }

            public void CloseQuietly()
            {
                try { Sock.Close(); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>
        /// A control connection being closed gracefully (CONTRACT.md 6.1): flush the last bytes (usually a bye), half-close the write
        /// side, then read and discard what the peer still sends until it closes too or 200 ms pass, and only then close the socket.
        /// Closing a socket that holds unread data makes the OS send a reset, which on Windows can destroy the bye.
        /// </summary>
        private sealed class Closing
        {
            public readonly Socket Sock;
            public byte[] WBuf;
            public int WLen;
            public readonly long Deadline;
            public bool Shut;
            private readonly byte[] _junk = new byte[4096];

            public Closing(Ctl c, long now)
            {
                Sock = c.Sock; WBuf = c.WBuf; WLen = c.WLen; Deadline = now + Wire.LingerMs;
            }

            /// <summary>Makes progress without blocking; false once the socket is closed.</summary>
            public bool Pump(long now)
            {
                if (now >= Deadline || Ctl.FlushTo(Sock, WBuf, ref WLen) != null) return Done();
                try
                {
                    if (!Shut)
                    {
                        if (WLen > 0) return true;
                        Sock.Shutdown(SocketShutdown.Send);
                        Shut = true;
                    }
                    for (int i = 0; i < 64; i++)
                    {
                        SocketError err;
                        int n = Sock.Receive(_junk, 0, _junk.Length, SocketFlags.None, out err);
                        if (err == SocketError.WouldBlock || err == SocketError.InProgress) return true;
                        if (err != SocketError.Success || n == 0) return Done();
                    }
                    return true;
                }
                catch (SocketException) { return Done(); }
                catch (ObjectDisposedException) { return Done(); }
            }

            /// <summary>Closes the socket at once, without the rest of the drain (the bound on closing sockets, CONTRACT.md 2 and 6.1, revision 8).</summary>
            public void Abort() { Done(); }

            private bool Done()
            {
                try { Sock.Close(); } catch (SocketException) { } catch (ObjectDisposedException) { }
                return false;
            }
        }

        /// <summary>
        /// Host: a connection that has not yet delivered a complete first line, while no session is live (CONTRACT.md 2, revision 8). At most
        /// <see cref="MaxCandidates"/> are held; the first whose first line is an acceptable hello becomes the session.
        /// </summary>
        private sealed class Candidate
        {
            public readonly Ctl Ctl;
            /// <summary>When its wait for a first line began: when it was accepted, or later if this side was not running (CONTRACT.md 7).</summary>
            public long Since;
            public Candidate(Ctl ctl, long since) { Ctl = ctl; Since = since; }
        }

        private sealed class Assembly
        {
            public uint Query;
            public int Count, Received;
            public float[] Center;
            public float Radius;
            public float[][] Chunks;
            public int[] ChunkTriangles;
            public long Triangles;
        }

        // ---------------------------------------------------------------- state

        private readonly object _gate = new object();
        private readonly Role _role;
        // What the link needs from its LinkConfig, copied when it is created: later changes to the caller's object, or to the current
        // directory, change nothing.
        private readonly string _game;
        private readonly int _cfgControlPort;    // guest: the host's port when there is no endpoint file
        private readonly string _cfgToken;       // guest: the token when there is no endpoint file
        private readonly string _endpointPath;   // absolute, or null
        private readonly long _cfgTimeoutMs, _reconnectMs;
        private readonly int _maxCollisionTriangles;
        private readonly long _heartbeatMs;
        private readonly Socket _listener; // host only
        // The UDP socket and its port, for the session to come or the one in progress. While a session is live the socket is connected to the
        // peer, so the system drops every other sender's datagrams before they are queued (CONTRACT.md 2, revision 8). It is never disconnected:
        // on macOS dissolving the association rebinds the socket to 0.0.0.0, and on Linux it releases a port the system chose. When a session on
        // a connected socket ends, the socket is replaced by a new, unconnected one (see RenewUdp), on a new automatic port or on the same fixed
        // port, and the next hello announces its port. (.NET refuses a second Connect on a socket, so the same socket is not connected again.)
        private Socket _udp;
        private int _udpPort;
        private bool _udpConnected;
        private readonly int _cfgUdpPort;
        private readonly int _controlPort;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _collisionBurst;
        private readonly byte[] _rx = new byte[2 * Wire.MaxDatagram];
        private readonly byte[] _tx = new byte[Wire.MaxDatagram];
        private EndPoint _from = new IPEndPoint(IPAddress.Any, 0);

        private State _state = State.Idle;
        private long _nextTry, _since;
        private Socket _connecting;
        private Ctl _ctl;
        private PeerInfo _peer;
        private IPEndPoint _peerEp;
        private long _timeoutMs, _lastHeard, _lastBeat;
        /// <summary>Connections being closed gracefully, oldest first; at most <see cref="MaxClosing"/>.</summary>
        private readonly List<Closing> _closing = new List<Closing>();
        /// <summary>Host: the connections held while no session is live, oldest first (CONTRACT.md 2, revision 8).</summary>
        private readonly List<Candidate> _candidates = new List<Candidate>();
        /// <summary>When the previous poll began, to tell a pause of this side's own from the peer's silence (CONTRACT.md 7, revision 8).</summary>
        private long _lastPoll;
        private readonly List<LinkEvent> _events = new List<LinkEvent>();
        private uint _seq;
        private uint _nextQuery = 1;
        private Role _focus = Role.Host;

        private List<Wire.CollisionChunk> _cq = new List<Wire.CollisionChunk>();
        private int _cqNext;

        private bool _hasLastCamera;
        private uint _lastCamera;
        /// <summary>The peer's live spawned entities, each with the time_us of the last pose used for it: 0 before the first, and again after a
        /// second spawn of the entity (CONTRACT.md 7, revision 8).</summary>
        private readonly Dictionary<uint, ulong> _entities = new Dictionary<uint, ulong>();
        /// <summary>The time_us of the last pose this side sent for each of its own entities, which the next one may not go below (CONTRACT.md 5,
        /// revision 8). Forgotten on spawn, despawn and at the end of the session.</summary>
        private readonly Dictionary<uint, ulong> _sentPoseTimes = new Dictionary<uint, ulong>();
        private bool _spawnIgnoredLogged;
        private bool _hasLastCollision;
        private uint _lastCollision;
        private Assembly _assembly;
        private bool _closed;
        private string _lastError;

        /// <summary>Latest local connection or control error, without token contents; cleared on successful connection.</summary>
        public string LastError { get { lock (_gate) { return _lastError; } } }

        // revision 6 (CONTRACT.md 6.2)
        private byte[] _tokenBytes;     // host: the UTF-8 bytes of the token it requires (configured or generated), else null
        private string _helloToken;     // guest: the token for the connection attempt in progress (the configured one, or the endpoint file's)
        private bool _endpointWritten;  // host: this link wrote _endpointPath and deletes it when it closes, if it is still its own

        // diagnostics
        public long DatagramsSent, DatagramsReceived, Malformed, Stale, Foreign, SendDropped, LinesSent, LinesReceived;
        /// <summary>Pose records for an entity the peer never spawned (or already despawned); not delivered.</summary>
        public long UnknownEntity;
        /// <summary>Spawns ignored because the peer already had <see cref="Wire.MaxEntities"/> live entities.</summary>
        public long SpawnIgnored;
        /// <summary>Poses this side was asked to send with a time_us lower than the last one it sent for the entity, and sent with that time
        /// plus one microsecond instead (CONTRACT.md 5, revision 8).</summary>
        public long PoseTimeRaised;

        // ---------------------------------------------------------------- construction

        private Link(Role role, LinkConfig cfg)
        {
            _role = role;
            Tokens.CheckConfigured(cfg.Token, "Token");
            if (cfg.EndpointFile != null && cfg.EndpointFile.Length == 0) throw new ArgumentException("the endpoint file path is empty", "EndpointFile");
            if (cfg.ControlPort < 0 || cfg.ControlPort > 65535) throw new ArgumentException("the control port must be 0 to 65535", "ControlPort");
            if (cfg.UdpPort < 0 || cfg.UdpPort > 65535) throw new ArgumentException("the UDP port must be 0 to 65535", "UdpPort");
            if (cfg.TimeoutMs < 0) throw new ArgumentException("the timeout must not be negative", "TimeoutMs");
            if (cfg.ReconnectMs < 0) throw new ArgumentException("the reconnect delay must not be negative", "ReconnectMs");
            _game = cfg.Game ?? "";
            _cfgControlPort = cfg.ControlPort;
            _cfgToken = cfg.Token;
            _endpointPath = cfg.EndpointFile == null ? null : FullPath(cfg.EndpointFile);
            _cfgTimeoutMs = cfg.TimeoutMs;
            _reconnectMs = cfg.ReconnectMs;
            _maxCollisionTriangles = cfg.MaxCollisionTriangles;
            _helloToken = cfg.Token;
            _heartbeatMs = Math.Max(Wire.MinHeartbeatMs, Math.Min(Wire.MaxHeartbeatMs, cfg.HeartbeatMs));
            _cfgUdpPort = cfg.UdpPort;
            _nextTry = Now();
            _lastPoll = _nextTry;
            Socket u = null, l = null;
            try
            {
                u = NewUdp(cfg.UdpPort);
                if (role == Role.Host)
                {
                    l = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    l.Bind(new IPEndPoint(IPAddress.Loopback, cfg.ControlPort));
                    l.Listen(ListenBacklog);
                    l.Blocking = false;
                }
            }
            catch
            {
                if (u != null) u.Close();
                if (l != null) l.Close();
                throw;
            }
            _udp = u;
            _listener = l;
            _udpPort = ((IPEndPoint)u.LocalEndPoint).Port;
            _controlPort = l != null ? ((IPEndPoint)l.LocalEndPoint).Port : cfg.ControlPort;
            _collisionBurst = BurstOf(u);
            if (role == Role.Host)
            {
                // The token and the endpoint file come last, once the control port is bound: a host that failed to bind writes no file, so a guest
                // that reads the file never hands the token to whoever holds the port (CONTRACT.md 6.2).
                try
                {
                    string token = cfg.Token;
                    if (token == null && _endpointPath != null) token = Tokens.Generate();
                    if (token != null) _tokenBytes = Tokens.Bytes(token);
                    if (_endpointPath != null)
                    {
                        Endpoint.Write(_endpointPath, _controlPort, token);
                        _endpointWritten = true;
                    }
                }
                catch
                {
                    u.Close();
                    l.Close();
                    throw;
                }
            }
        }

        /// <summary>A non-blocking UDP socket bound to 127.0.0.1:<paramref name="port"/> (0: a port the system chooses).</summary>
        private static Socket NewUdp(int port)
        {
            var u = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                // Collision snapshots arrive in bursts (CONTRACT.md 2); the OS may grant less, or refuse.
                try { u.ReceiveBufferSize = Wire.RecvBufferBytes; } catch (SocketException) { }
                u.Bind(new IPEndPoint(IPAddress.Loopback, port));
                u.Blocking = false;
                if (!Posix.IsUnix)
                {
                    // ICMP port-unreachable from an earlier send must not make ReceiveFrom fail (SIO_UDP_CONNRESET off); where it still
                    // does, the error is a lost datagram (PollUdp)
                    try { u.IOControl(-1744830452, new byte[] { 0, 0, 0, 0 }, null); } catch (Exception) { }
                }
                return u;
            }
            catch { u.Close(); throw; }
        }

        /// <summary>The absolute form of an endpoint path, resolved once; a path the runtime cannot resolve is kept as given, so that reading or
        /// writing it reports the error as before.</summary>
        private static string FullPath(string path)
        {
            try { return System.IO.Path.GetFullPath(path); }
            catch (Exception) { return path; }
        }

        /// <summary>A new token for <see cref="LinkConfig.Token"/>: 32 bytes of the operating system's CSPRNG as 64 lowercase hex digits (see <see cref="Tokens.Generate"/>).</summary>
        public static string GenerateToken() { return Tokens.Generate(); }

        /// <summary>
        /// Listens for one guest on 127.0.0.1:<c>cfg.ControlPort</c>. Any local process can connect, so a connection proves nothing until its first
        /// line has been read (CONTRACT.md 2, revision 8): while no session is live the host holds up to four connections that have not sent a
        /// complete line yet, and the first whose first line is an acceptable hello becomes the session; the others are then told busy. A fifth
        /// connection displaces the oldest, which is closed with a bye. Each poll accepts at most eight connections and reads each at once, and the
        /// host holds at most sixteen sockets while they close. While a session is live every other connection is told busy.
        /// </summary>
        public static Link Host(LinkConfig cfg) { return new Link(Role.Host, cfg); }

        /// <summary>Connects to a host on 127.0.0.1:<c>cfg.ControlPort</c>, retrying until one answers.</summary>
        public static Link Guest(LinkConfig cfg) { return new Link(Role.Guest, cfg); }

        // ElapsedMilliseconds does not overflow; ElapsedTicks * 1000 did after 106.75 days where Stopwatch.Frequency is 10^9.
        private long Now() { return _clock.ElapsedMilliseconds; }

        public Role Role { get { return _role; } }
        /// <summary>Host: the control port actually bound.</summary>
        public int ControlPort { get { return _controlPort; } }
        /// <summary>
        /// This side's UDP port for the current session, or for the next one. With <see cref="LinkConfig.UdpPort"/> 0 it may differ from one session
        /// to the next: the socket of a session is replaced by a new one when the session ends (CONTRACT.md 2, revision 8).
        /// </summary>
        public int UdpPort { get { lock (_gate) { return _udpPort; } } }

        /// <summary>
        /// Revision 9 (CONTRACT.md 9.5): the collision datagrams one <see cref="Poll()"/> sends at most. At most <see cref="Wire.CollisionPerPoll"/>, fewer
        /// where the system granted this side's UDP socket a small receive buffer, as a stock Linux does (8 there); see <see cref="Wire.CollisionBurst"/>.
        /// It can change when a new session opens a new socket.
        /// </summary>
        public int CollisionBurst { get { lock (_gate) { return _collisionBurst; } } }
        /// <summary>True while there is a session to send on: false from a failed control write until the next <see cref="Poll()"/> ends the session.</summary>
        public bool IsConnected { get { lock (_gate) { return CanSend; } } }
        /// <summary>The peer of the current session, or null.</summary>
        public PeerInfo Peer { get { lock (_gate) { return CanSend ? _peer.Copy() : null; } } }
        public Role Focus { get { lock (_gate) { return _focus; } } }

        /// <summary>Live, and no control write has failed since the last poll.</summary>
        private bool CanSend { get { return _state == State.Live && _ctl.WriteFailed == null; } }

        // ---------------------------------------------------------------- polling

        /// <summary>Does one round of work and returns what happened. Call every few milliseconds (every frame).</summary>
        public List<LinkEvent> Poll()
        {
            var list = new List<LinkEvent>();
            Poll(list);
            return list;
        }

        /// <summary>Like <see cref="Poll()"/>, appending the events to <paramref name="into"/> (no list is allocated).</summary>
        public void Poll(List<LinkEvent> into)
        {
            lock (_gate)
            {
                if (_closed) return;
                long now = Now();
                AfterAPause(now - _lastPoll, now);
                _lastPoll = now;
                for (int i = _closing.Count - 1; i >= 0; i--) if (!_closing[i].Pump(now)) _closing.RemoveAt(i);
                PollConnect(now);
                PollControl(now);
                PollUdp(now);
                PumpCollision();
                PollTimers(now);
                into.AddRange(_events);
                _events.Clear();
            }
        }

        /// <summary>
        /// CONTRACT.md 7 (revision 8): a side that finds more than a timeout between two of its own polls was not running (suspended, stopped in a
        /// debugger, a machine that slept) and cannot judge the other side's silence by that timeout. Every wait by which it judges the other side
        /// starts again at this poll: the watchdog, a host's wait for a candidate's first line and a guest's wait for the host's hello. A shorter
        /// gap counts as it always did.
        /// </summary>
        private void AfterAPause(long sinceLast, long now)
        {
            if (sinceLast > _cfgTimeoutMs)
            {
                foreach (Candidate c in _candidates) c.Since = now;
                if (_state == State.Handshake) _since = now;
            }
            if (_state == State.Live && sinceLast > _timeoutMs) _lastHeard = now;
        }

        private Control.Hello MakeHello(uint protocol, uint? session)
        {
            return new Control.Hello
            {
                Role = _role, Game = _game, Protocol = protocol, MinProtocol = Wire.MinProtocolVersion, UdpPort = (uint)_udpPort,
                HeartbeatMs = (uint)_heartbeatMs, TimeoutMs = (uint)Math.Min(_cfgTimeoutMs, uint.MaxValue), Session = session,
                Token = _role == Role.Guest ? _helloToken : null, // a host never sends one
            };
        }

        private static bool WouldBlock(SocketException e)
        {
            return e.SocketErrorCode == SocketError.WouldBlock || e.SocketErrorCode == SocketError.InProgress || e.SocketErrorCode == SocketError.IOPending;
        }

        private void PollConnect(long now)
        {
            if (_listener != null)
            {
                // The candidates already held are read first, oldest first, before anything new is accepted (CONTRACT.md 2, revision 8).
                if (_candidates.Count > 0)
                {
                    var held = _candidates.ToArray();
                    _candidates.Clear();
                    foreach (Candidate c in held)
                    {
                        if (_state == State.Live) Retire(c.Ctl, "busy", now);
                        else if (ReadCandidate(c, now)) _candidates.Add(c);
                    }
                }
                for (int n = 0; n < MaxAcceptsPerPoll; n++) // the others wait in the backlog for the next poll
                {
                    Socket s;
                    try
                    {
                        if (!_listener.Poll(0, SelectMode.SelectRead)) break;
                        s = _listener.Accept();
                    }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                    Ctl ctl;
                    try { ctl = new Ctl(s); }
                    catch (SocketException) { try { s.Close(); } catch (SocketException) { } continue; }
                    // One guest per host: while a session is live, any other connection is answered busy before anything of it is read.
                    if (_state == State.Live) { Retire(ctl, "busy", now); continue; }
                    if (_candidates.Count >= MaxCandidates)
                    {
                        // Its own reason, not busy: no session is live, and the peer may connect again.
                        Candidate oldest = _candidates[0];
                        _candidates.RemoveAt(0);
                        Retire(oldest.Ctl, "no first line before newer connections arrived", now);
                    }
                    // Read at once, before the next connection is accepted: a guest that sends its hello as soon as it is connected is never the
                    // candidate that silent connections displace.
                    var cand = new Candidate(ctl, now);
                    if (ReadCandidate(cand, now)) _candidates.Add(cand);
                }
                return;
            }
            if (_state == State.Idle && now >= _nextTry)
            {
                int port = _cfgControlPort;
                _helloToken = _cfgToken;
                if (_endpointPath != null)
                {
                    // Before every attempt, the first and each reconnect: the host may have restarted with another port and token. No file, no
                    // attempt; try again after the reconnect delay (no event: the host is just not there yet).
                    EndpointInfo ep;
                    try { ep = Endpoint.Read(_endpointPath); }
                    catch (EndpointException e) { _lastError = "endpoint file: " + e.Message; _nextTry = now + _reconnectMs; return; }
                    port = ep.ControlPort;
                    _helloToken = ep.Token;
                }
                Socket s = null;
                try
                {
                    s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    s.Blocking = false;
                    try { s.Connect(new IPEndPoint(IPAddress.Loopback, port)); }
                    catch (SocketException e) { if (!WouldBlock(e)) throw; }
                    _connecting = s;
                    _state = State.Connecting;
                    _since = now;
                }
                catch (SocketException)
                {
                    _lastError="cannot connect to loopback control port";
                    if (s != null) { try { s.Close(); } catch (SocketException) { } }
                    _nextTry = now + _reconnectMs;
                }
            }
            else if (_state == State.Connecting)
            {
                try
                {
                    if (_connecting.Poll(0, SelectMode.SelectError)) { AbortConnect(now); return; }
                    if (_connecting.Poll(0, SelectMode.SelectWrite))
                    {
                        if ((int)_connecting.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) != 0) { AbortConnect(now); return; }
                        var ctl = new Ctl(_connecting);
                        _connecting = null;
                        if(!ctl.Queue(MakeHello(Wire.ProtocolVersion, null))) {
                            _lastError="local hello control line too long";
                            ctl.CloseQuietly();_state=State.Idle;_nextTry=now+_reconnectMs;
                            _events.Add(new LinkEvent.HandshakeFailed(_lastError));return;
                        }
                        LinesSent++;
                        ctl.Flush();
                        _lastError = null;
                        _ctl = ctl;
                        _state = State.Handshake;
                        _since = now;
                    }
                    else if (now - _since > ConnectTimeoutMs) AbortConnect(now);
                }
                catch (SocketException) { AbortConnect(now); }
                catch (ObjectDisposedException) { AbortConnect(now); }
            }
        }

        private void AbortConnect(long now)
        {
            _lastError = "connection attempt failed";
            if (_connecting != null) { try { _connecting.Close(); } catch (SocketException) { } }
            _connecting = null;
            _state = State.Idle;
            _nextTry = now + _reconnectMs;
        }

        /// <summary>Closes a control connection gracefully, after an optional bye.</summary>
        private void Retire(Ctl ctl, string bye, long now)
        {
            if (bye != null && ctl.WriteFailed == null) // a stream that failed a write is retired without a bye
            {
                if(ctl.Queue(new Control.Bye(bye))) LinesSent++;
                else _lastError="local bye control line too long";
            }
            var c = new Closing(ctl, now);
            if (c.Pump(now))
            {
                // At most MaxClosing (CONTRACT.md 2 and 6.1, revision 8): the oldest is closed at once, without the rest of its drain, so
                // connections that never read cannot cost a socket each for the linger.
                if (_closing.Count >= MaxClosing)
                {
                    _closing[0].Abort();
                    _closing.RemoveAt(0);
                }
                _closing.Add(c);
            }
        }

        /// <summary>
        /// Host: reads candidate <paramref name="c"/> and acts on its first line, if a complete one has arrived (CONTRACT.md 2, revision 8). True if
        /// it still is a candidate. A first line that is an acceptable hello makes it the session, and every other candidate is answered busy; any
        /// other first line is refused as section 6 says, and the other candidates are not affected. Lines that came after the hello in the same
        /// read stay in the connection's buffer and belong to the session (the poll handles them next).
        /// </summary>
        private bool ReadCandidate(Candidate c, long now)
        {
            Ctl ctl = c.Ctl;
            ctl.Fill();
            string line = ctl.NextLine();
            if (line == null)
            {
                if (ctl.Fatal != null) { Refuse(ctl, ctl.Fatal, true, now); return false; } // a protocol error: the peer is told
                if (ctl.End != null) { Refuse(ctl, ctl.End, false, now); return false; }
                return true; // nothing, or part of a line: still a candidate, which a newer connection may displace
            }
            LinesReceived++;
            Control msg;
            try { msg = Control.Parse(line); }
            catch (WireException e) { Refuse(ctl, "protocol error: " + e.Message, true, now); return false; }
            var b = msg as Control.Bye;
            if (b != null) { Refuse(ctl, PeerSaidBye(b.Reason), false, now); return false; }
            var h = msg as Control.Hello;
            if (h == null) { Refuse(ctl, "expected hello as the first line", true, now); return false; }
            uint protocol, session;
            long timeout;
            string reason = CheckHello(h, out protocol, out session, out timeout);
            if (reason == null) reason = StartSession(ctl, h, protocol, session, timeout, now);
            if (reason != null) { Refuse(ctl, reason, true, now); return false; }
            foreach (Candidate other in _candidates) Retire(other.Ctl, "busy", now);
            _candidates.Clear();
            return false;
        }

        /// <summary>Host: closes a candidate whose handshake failed, with a bye when <paramref name="bye"/> is set, and reports it.</summary>
        private void Refuse(Ctl ctl, string reason, bool bye, long now)
        {
            Retire(ctl, bye ? reason : null, now);
            _events.Add(new LinkEvent.HandshakeFailed(reason));
        }

        /// <summary>
        /// Text from the peer meant for people (a bye reason, the game of a hello, a spawn name), as the application gets it: every character below
        /// U+0020 and U+007F replaced by a space, so a peer cannot write a forged log line or a terminal escape through it (CONTRACT.md 8, revision 8).
        /// Identifiers (provider, asset, path, token) are handed on as sent.
        /// </summary>
        internal static string ForPeople(string s)
        {
            if (s == null) return null;
            char[] a = null;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch < ' ' || ch == '\u007f')
                {
                    if (a == null) a = s.ToCharArray();
                    a[i] = ' ';
                }
            }
            return a == null ? s : new string(a);
        }

        /// <summary>The reason of the Lost or HandshakeFailed event that a bye from the peer gives: its own text, cleaned with <see cref="ForPeople"/>.</summary>
        internal static string PeerSaidBye(string reason) { return "peer said bye: " + ForPeople(reason); }

        private void PollControl(long now)
        {
            if (_state != State.Handshake && _state != State.Live) return;
            Ctl ctl = _ctl;
            string err = ctl.Flush();
            if (err != null) { End(err, false); return; } // the backlog rule ends the session at once
            ctl.Fill();
            while (true)
            {
                string line = ctl.NextLine();
                if (line == null)
                {
                    if (ctl.Fatal != null) { End(ctl.Fatal, true); return; } // a protocol error: tell the peer (CONTRACT 8, 6.1)
                    break;
                }
                LinesReceived++;
                string reason;
                bool bye;
                if (OnLine(line, now, out reason, out bye)) { End(reason, bye); return; } // only End makes the link idle
            }
            // A bye was handled above (it ends the session first), so an end of stream or a reset that follows a bye never reaches
            // this point as a failure. Neither does a write that failed since the last poll; without a bye, it ends the session here.
            if (ctl.WriteFailed != null) { End(ctl.WriteFailed, false); return; }
            if (ctl.End != null) End(ctl.End, false);
        }

        /// <summary>Handles one control line; true ends the session (<paramref name="bye"/>: send a bye first).</summary>
        private bool OnLine(string line, long now, out string reason, out bool bye)
        {
            reason = null; bye = false;
            Control msg;
            try { msg = Control.Parse(line); }
            catch (WireException e) { reason = "protocol error: " + e.Message; bye = true; return true; }
            if (_state == State.Live) _lastHeard = now;
            var b = msg as Control.Bye;
            if (b != null) { reason = PeerSaidBye(b.Reason); return true; }
            if (_state == State.Handshake)
            {
                // Guest: the host's hello. (A host reads the first line of a candidate in ReadCandidate.)
                var h = msg as Control.Hello;
                if (h == null) { reason = "expected hello as the first line"; bye = true; return true; }
                uint protocol, session;
                long timeout;
                reason = CheckHello(h, out protocol, out session, out timeout);
                if (reason == null) reason = StartSession(_ctl, h, protocol, session, timeout, now);
                bye = reason != null;
                return bye;
            }
            if (msg is Control.Hello) { reason = "second hello"; bye = true; return true; }
            var sp = msg as Control.Spawn;
            if (sp != null)
            {
                // A second spawn of a live id replaces the first; a new id needs a free place.
                if (!_entities.ContainsKey(sp.Entity) && _entities.Count >= Wire.MaxEntities)
                {
                    SpawnIgnored++;
                    if (!_spawnIgnoredLogged)
                    {
                        _spawnIgnoredLogged = true;
                        Console.Error.WriteLine("RewriteLink: the peer has " + Wire.MaxEntities + " live entities; further spawns are ignored (entity "
                            + sp.Entity + " and later ones)");
                    }
                    return false;
                }
                // A new entity has no pose yet, and neither has one that replaces a live entity: its next pose is used whatever its time
                // (CONTRACT.md 7 and 8, spawn, revision 8).
                _entities[sp.Entity] = 0;
                sp.Name = ForPeople(sp.Name);
                _events.Add(new LinkEvent.Spawn(sp));
                return false;
            }
            var d = msg as Control.Despawn;
            if (d != null)
            {
                if (_entities.Remove(d.Entity)) _events.Add(new LinkEvent.Despawn(d.Entity));
                return false;
            }
            var inp = msg as Control.Input;
            if (inp != null)
            {
                bool requested = _role == Role.Host;
                if (!requested) _focus = inp.Focus;
                _events.Add(new LinkEvent.Focus(inp.Focus, requested));
                return false;
            }
            var fc = msg as Control.FrameChannel;
            if (fc != null)
            {
                _events.Add(new LinkEvent.FrameChannel(fc));
            }
            return false; // an Unknown type is ignored
        }

        /// <summary>
        /// The checks of CONTRACT.md 6 on the peer's hello, the token first (6.2); null when it passes, else the reason the handshake failed. A host
        /// also chooses the version and a new session number. The reason is a fixed text, which quotes nothing from the line (section 8, bye,
        /// revision 8): it names the rule, never the value.
        /// </summary>
        private string CheckHello(Control.Hello h, out uint protocol, out uint session, out long timeout)
        {
            protocol = 0; session = 0; timeout = 0;
            // A host with a token looks at it first, before the role, the versions or any range, and answers with this one word (CONTRACT.md 6.2):
            // a peer that did not show the token learns nothing else about the host.
            if (_role == Role.Host && _tokenBytes != null && !TokenMatches(h.Token)) return "unauthorized";
            if (h.Role != Control.Other(_role)) return "role is not " + Control.RoleName(Control.Other(_role));
            if (h.UdpPort == 0) return "udp_port outside 1 to 65535";
            if (h.HeartbeatMs < Wire.MinHeartbeatMs || h.HeartbeatMs > Wire.MaxHeartbeatMs)
                return "heartbeat_ms outside " + Wire.MinHeartbeatMs + " to " + Wire.MaxHeartbeatMs;
            if (_role == Role.Host)
            {
                int v = Wire.Negotiate(Wire.MinProtocolVersion, Wire.ProtocolVersion, (int)h.MinProtocol, (int)h.Protocol);
                if (v < 0) return "unsupported protocol: the version ranges do not overlap";
                protocol = (uint)v;
                var r = new byte[4];
                using (var rng = RandomNumberGenerator.Create())
                {
                    do { rng.GetBytes(r); session = Wire.Get32(r, 0); } while (session == 0);
                }
            }
            else
            {
                if (h.Protocol < Wire.MinProtocolVersion || h.Protocol > Wire.ProtocolVersion) return "unsupported protocol: the host chose a version outside this side's range";
                if (!h.Session.HasValue || h.Session.Value == 0) return "host hello without a nonzero session";
                protocol = h.Protocol;
                session = h.Session.Value;
            }
            timeout = Math.Max(_cfgTimeoutMs, 4L * h.HeartbeatMs);
            return null;
        }

        /// <summary>
        /// Makes <paramref name="ctl"/> the session's connection: a host queues its reply, then the UDP socket is connected to the peer (CONTRACT.md 2,
        /// revision 8), <see cref="LinkEvent.Connected"/> is reported and the first heartbeat goes out. Null on success; else the reason, and nothing
        /// has changed (the host's reply did not fit a line).
        /// </summary>
        private string StartSession(Ctl ctl, Control.Hello h, uint protocol, uint session, long timeout, long now)
        {
            if (_role == Role.Host)
            {
                if (!ctl.Queue(MakeHello(protocol, session))) { _lastError = "local hello control line too long"; return _lastError; }
                LinesSent++;
                ctl.Flush();
            }
            ResetSession();
            _peer = new PeerInfo
            {
                Game = ForPeople(h.Game), Role = h.Role, Protocol = (int)protocol, Session = session, UdpPort = (int)h.UdpPort,
                HeartbeatMs = h.HeartbeatMs, TimeoutMs = timeout,
            };
            _peerEp = new IPEndPoint(IPAddress.Loopback, (int)h.UdpPort);
            ConnectUdp();
            _ctl = ctl;
            _timeoutMs = timeout;
            _state = State.Live;
            _lastError = null;
            _lastHeard = now;
            _lastBeat = now;
            _events.Add(new LinkEvent.Connected(_peer.Copy()));
            SendHeartbeat();
            return null;
        }

        /// <summary>
        /// Has the system deliver only the peer's datagrams from now on (CONTRACT.md 2, revision 8, a SHOULD). Best effort: a socket that cannot be
        /// connected stays as it was, and the address rule and the per-poll bound still hold. The socket is new or has never been connected: a
        /// session that ended on a connected socket replaced it (<see cref="RenewUdp"/>).
        /// </summary>
        private void ConnectUdp()
        {
            if (_udpConnected) return;
            try { _udp.Connect(_peerEp); _udpConnected = true; }
            catch (SocketException) { }
            catch (InvalidOperationException) { }
        }

        /// <summary>
        /// After a session on a connected socket: a new socket, so that the old one never has to be disconnected (CONTRACT.md 2, revision 8). With
        /// port 0 configured it is on a new automatic port; with a fixed port the old socket is closed first and the new one binds the same port. The
        /// next hello announces the new socket's port. If no socket can be had on the fixed port (another process took it in between), one on an
        /// automatic port is used and <see cref="LastError"/> says so; if none at all, the old socket is kept.
        /// </summary>
        private void RenewUdp()
        {
            if (!_udpConnected) return;
            Socket fresh;
            try { fresh = NewUdp(0); }
            catch (SocketException) { _lastError = "no new UDP socket could be bound for the next session"; return; } // the old one is kept
            CloseQuietly(_udp);
            if (_cfgUdpPort != 0)
            {
                // The automatic one is the spare, in case another process took the port in the moment it was free.
                try
                {
                    Socket fixedPort = NewUdp(_cfgUdpPort);
                    CloseQuietly(fresh);
                    fresh = fixedPort;
                }
                catch (SocketException) { _lastError = "the configured UDP port could not be bound again; the next session uses a port the system chose"; }
            }
            _udp = fresh;
            _udpPort = ((IPEndPoint)fresh.LocalEndPoint).Port;
            _udpConnected = false;
            _collisionBurst = BurstOf(fresh);
        }

        /// <summary>
        /// Revision 9 (CONTRACT.md 9.5): the collision burst of a socket, from the receive buffer the system reports for it. The peer is on this machine
        /// and asked for the same buffer, so what this socket was granted is what the peer's datagrams arrive in. Linux caps the request at
        /// net.core.rmem_max and reports twice what it keeps; a full 8 KiB chunk costs about 16.5 KB of that on loopback.
        /// </summary>
        private static int BurstOf(Socket u)
        {
            try { return Wire.CollisionBurst(u.ReceiveBufferSize); }
            catch (SocketException) { return Wire.CollisionBurst(0); }
            catch (ObjectDisposedException) { return Wire.CollisionBurst(0); }
        }

        private static void CloseQuietly(Socket s)
        {
            if (s == null) return;
            try { s.Close(); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }

        private bool TokenMatches(string shown)
        {
            if (shown == null) return false;
            byte[] got = Control.Utf8.GetBytes(shown); // all of it: a token that starts with ours but is longer must not be cut down to ours
            bool inRange = got.Length >= 1 && got.Length <= Tokens.MaxBytes;
            bool equal = Tokens.Equal(got, _tokenBytes);
            return inRange & equal;
        }

        private void ResetSession()
        {
            _focus = Role.Host;
            _hasLastCamera = false;
            _entities.Clear();
            _sentPoseTimes.Clear();
            _spawnIgnoredLogged = false;
            _cq.Clear();
            _cqNext = 0;
            _hasLastCollision = false;
            _assembly = null;
        }

        /// <summary>Ends the current connection, reporting it as lost (or as a failed handshake).</summary>
        private void End(string reason, bool bye)
        {
            long now = Now();
            bool wasLive = _state == State.Live;
            Ctl ctl = _ctl;
            _ctl = null;
            _state = State.Idle;
            _nextTry = _role == Role.Guest ? now + _reconnectMs : now;
            if (ctl != null) Retire(ctl, bye ? reason : null, now);
            ResetSession();
            if (wasLive) RenewUdp();
            _events.Add(wasLive ? (LinkEvent)new LinkEvent.Lost(reason) : new LinkEvent.HandshakeFailed(reason));
        }

        private void PollUdp(long now)
        {
            // Bounded per poll (CONTRACT.md 2, revision 8): the rest stay in the socket's buffer for the next poll. With no session none of them
            // can be the peer's. With one, the socket is connected to the peer, so other senders' datagrams do not reach it where the system
            // honours that; the bound is the backstop where it does not.
            int budget = _state == State.Live ? MaxDatagramsPerPoll : MaxDatagramsWithoutSession;
            for (int n = 0; n < budget; n++)
            {
                int len;
                try
                {
                    if (!_udp.Poll(0, SelectMode.SelectRead)) break;
                    len = _udp.ReceiveFrom(_rx, 0, _rx.Length, SocketFlags.None, ref _from);
                }
                // An unreachable peer port (ECONNREFUSED, WSAECONNRESET, which a connected socket in particular reports for an earlier send) is
                // a lost datagram, not the end of the session; the watchdog decides (CONTRACT.md 2, revision 8). So is a datagram too big for the
                // buffer. Each costs this poll one datagram of its budget.
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { break; }
                if (_state != State.Live) { Foreign++; continue; }
                var src = _from as IPEndPoint;
                if (src == null || !IsPeerAddress(src, _peerEp)) { Foreign++; continue; }
                Wire.Header h;
                Wire.Decoded d;
                try
                {
                    int kind;
                    h = Wire.DecodeHeader(_rx, len, out kind);
                    // DecodeHeader has refused every version but the one this library speaks, which is the session's.
                    if (h.Session != _peer.Session) { Foreign++; continue; }
                    d = Wire.Decode(_rx, len);
                }
                catch (WireException) { Malformed++; continue; }
                _lastHeard = now;
                DatagramsReceived++;
                OnDatagram(d.Header, d.Body);
            }
        }

        /// <summary>Exactly 127.0.0.1 and the peer's announced UDP port (CONTRACT.md 2): not another loopback address, not ::1.</summary>
        internal static bool IsPeerAddress(IPEndPoint from, IPEndPoint peer)
        {
            return from != null && from.Port == peer.Port && from.AddressFamily == AddressFamily.InterNetwork
                && from.Address.Equals(IPAddress.Loopback);
        }

        private void OnDatagram(Wire.Header header, Wire.Datagram body)
        {
            var cam = body as Wire.CameraMsg;
            if (cam != null)
            {
                if (_hasLastCamera && !Wire.SeqNewer(header.Seq, _lastCamera)) { Stale++; return; }
                _hasLastCamera = true;
                _lastCamera = header.Seq;
                _events.Add(new LinkEvent.Camera(header, cam.Camera));
                return;
            }
            var pm = body as Wire.PoseMsg;
            if (pm != null)
            {
                var fresh = new List<Wire.Pose>(pm.Poses.Count);
                // In record order (CONTRACT.md 9.4): a pose older than the last one used is dropped, unless it has the TELEPORT flag, which starts
                // the entity's order again at its own time (section 7, revision 8). An equal time is not older.
                foreach (Wire.Pose pose in pm.Poses)
                {
                    ulong last;
                    if (!_entities.TryGetValue(pose.Entity, out last)) { UnknownEntity++; continue; } // never spawned (or despawned): no state is kept
                    if (pose.TimeUs >= last || (pose.Flags & Wire.PoseTeleport) != 0) { _entities[pose.Entity] = pose.TimeUs; fresh.Add(pose); }
                    else Stale++;
                }
                if (fresh.Count > 0) _events.Add(new LinkEvent.Poses(header, fresh));
                return;
            }
            var cm = body as Wire.CollisionMsg;
            if (cm != null) { OnCollision(cm.Chunk); return; }
            var fm = body as Wire.FrameMsg;
            if (fm != null)
            {
                _events.Add(new LinkEvent.Frame(header, fm.Frame));
            }
            // A Heartbeat or an Unknown kind only counts as the peer being alive (done by the caller).
        }

        private void OnCollision(Wire.CollisionChunk c)
        {
            if (_hasLastCollision && !Wire.SeqNewer(c.Query, _lastCollision)) { Stale++; return; }
            if (_assembly != null && _assembly.Query == c.Query)
            {
                if (_assembly.Count != c.ChunkCount) { Malformed++; return; }
            }
            else if (_assembly != null && Wire.SeqNewer(_assembly.Query, c.Query)) { Stale++; return; }
            else
            {
                // a newer query starts: the incomplete older one is discarded
                _assembly = new Assembly
                {
                    Query = c.Query, Count = c.ChunkCount, Center = c.Center, Radius = c.Radius,
                    Chunks = new float[c.ChunkCount][], ChunkTriangles = new int[c.ChunkCount],
                };
            }
            Assembly a = _assembly;
            if (a.Chunks[c.ChunkIndex] == null)
            {
                if (a.Triangles + c.TriangleCount > _maxCollisionTriangles)
                {
                    Malformed++; // more than this receiver accepts: the snapshot is dropped, and so are the rest of its chunks
                    _assembly = null;
                    _hasLastCollision = true;
                    _lastCollision = c.Query;
                    return;
                }
                a.Chunks[c.ChunkIndex] = c.Triangles;
                a.ChunkTriangles[c.ChunkIndex] = c.TriangleCount;
                a.Triangles += c.TriangleCount;
                a.Received++;
            }
            if (a.Received == a.Count)
            {
                _assembly = null;
                _hasLastCollision = true;
                _lastCollision = a.Query;
                var all = new float[9 * a.Triangles];
                int at = 0;
                for (int i = 0; i < a.Count; i++)
                {
                    Buffer.BlockCopy(a.Chunks[i], 0, all, at * 4, 9 * a.ChunkTriangles[i] * 4);
                    at += 9 * a.ChunkTriangles[i];
                }
                _events.Add(new LinkEvent.Collision(a.Query, a.Center, a.Radius, all, (int)a.Triangles));
            }
        }

        private void PollTimers(long now)
        {
            // Host: a candidate that nothing displaced has the host's own timeout for its first line (CONTRACT.md 2 and 6, revision 8).
            for (int i = 0; i < _candidates.Count;)
            {
                Candidate c = _candidates[i];
                if (now - c.Since <= _cfgTimeoutMs) { i++; continue; }
                _candidates.RemoveAt(i);
                Refuse(c.Ctl, "no hello before the timeout", true, now);
            }
            if (_state == State.Handshake && now - _since > _cfgTimeoutMs)
            {
                End("no hello before the timeout", true);
            }
            else if (_state == State.Live)
            {
                long silent = now - _lastHeard;
                if (silent > _timeoutMs) { End("watchdog: nothing heard for " + silent + " ms", true); return; }
                if (now - _lastBeat >= _heartbeatMs)
                {
                    _lastBeat = now;
                    SendHeartbeat();
                }
            }
        }

        // ---------------------------------------------------------------- sending

        /// <summary>Sends one datagram to the peer and returns its seq.</summary>
        private uint Send(Wire.Datagram body)
        {
            if (!CanSend) throw new NotConnectedException();
            var h = new Wire.Header(_peer.Protocol, 0, _peer.Session, _seq, Wire.NowUs());
            int len = Wire.EncodeInto(_tx, h, body);
            uint seq = _seq++;
            try
            {
                // A connected socket sends without a destination: macOS and the BSDs refuse one there (EISCONN).
                if (_udpConnected) _udp.Send(_tx, 0, len, SocketFlags.None);
                else _udp.SendTo(_tx, 0, len, SocketFlags.None, _peerEp);
                DatagramsSent++;
            }
            // Refused (an unreachable peer port, which a connected socket reports on a later send: a lost datagram, CONTRACT.md 2, revision 8) or
            // would block: the next tick replaces it.
            catch (SocketException) { SendDropped++; }
            catch (ObjectDisposedException) { SendDropped++; }
            return seq;
        }

        private void SendHeartbeat()
        {
            if (!CanSend) return; // a control write failed: this poll ends the session
            Send(Heartbeat); // a heartbeat has no field to refuse: EncodeInto cannot throw for it
        }

        private static readonly Wire.HeartbeatMsg Heartbeat = new Wire.HeartbeatMsg();

        /// <summary>Sends the camera; returns the datagram's seq (a guest quotes it in <see cref="Wire.FrameReady.CameraSeq"/>).</summary>
        public uint SendCamera(Wire.Camera camera)
        {
            lock (_gate) { return Send(new Wire.CameraMsg(camera)); }
        }

        /// <summary>
        /// Sends poses, at most <see cref="Wire.MaxPoses"/> per datagram. The entity must be spawned first.
        ///
        /// An entity's pose times never go back (CONTRACT.md 5, revision 8): a pose whose <see cref="Wire.Pose.TimeUs"/> is lower than the last one
        /// sent for its entity is sent with that time plus one microsecond instead, and counted in <see cref="PoseTimeRaised"/>; a wall clock that
        /// steps back is carried that way until it has caught up. A pose with <see cref="Wire.PoseTeleport"/>, and the first pose after
        /// <see cref="Spawn(Control.Spawn)"/> of the entity, may carry any time, and start the entity's order again; the receiver does the same.
        /// The caller's poses are not changed: a raised one is sent from a copy.
        /// </summary>
        public void SendPoses(IList<Wire.Pose> poses)
        {
            lock (_gate)
            {
                if (!CanSend) throw new NotConnectedException();
                for (int i = 0; i < poses.Count; i += Wire.MaxPoses)
                {
                    int n = Math.Min(Wire.MaxPoses, poses.Count - i);
                    var part = new Wire.Pose[n];
                    for (int k = 0; k < n; k++) part[k] = Ordered(poses[i + k]);
                    Send(new Wire.PoseMsg(part));
                }
            }
        }

        /// <summary>The pose as it is sent: with its time raised to the last one sent for its entity plus one microsecond if it would go back
        /// (the largest u64 stays itself), and that time remembered.</summary>
        private Wire.Pose Ordered(Wire.Pose p)
        {
            if (p == null) throw new ArgumentNullException("poses", "a pose is null");
            ulong last;
            if ((p.Flags & Wire.PoseTeleport) == 0 && _sentPoseTimes.TryGetValue(p.Entity, out last) && p.TimeUs < last)
            {
                p = new Wire.Pose
                {
                    Entity = p.Entity, Flags = p.Flags, TimeUs = last == ulong.MaxValue ? last : last + 1, Translation = p.Translation,
                    Rotation = p.Rotation, Scale = p.Scale, Velocity = p.Velocity, AngularVelocity = p.AngularVelocity,
                };
                PoseTimeRaised++;
            }
            _sentPoseTimes[p.Entity] = p.TimeUs;
            return p;
        }

        /// <summary>Queues a collision snapshot (<paramref name="triangles"/> holds 9 floats per triangle) and returns its query number.</summary>
        public uint SendCollision(float[] center, float radius, float[] triangles)
        {
            return SendCollision(center, radius, triangles, triangles.Length / 9);
        }

        /// <summary>
        /// Queues a collision snapshot in as many chunks as it needs and returns its query number. The chunks go out
        /// <see cref="CollisionBurst"/> per <see cref="Poll()"/>, so a big snapshot never overflows the receiver's socket buffer; a snapshot
        /// queued while an older one still has chunks waiting replaces them (the receiver would discard the old query anyway). The triangles are copied.
        /// A snapshot of more than <see cref="Wire.MaxCollisionChunks"/> chunks (more than 925696 triangles) is refused with an <see cref="ArgumentException"/>, before
        /// anything is copied; the caller keeps the triangles nearest to <paramref name="center"/> and sends those.
        /// </summary>
        public uint SendCollision(float[] center, float radius, float[] triangles, int triangleCount)
        {
            lock (_gate)
            {
                if (!CanSend) throw new NotConnectedException();
                if (center == null || center.Length != 3) throw new ArgumentException("center needs 3 floats");
                if (Wire.ChunkCount(triangleCount) > Wire.MaxCollisionChunks)
                    throw new ArgumentException("too many triangles: a snapshot has at most " + Wire.MaxCollisionChunks + " chunks (" + Wire.MaxCollisionChunks * Wire.MaxTriangles + " triangles)");
                if (triangleCount < 0 || triangles.Length < 9 * (long)triangleCount) throw new ArgumentException("triangles holds fewer than triangleCount triangles");
                uint query = _nextQuery;
                List<Wire.CollisionChunk> chunks = Wire.Chunks(query, (float[])center.Clone(), radius, triangles, triangleCount);
                _cq = chunks;
                _cqNext = 0;
                _nextQuery++;
                return query;
            }
        }

        /// <summary>Sends up to <see cref="CollisionBurst"/> queued collision chunks (32, fewer if the OS granted a small receive buffer).</summary>
        private void PumpCollision()
        {
            // Chunks are queued only while the session is live, and ending a session clears them, so Send never finds it over here.
            for (int i = 0; i < _collisionBurst && _cqNext < _cq.Count; i++) Send(new Wire.CollisionMsg(_cq[_cqNext++]));
            if (_cqNext >= _cq.Count) { _cq.Clear(); _cqNext = 0; }
        }

        public void SendFrame(Wire.FrameReady frame)
        {
            lock (_gate) { Send(new Wire.FrameMsg(frame)); }
        }

        /// <summary>Announces one of this side's entities. A spawn of a live entity replaces it, and the entity's next pose may carry any time
        /// (CONTRACT.md 5 and 8, revision 8).</summary>
        public void Spawn(Control.Spawn spawn)
        {
            lock (_gate)
            {
                SendControl(spawn);
                _sentPoseTimes.Remove(spawn.Entity);
            }
        }

        public void Spawn(uint entity, string provider, string asset, string name)
        {
            Spawn(new Control.Spawn(entity, provider, asset, name));
        }

        public void Despawn(uint entity)
        {
            lock (_gate)
            {
                SendControl(new Control.Despawn(entity));
                _sentPoseTimes.Remove(entity);
            }
        }

        /// <summary>Host: gives the focus to <paramref name="focus"/>. Guest: asks the host for it.</summary>
        public void SetFocus(Role focus)
        {
            lock (_gate)
            {
                SendControl(new Control.Input(focus, null));
                if (_role == Role.Host) _focus = focus;
            }
        }

        /// <summary>Tells the peer about a pixel file (the <c>frame_channel</c> line of CONTRACT.md section 8).</summary>
        public void AnnounceFrames(Control.FrameChannel channel)
        {
            lock (_gate) { SendControl(channel); }
        }

        /// <summary>Tells the peer about the file a <see cref="PixelFile.Writer"/> fills.</summary>
        public void AnnounceFrames(PixelFile.Writer writer)
        {
            AnnounceFrames(new Control.FrameChannel(writer.Path, (uint)writer.Width, (uint)writer.Height, (uint)writer.Slots));
        }

        private void SendControl(Control c)
        {
            if (!CanSend) throw new NotConnectedException();
            if (!_ctl.Queue(c)) throw new WireException("control line too long");
            LinesSent++;
            string err = _ctl.Flush();
            if (err != null)
            {
                End(err, false); // the backlog rule ends the session at once
                throw new NotConnectedException();
            }
            if (_ctl.WriteFailed != null) throw new NotConnectedException(); // the next Poll ends the session

        }

        /// <summary>
        /// Ends the session with a bye (the caller knows; no <see cref="LinkEvent.Lost"/> is reported for it). A guest reconnects after
        /// <see cref="LinkConfig.ReconnectMs"/>. A host with no session closes the connections it holds that have not sent their hello yet, with the
        /// same bye.
        /// </summary>
        public void Disconnect(string reason)
        {
            lock (_gate)
            {
                long now = Now();
                foreach (Candidate c in _candidates) Retire(c.Ctl, reason ?? "", now);
                _candidates.Clear();
                if (_state == State.Handshake || _state == State.Live)
                {
                    End(reason ?? "", true);
                    _events.RemoveAt(_events.Count - 1);
                }
            }
        }

        /// <summary>Says bye and closes gracefully; may block for up to the 200 ms linger.</summary>
        public void Close() { Dispose(); }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed) return;
                // Only the file this host wrote: another host may have written the path since (CONTRACT.md 6.2: the host removes its file).
                if (_endpointWritten) { Endpoint.DeleteIfOwn(_endpointPath, _controlPort, _tokenBytes); _endpointWritten = false; }
                long now = Now();
                if (_state == State.Connecting && _connecting != null) { try { _connecting.Close(); } catch (SocketException) { } }
                foreach (Candidate c in _candidates) Retire(c.Ctl, "closing", now);
                _candidates.Clear();
                if ((_state == State.Handshake || _state == State.Live) && _ctl != null) Retire(_ctl, "closing", now);
                _ctl = null;
                _state = State.Idle;
                long stop = now + Wire.LingerMs + 50;
                while (_closing.Count > 0 && Now() < stop)
                {
                    Thread.Sleep(2);
                    long t = Now();
                    for (int i = _closing.Count - 1; i >= 0; i--) if (!_closing[i].Pump(t)) _closing.RemoveAt(i);
                }
                foreach (Closing c in _closing) { try { c.Sock.Close(); } catch (SocketException) { } }
                _closing.Clear();
                try { _udp.Close(); if (_listener != null) _listener.Close(); } catch (SocketException) { }
                _closed = true;
            }
        }
    }
}
