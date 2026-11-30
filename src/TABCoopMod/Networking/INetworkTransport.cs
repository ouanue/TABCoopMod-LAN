using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using DXVision;
using Steamworks;
using TABCoopMod.Commands;
using TABCoopMod.Core;

namespace TABCoopMod.Networking
{
    public enum SendChannel : byte
    {
        ReliableOrdered = 0,     // Bulk reliable (snapshots, PosDriftSync, checksums)
        UnreliableSequenced = 1, // Unreliable low-latency (ally cursor/camera, RTT probe)
        ReliableCommand = 2      // High-priority reliable commands (inputs, turns, lobby, session control)
    }

    public enum PacketType : byte
    {
        HandshakeRequest = 0x01,
        HandshakeAccept = 0x02,
        LobbyProbe = 0x06,
        LobbyProbeAck = 0x07,
        LobbyRosterSync = 0x08,
        ClientReadyState = 0x09,
        LobbyHostNotice = 0x0A,
        LobbySeatSwapRequest = 0x0E,
        PeerDisconnectNotice = 0x0F,
        DirectEndpointExchange = 0x0B,
        DirectCutoverSync = 0x0C,
        DirectFallbackBatch = 0x0D,
        SnapshotBegin = 0x10,
        SnapshotChunk = 0x11,
        SnapshotLoadedAck = 0x12,
        SessionStart = 0x13,
        JoinRejected = 0x14,
        SnapshotChunkRequest = 0x15,
        BandwidthProbeChunk = 0x16,
        BandwidthProbeAck = 0x17,
        ClientInputReport = 0x20,
        TurnInputBroadcast = 0x21,
        HostPauseKeepalive = 0x22,
        LevelEnded = 0x23,
        SymmetricTurnInput = 0x24,
        StateChecksumReport = 0x30,
        DesyncDetectedAlert = 0x31,
        PosDriftSyncChunk = 0x32,
        PosDriftStatsReport = 0x33,
        StateChecksumDetailRequest = 0x34,
        StateChecksumDetailResponse = 0x35,
        ManualResyncRequest = 0x36,
        ZombieMidpointSync = 0x37,
        AllyCursorAndCamera = 0x40,
        TacticalPing = 0x41,
        RttPing = 0x42,
        RttPong = 0x43
    }

    public struct PeerConnectionDiag
    {
        public byte PlayerId;
        public bool IsDirectUdp;
        public string PathSummary;
        public double DirectRttMs;
        public string BulkPathSummary;
        public uint BulkKbps;
    }

    public interface ITransportDiagnostics
    {
        bool IsDirectConnected { get; }
        string ActivePathSummary { get; }
        double ActiveDirectRttMs { get; }
        string GetDebugStatsLine();
        bool TryGetPeerDiagnostics(byte peerPlayerId, out PeerConnectionDiag diag);
        bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes);
    }

    public sealed class PeerInfo
    {
        public byte PlayerId { get; set; }
        /// <summary>1-based in-game faction/seat slot (1=Blue, 2=Green, 3=Orange). Defaults to PlayerId when 0.</summary>
        public byte FactionSlot { get; set; }
        public byte EffectiveFactionSlot => (byte)(FactionSlot >= 1 && FactionSlot <= 3 ? FactionSlot : PlayerId);
        public string PlayerName { get; set; } = string.Empty;
        public ulong SteamId64 { get; set; }
        public bool IsReady { get; set; }
        // True when a LAN client joined via loopback/private address. Host uses this to
        // skip WAN-sized adaptive input delay for genuinely local sessions.
        public bool IsLocalOrPrivateLan { get; set; }
    }

    public sealed class LocalProbeResult
    {
        public bool IsOnline { get; set; }
        public int PlayerCount { get; set; }
        public int MaxPlayers { get; set; }
        public byte RoomPhase { get; set; }
        public string HostName { get; set; } = string.Empty;
    }

    public interface INetworkTransport : IDisposable
    {
        bool IsActive { get; }
        bool IsHost { get; }
        byte LocalPlayerId { get; }
        IReadOnlyList<PeerInfo> ConnectedPeers { get; }

        event Action<byte, PacketType, BinaryReader> OnPacketReceived;
        event Action<PeerInfo> OnPeerConnected;
        event Action<byte> OnPeerDisconnected;
        event Action<string, string, string> OnVersionMismatch;

        void StartHost(int maxPlayers = 3);
        void ConnectToHost(string targetAddressOrSteamId);
        void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload);
        void Broadcast(SendChannel channel, PacketType type, Action<BinaryWriter> writePayload);
        void PollEvents();
        void SyncPeers(IEnumerable<PeerInfo> peers);
        void DisconnectPeer(byte playerId);
    }

    /// <summary>
    /// Local TCP Loopback Transport (127.0.0.1:27099) for AI Agent automated dual-instance testing
    /// and local multi-window debugging without Steam Lobby overhead.
    /// </summary>
    public sealed class LocalTcpLoopbackTransport : INetworkTransport, ITransportDiagnostics
    {
        public const int DefaultPort = 27099;

        /// <summary>
        /// How long a client waits for the TCP connect handshake before reporting a clear error.
        /// Upstream's LAN-tuned budget (an IPv6 / CGNAT path needs more than the old 5 s);
        /// overridable per session with <c>TABCOOP_LAN_CONNECT_TIMEOUT_MS</c> (milliseconds).
        /// </summary>
        public const int ConnectTimeoutMs = 8000;

        private sealed class TcpPeerSendWorker : IDisposable
        {
            private const int BulkWriteSliceBytes = 16 * 1024;
            private const int MaxUnreliableBacklogWhenBulkActive = 8;

            public readonly byte PeerId;
            public readonly TcpClient Client;
            public readonly NetworkStream Stream;

            private readonly object _sync = new object();
            private readonly Queue<byte[]> _cmdQueue = new Queue<byte[]>(16);
            private readonly Queue<byte[]> _unrelQueue = new Queue<byte[]>(16);
            private readonly Queue<byte[]> _bulkQueue = new Queue<byte[]>(64);
            private readonly Thread _thread;
            private readonly int _testBulkLimitBps;
            private long _pendingBulkBytes;
            private volatile bool _disposed;
            private volatile bool _faulted;

            public long PendingBulkBytes => Math.Max(0L, Interlocked.Read(ref _pendingBulkBytes));
            public bool IsFaulted => _faulted;

            public TcpPeerSendWorker(byte peerId, TcpClient client, NetworkStream stream, bool isLanMode)
            {
                PeerId = peerId;
                Client = client;
                Stream = stream;
                if (int.TryParse(Environment.GetEnvironmentVariable("TABCOOP_TEST_TCP_BULK_KBPS"), out int limitKbps) && limitKbps > 0)
                    _testBulkLimitBps = limitKbps * 1024;
                try
                {
                    Client.NoDelay = true;
                    // Cap OS send buffer on LAN/tunnel sockets so multi-megabyte snapshot streams do not
                    // hide inside kernel buffers and starve ReliableCommand interleaving or progress UI.
                    Client.SendBufferSize = (isLanMode || _testBulkLimitBps > 0) ? 65536 : 262144;
                }
                catch { }

                _thread = new Thread(SendLoop)
                {
                    IsBackground = true,
                    Name = $"TABCoop.TcpSend.P{peerId}"
                };
                _thread.Start();
            }

            public void Enqueue(SendChannel channel, byte[] frame)
            {
                if (_disposed || _faulted || frame == null || frame.Length == 0) return;

                lock (_sync)
                {
                    if (_disposed || _faulted) return;
                    switch (channel)
                    {
                        case SendChannel.ReliableCommand:
                            _cmdQueue.Enqueue(frame);
                            break;
                        case SendChannel.UnreliableSequenced:
                            if (_bulkQueue.Count > 0 && _unrelQueue.Count >= MaxUnreliableBacklogWhenBulkActive)
                                _unrelQueue.Dequeue();
                            _unrelQueue.Enqueue(frame);
                            break;
                        default:
                            _bulkQueue.Enqueue(frame);
                            Interlocked.Add(ref _pendingBulkBytes, frame.Length);
                            break;
                    }
                    Monitor.Pulse(_sync);
                }
            }

            public void FlushCommandsBrief(int maxWaitMs = 50)
            {
                if (_disposed || _faulted) return;
                long deadline = Environment.TickCount + maxWaitMs;
                lock (_sync)
                {
                    while (!_disposed && !_faulted && _cmdQueue.Count > 0)
                    {
                        int remain = (int)(deadline - Environment.TickCount);
                        if (remain <= 0) break;
                        Monitor.Wait(_sync, Math.Min(remain, 15));
                    }
                }
            }

            private void SendLoop()
            {
                try
                {
                    while (!_disposed && !_faulted)
                    {
                        byte[] frame;
                        bool isBulk = false;
                        bool queuesEmptyAfter;

                        lock (_sync)
                        {
                            while (!_disposed && !_faulted
                                && _cmdQueue.Count == 0 && _unrelQueue.Count == 0 && _bulkQueue.Count == 0)
                            {
                                Monitor.Wait(_sync, 500);
                            }
                            if (_disposed || _faulted) break;

                            if (_cmdQueue.Count > 0)
                            {
                                frame = _cmdQueue.Dequeue();
                                if (_cmdQueue.Count == 0)
                                    Monitor.PulseAll(_sync);
                            }
                            else if (_unrelQueue.Count > 0)
                            {
                                frame = _unrelQueue.Dequeue();
                            }
                            else
                            {
                                frame = _bulkQueue.Dequeue();
                                isBulk = true;
                            }

                            queuesEmptyAfter = _cmdQueue.Count == 0 && _unrelQueue.Count == 0 && _bulkQueue.Count == 0;
                        }

                        if (isBulk)
                        {
                            int sliceCap = _testBulkLimitBps > 0 ? Math.Min(BulkWriteSliceBytes, 2048) : BulkWriteSliceBytes;
                            int offset = 0;
                            try
                            {
                                while (offset < frame.Length && !_disposed)
                                {
                                    long t0 = _testBulkLimitBps > 0 ? Stopwatch.GetTimestamp() : 0;
                                    int slice = Math.Min(sliceCap, frame.Length - offset);
                                    Stream.Write(frame, offset, slice);
                                    offset += slice;
                                    Interlocked.Add(ref _pendingBulkBytes, -slice);

                                    if (_testBulkLimitBps > 0 && !_disposed)
                                    {
                                        double targetMs = slice * 1000.0 / _testBulkLimitBps;
                                        double elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                                        int sleepMs = (int)Math.Round(targetMs - elapsedMs);
                                        if (sleepMs > 0)
                                            Thread.Sleep(sleepMs);
                                    }
                                }
                            }
                            finally
                            {
                                if (offset < frame.Length)
                                    Interlocked.Add(ref _pendingBulkBytes, -(frame.Length - offset));
                            }
                        }
                        else
                        {
                            Stream.Write(frame, 0, frame.Length);
                        }

                        if (queuesEmptyAfter && !_disposed)
                            Stream.Flush();
                    }
                }
                catch
                {
                    if (!_disposed)
                        _faulted = true;
                }
                finally
                {
                    if (_disposed || _faulted)
                        Interlocked.Exchange(ref _pendingBulkBytes, 0);
                    lock (_sync)
                    {
                        Monitor.PulseAll(_sync);
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                lock (_sync)
                {
                    _cmdQueue.Clear();
                    _unrelQueue.Clear();
                    _bulkQueue.Clear();
                    Interlocked.Exchange(ref _pendingBulkBytes, 0);
                    Monitor.PulseAll(_sync);
                }
                try { Stream?.Close(); } catch { }
                try { Client?.Close(); } catch { }
            }
        }

        private sealed class TcpPeerBwState
        {
            public long ConnectedTs;
            public double BaseRttMs = -1.0;
            public uint MeasuredBulkKbps;
            public long LastProbeSentTs;
            public ushort NextProbeId = 1;
            public bool WarmupDone;
            public ushort RxProbeId;
            public long RxFirstTs;
            public long RxLastTs;
            public int RxTotalBytes;
        }

        private const int TcpBwProbeChunks = 12;
        private const int TcpBwProbePadBytes = 2716; // ~32 KB burst
        private const int MaxTcpFallbackBatchPayloadBytes = 48 * 1024;
        private static readonly byte[] SharedTcpProbePad = new byte[TcpBwProbePadBytes];

        private TcpListener _listener;
        private bool _dualStack;
        private readonly List<(TcpClient Client, NetworkStream Stream, long AcceptedAtTicks)> _pendingAccepts = new List<(TcpClient, NetworkStream, long)>();
        private readonly List<TcpPeerSendWorker> _clients = new List<TcpPeerSendWorker>();
        private TcpClient _clientToHost;
        private NetworkStream _streamToHost;
        private TcpPeerSendWorker _hostSendWorker;
        private DirectFastPathManager _direct;
        private readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();
        private readonly Dictionary<byte, TcpPeerBwState> _tcpPeerBw = new Dictionary<byte, TcpPeerBwState>();
        private readonly Dictionary<byte, bool> _pinnedSnapshotUseSidecar = new Dictionary<byte, bool>();
        private long _nextDirectRetryTs;
        private readonly List<PeerInfo> _peers = new List<PeerInfo>();
        private int _maxPlayers = 3;

        private bool ShouldEnableDirectSidecar =>
            IsLanMode || string.Equals(Environment.GetEnvironmentVariable("TABCOOP_ENABLE_LOOPBACK_MP_PROBE"), "1", StringComparison.Ordinal);

        /// <summary>
        /// When true, this transport is used as a plain LAN TCP transport (bind 0.0.0.0 / join IP:port)
        /// instead of same-machine loopback testing. The wire protocol is identical.
        /// </summary>
        public bool IsLanMode { get; set; }
        public string BindAddress { get; set; } = "127.0.0.1";
        public int ListenPort { get; set; } = DefaultPort;
        public string JoinAddress { get; set; } = "127.0.0.1";
        public int JoinPort { get; set; } = DefaultPort;
        public string ConnectedRemoteAddress { get; private set; } = string.Empty;

        /// <summary>
        /// Client-side hint: target is loopback/private LAN, so the host should not
        /// apply WAN-sized input delay. Hosts read this from the handshake request.
        /// </summary>
        public bool IsLoopbackOrPrivateLanTarget => !IsLanMode || IsLoopbackOrPrivateAddress(JoinAddress);

        /// <summary>
        /// Optional callback returning current Host lobby phase byte for non-intrusive LobbyProbeAck replies.
        /// </summary>
        public static Func<byte> HostRoomPhaseProvider { get; set; }

        /// <summary>Loopback-only transport (legacy local dual-instance mode).</summary>
        public LocalTcpLoopbackTransport()
            : this(IPAddress.Loopback, DefaultPort)
        {
        }

        /// <summary>
        /// Explicit bind address/port transport. Pass <see cref="IPAddress.Any"/> (or
        /// <see cref="IPAddress.IPv6Any"/>) to accept connections from other machines on the LAN
        /// (native LAN co-op mode).
        /// State is normalised into the upstream <see cref="BindAddress"/> / <see cref="ListenPort"/>
        /// property group so a transport has exactly one source of truth for its endpoint.
        /// </summary>
        public LocalTcpLoopbackTransport(IPAddress bindAddress, int port)
        {
            IPAddress bind = bindAddress ?? IPAddress.Loopback;
            BindAddress = bind.ToString();
            ListenPort = port > 0 && port <= 65535 ? port : DefaultPort;
            // Fork behaviour preserved: binding a non-loopback endpoint *is* LAN mode, and the
            // unified IsLanMode flag now drives the LAN paths (send-worker socket buffer sizing,
            // dual-stack listener, direct sidecar, firewall open).
            IsLanMode = !IPAddress.IsLoopback(bind);
            JoinAddress = BindAddress;
            JoinPort = ListenPort;
        }

        /// <summary>
        /// Alias kept for the LAN UI call sites (<c>CoopSessionManager</c>). Semantically identical
        /// to <see cref="IsLanMode"/> since the constructor derives it from the bind address.
        /// </summary>
        public bool IsLanBound => IsLanMode;

        /// <summary>The port this transport binds/listens or connects to.</summary>
        public int Port => ListenPort;

        /// <summary>
        /// One locally assigned IPv4 address together with the adapter that owns it, so the UI can
        /// tell a real Wi-Fi/Ethernet address apart from a virtual-adapter (Radmin / ZeroTier /
        /// VMware / Hyper-V) or APIPA (169.254.x.x) address.
        /// </summary>
        public sealed class LocalAddressInfo
        {
            public string Address;
            public string AdapterName;
            /// <summary>0 = physical LAN/Wi-Fi, 1 = virtual adapter, 2 = APIPA / link-local.</summary>
            public int Rank;
            public bool IsPhysical { get { return Rank == 0; } }

            /// <summary>Short label used in the lobby, e.g. "192.168.1.100 (WLAN)".</summary>
            public string Display
            {
                get
                {
                    string tag = Rank == 0 ? AdapterName
                               : Rank == 2 ? "无效地址" + (string.IsNullOrEmpty(AdapterName) ? "" : "/" + AdapterName)
                               : "虚拟网卡" + (string.IsNullOrEmpty(AdapterName) ? "" : "/" + AdapterName);
                    return string.IsNullOrEmpty(tag) ? Address : Address + " (" + tag + ")";
                }
            }
        }

        // Adapter-name / description fragments that identify virtual or non-LAN adapters.
        private static readonly string[] VirtualAdapterMarkers =
        {
            "radmin", "zerotier", "tailscale", "hamachi", "wg", "wireguard", "openvpn", "tap-",
            "tap ", "tun", "vmware", "virtualbox", "vbox", "hyper-v", "vethernet", "loopback",
            "npcap", "wintun", "softether", "pgyvpn", "pugongying", "蒲公英", "parallels"
        };

        private static bool IsApipa(string ip)
        {
            return ip != null && ip.StartsWith("169.254.", StringComparison.Ordinal);
        }

        private static bool LooksVirtual(string name, string description)
        {
            string hay = ((name ?? string.Empty) + " " + (description ?? string.Empty)).ToLowerInvariant();
            foreach (var marker in VirtualAdapterMarkers)
            {
                if (hay.Contains(marker)) return true;
            }
            return false;
        }

        /// <summary>
        /// Enumerates usable IPv4 addresses of this machine, ordered so that the address a teammate
        /// should actually type comes first: physical Wi-Fi/Ethernet, then virtual adapters
        /// (Radmin / ZeroTier / VPN), then APIPA 169.254.x.x addresses. Loopback is excluded.
        /// </summary>
        public static List<LocalAddressInfo> GetLocalAddressInfos()
        {
            var list = new List<LocalAddressInfo>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni == null) continue;
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties props;
                    try { props = ni.GetIPProperties(); }
                    catch { continue; }
                    if (props == null) continue;

                    string adapterName = ni.Name ?? string.Empty;
                    string description = string.Empty;
                    try { description = ni.Description ?? string.Empty; } catch { }
                    bool virtualAdapter = LooksVirtual(adapterName, description)
                                          || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel;

                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua == null || ua.Address == null) continue;
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string s = ua.Address.ToString();
                        if (string.IsNullOrEmpty(s) || s.StartsWith("127.", StringComparison.Ordinal)) continue;

                        int rank = IsApipa(s) ? 2 : (virtualAdapter ? 1 : 0);
                        bool dup = false;
                        foreach (var existing in list)
                        {
                            if (existing.Address == s) { dup = true; break; }
                        }
                        if (dup) continue;

                        list.Add(new LocalAddressInfo
                        {
                            Address = s,
                            AdapterName = adapterName,
                            Rank = rank
                        });
                    }
                }
            }
            catch
            {
            }

            // Stable sort by rank (physical first); within the same rank keep enumeration order.
            var ordered = new List<LocalAddressInfo>(list.Count);
            for (int rank = 0; rank <= 2; rank++)
            {
                foreach (var info in list)
                {
                    if (info.Rank == rank) ordered.Add(info);
                }
            }
            return ordered;
        }

        /// <summary>
        /// One globally routable IPv6 address of this machine.
        /// Behind carrier-grade NAT (IPv4 100.64/10 plus an upstream ISP NAT) IPv6 is often the
        /// only address family on which a peer can reach this host at all, so the lobby surfaces
        /// these next to the IPv4 candidates.
        /// </summary>
        public sealed class LocalV6AddressInfo
        {
            public string Address;
            public string AdapterName;
            public int PrefixLength;

            public string Display
            {
                get
                {
                    return string.IsNullOrEmpty(AdapterName) ? Address : Address + " (" + AdapterName + ")";
                }
            }
        }

        private static bool IsGlobalIPv6(IPAddress addr)
        {
            if (addr == null || addr.AddressFamily != AddressFamily.InterNetworkV6) return false;
            if (addr.IsIPv6LinkLocal) return false;   // fe80::/10 needs a scope id, useless to a peer
            if (addr.IsIPv6SiteLocal) return false;   // fec0::/10 (deprecated)
            if (IPAddress.IPv6Loopback.Equals(addr)) return false;
            if (IPAddress.IPv6Any.Equals(addr)) return false;
            if (addr.IsIPv4MappedToIPv6) return false;

            byte[] b = addr.GetAddressBytes();
            // fc00::/7 unique-local addresses only work inside one organisation, never across the
            // Internet, so they are not useful for joining a friend's room.
            if ((b[0] & 0xFE) == 0xFC) return false;
            return true;
        }

        /// <summary>
        /// Enumerates globally routable IPv6 addresses (2000::/3 and anything else not link-local,
        /// loopback or unique-local), physical adapters first.
        /// </summary>
        public static List<LocalV6AddressInfo> GetGlobalIPv6AddressInfos()
        {
            var list = new List<LocalV6AddressInfo>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni == null) continue;
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    IPInterfaceProperties props;
                    try { props = ni.GetIPProperties(); }
                    catch { continue; }
                    if (props == null) continue;

                    string adapterName = ni.Name ?? string.Empty;
                    string description = string.Empty;
                    try { description = ni.Description ?? string.Empty; } catch { }
                    bool virtualAdapter = LooksVirtual(adapterName, description);

                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua == null || ua.Address == null) continue;
                        if (!IsGlobalIPv6(ua.Address)) continue;
                        string s = ua.Address.ToString();
                        if (string.IsNullOrEmpty(s)) continue;

                        bool dup = false;
                        foreach (var existing in list)
                        {
                            if (existing.Address == s) { dup = true; break; }
                        }
                        if (dup) continue;

                        list.Add(new LocalV6AddressInfo
                        {
                            Address = s,
                            AdapterName = virtualAdapter ? "虚拟网卡/" + adapterName : adapterName,
                            PrefixLength = ua.PrefixLength
                        });
                    }
                }
            }
            catch
            {
            }

            // Physical adapters first.
            var ordered = new List<LocalV6AddressInfo>(list.Count);
            foreach (var info in list)
            {
                if (info.AdapterName != null && info.AdapterName.StartsWith("虚拟网卡/", StringComparison.Ordinal)) continue;
                ordered.Add(info);
            }
            foreach (var info in list)
            {
                if (info.AdapterName != null && info.AdapterName.StartsWith("虚拟网卡/", StringComparison.Ordinal)) ordered.Add(info);
            }
            return ordered;
        }

        /// <summary>Best global IPv6 address of this machine, or an empty string when there is none.</summary>
        public static string GetPreferredGlobalIPv6()
        {
            var infos = GetGlobalIPv6AddressInfos();
            if (infos.Count > 0) return infos[0].Address;
            return string.Empty;
        }

        /// <summary>True when <paramref name="text"/> looks like a bare IPv6 literal.</summary>
        public static bool IsIPv6Literal(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            IPAddress parsed;
            return IPAddress.TryParse(text.Trim(), out parsed)
                   && parsed.AddressFamily == AddressFamily.InterNetworkV6;
        }

        /// <summary>
        /// Bracket-wraps an IPv6 literal so a displayed endpoint stays copy-pasteable.
        /// </summary>
        private static string FormatHostForDisplay(string host)
        {
            if (string.IsNullOrEmpty(host)) return string.Empty;
            return IsIPv6Literal(host) ? "[" + host + "]" : host;
        }

        /// <summary>
        /// "host:port" with IPv6 literals bracketed ("[240e:345::1]:27099"), so the string a peer
        /// sees is the exact string that <see cref="ParseEndpoint"/> accepts back.
        /// </summary>
        public static string FormatEndpoint(string host, int port)
        {
            string h = FormatHostForDisplay((host ?? string.Empty).Trim());
            if (h.Length == 0) h = "127.0.0.1";
            return h + ":" + (port > 0 ? port : DefaultPort);
        }

        /// <summary>
        /// Splits "host", "host:port", "1.2.3.4:27099", "fe80::1" or "[240e:345::1]:27099" into a
        /// connectable host string and a port. Bare IPv6 literals contain colons, so a naive
        /// Split(':') would mangle them; braced forms are therefore required when a port is given.
        /// </summary>
        public static void ParseEndpoint(string input, int defaultPort, out string host, out int port)
        {
            host = "127.0.0.1";
            port = defaultPort > 0 ? defaultPort : DefaultPort;
            if (string.IsNullOrEmpty(input)) return;

            string text = input.Trim();
            if (text.Length == 0) return;

            // [ipv6]:port  /  [ipv6]
            if (text[0] == '[')
            {
                int close = text.IndexOf(']');
                if (close > 0)
                {
                    host = text.Substring(1, close - 1).Trim();
                    if (close + 1 < text.Length && text[close + 1] == ':')
                    {
                        int parsedPort;
                        string portText = text.Substring(close + 2).Trim();
                        if (int.TryParse(portText, out parsedPort) && parsedPort > 0 && parsedPort <= 65535)
                        {
                            port = parsedPort;
                        }
                    }
                    return;
                }
            }

            // A bare IPv6 literal (two or more colons, no brackets) is only a host.
            int colonCount = 0;
            for (int i = 0; i < text.Length; i++) { if (text[i] == ':') colonCount++; }
            if (colonCount >= 2)
            {
                host = text;
                return;
            }

            if (colonCount == 1)
            {
                int idx = text.IndexOf(':');
                string h = text.Substring(0, idx).Trim();
                string portText = text.Substring(idx + 1).Trim();
                int parsedPort;
                if (h.Length > 0) host = h;
                if (int.TryParse(portText, out parsedPort) && parsedPort > 0 && parsedPort <= 65535) port = parsedPort;
                return;
            }

            host = text;
        }

        /// <summary>
        /// Convenience wrapper returning bare address strings, best candidate first.
        /// Virtual adapters and APIPA addresses are still included (they may be the only route
        /// between two machines on a Radmin / ZeroTier network) but always after physical ones.
        /// </summary>
        public static List<string> GetLocalIPv4Addresses()
        {
            var result = new List<string>();
            foreach (var info in GetLocalAddressInfos())
            {
                result.Add(info.Address);
            }
            return result;
        }

        /// <summary>
        /// Best single address to hand to a teammate: prefers a physical LAN/Wi-Fi address,
        /// falls back to a virtual adapter, and finally to an APIPA address. Empty if none.
        /// </summary>
        public static string GetPreferredLanAddress()
        {
            var infos = GetLocalAddressInfos();
            return infos.Count > 0 ? infos[0].Address : string.Empty;
        }

        /// <summary>Result of an attempt to open the inbound firewall for the LAN port.</summary>
        public enum FirewallOpenResult
        {
            AlreadyPresent = 0,
            Created = 1,
            Failed = 2,
            NotAttempted = 3
        }

        private static volatile string _firewallStatus = "未检测";

        /// <summary>Human readable status of the last firewall attempt (shown in the lobby).</summary>
        public static string FirewallStatus
        {
            get { return _firewallStatus ?? "未检测"; }
        }

        /// <summary>
        /// Attempts to add an inbound allow rule for this port so other machines can reach the host.
        /// Windows Firewall blocks inbound TCP by default, which looks exactly like "nothing is
        /// listening" to the joining player, so the host tries to open the port automatically.
        /// Elevation is required to change firewall state; without it this silently reports Failed
        /// and the UI shows the manual command instead.
        /// </summary>
        public static FirewallOpenResult EnsureFirewallOpen(int port)
        {
            try
            {
                string ruleName = "TABCoopMod LAN " + port;
                string check = "netsh advfirewall firewall show rule name=\"" + ruleName + "\"";
                if (RunHidden(check, 4000) == 0)
                {
                    _firewallStatus = "已放行 (规则已存在)";
                    return FirewallOpenResult.AlreadyPresent;
                }

                string add = "netsh advfirewall firewall add rule name=\"" + ruleName + "\""
                           + " dir=in action=allow protocol=TCP localport=" + port;
                int rc = RunHidden(add, 6000);
                if (rc == 0)
                {
                    _firewallStatus = "已自动放行 TCP " + port;
                    ModLogger.Info("[LAN] Opened Windows Firewall inbound TCP " + port + " (rule: " + ruleName + ")");
                    return FirewallOpenResult.Created;
                }

                _firewallStatus = "未能自动放行（需要管理员权限）";
                ModLogger.Warn("[LAN] Could not open firewall for TCP " + port + " (exit " + rc + "). Ask the host to run the netsh command as administrator.");
                return FirewallOpenResult.Failed;
            }
            catch (Exception ex)
            {
                _firewallStatus = "放行检查失败: " + ex.Message;
                ModLogger.Warn("[LAN] Firewall helper failed: " + ex.Message);
                return FirewallOpenResult.Failed;
            }
        }

        /// <summary>The exact command a host must run once, as administrator, if auto-open failed.</summary>
        public static string BuildFirewallCommand(int port)
        {
            return "netsh advfirewall firewall add rule name=\"TABCoopMod LAN " + port + "\""
                 + " dir=in action=allow protocol=TCP localport=" + port;
        }

        /// <summary>
        /// Second-chance firewall open that raises a UAC prompt. The game normally runs unelevated,
        /// so <see cref="EnsureFirewallOpen"/> cannot change firewall state; this shows the standard
        /// Windows consent dialog and only proceeds if the player approves it.
        /// Returns true when the rule is present afterwards (with or without elevation needed).
        /// </summary>
        public static bool EnsureFirewallOpenElevated(int port)
        {
            if (FirewallRuleExists(port))
            {
                _firewallStatus = "已放行 (规则已存在)";
                return true;
            }

            try
            {
                string ruleName = "TABCoopMod LAN " + port;
                var psi = new ProcessStartInfo("netsh",
                    "advfirewall firewall add rule name=\"" + ruleName + "\""
                    + " dir=in action=allow protocol=TCP localport=" + port)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                ModLogger.Info("[LAN] Requesting elevation (UAC) to open inbound TCP " + port + " ...");
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        _firewallStatus = "未能自动放行（提权进程未启动）";
                        return false;
                    }

                    if (!proc.WaitForExit(20000))
                    {
                        try { proc.Kill(); } catch { }
                        _firewallStatus = "未能自动放行（等待管理员确认超时）";
                        ModLogger.Warn("[LAN] Elevated netsh timed out waiting for the UAC prompt.");
                        return false;
                    }

                    if (proc.ExitCode == 0 && FirewallRuleExists(port))
                    {
                        _firewallStatus = "已自动放行 TCP " + port + "（管理员授权）";
                        ModLogger.Info("[LAN] Opened Windows Firewall inbound TCP " + port + " via UAC elevation.");
                        return true;
                    }

                    _firewallStatus = "未能自动放行（管理员授权被拒绝）";
                    ModLogger.Warn("[LAN] Elevated netsh exited with " + proc.ExitCode + " for TCP " + port + ".");
                    return false;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // User pressed "No" on the UAC dialog (ERROR_CANCELLED).
                _firewallStatus = "未能自动放行（你取消了管理员授权）";
                ModLogger.Warn("[LAN] UAC prompt was cancelled while opening TCP " + port + ".");
                return false;
            }
            catch (Exception ex)
            {
                _firewallStatus = "未能自动放行（提权失败: " + ex.Message + "）";
                ModLogger.Warn("[LAN] Elevation helper failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>True when an inbound allow rule for this port already exists.</summary>
        public static bool FirewallRuleExists(int port)
        {
            try
            {
                string check = "advfirewall firewall show rule name=\"TABCoopMod LAN " + port + "\"";
                return RunHidden(check, 4000) == 0;
            }
            catch
            {
                return false;
            }
        }

        private static int RunHidden(string arguments, int timeoutMs)
        {
            var psi = new ProcessStartInfo("netsh", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi))
            {
                if (proc == null) return -1;
                try { proc.StandardOutput.ReadToEnd(); } catch { }
                try { proc.StandardError.ReadToEnd(); } catch { }
                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(); } catch { }
                    return -2;
                }
                return proc.ExitCode;
            }
        }

        public bool IsActive { get; private set; }
        public bool IsHost { get; private set; }
        public byte LocalPlayerId { get; private set; } = 1;
        public IReadOnlyList<PeerInfo> ConnectedPeers => _peers;

        public bool IsDirectConnected => IsActive;
        public string ActivePathSummary
        {
            get
            {
                if (!IsLanMode) return "Local Loopback (127.0.0.1)";
                string target = IsHost
                    ? FormatEndpoint(BindAddress, ListenPort)
                    : FormatEndpoint(JoinAddress, JoinPort);
                if (!IsHost && !string.IsNullOrEmpty(ConnectedRemoteAddress)
                    && !string.Equals(ConnectedRemoteAddress, JoinAddress, StringComparison.Ordinal))
                    target += $" [{ConnectedRemoteAddress}]";
                return $"LAN TCP ({target})";
            }
        }
        public double ActiveDirectRttMs => 0.0;
        public string GetDebugStatsLine()
        {
            long totalBulkPending = 0;
            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    totalBulkPending += _clients[i].PendingBulkBytes;
                    if (_direct != null && _direct.TryGetPeerBulkPendingBytes(_clients[i].PeerId, out long dp))
                        totalBulkPending += Math.Max(0L, dp);
                }
            }
            else if (_hostSendWorker != null)
            {
                totalBulkPending = _hostSendWorker.PendingBulkBytes;
            }
            // Fork extra: which endpoint this transport actually bound to, and whether it is a LAN
            // (non-loopback) session — without it a "wrong IP" bug is invisible in the HUD.
            string bindSuffix = IsLanMode
                ? $", Bind={FormatEndpoint(BindAddress, ListenPort)}, Lan={IsLanMode}"
                : string.Empty;
            string baseLine = totalBulkPending > 0
                ? $"LocalTcpLoopback(Active={IsActive}, Peers={_peers.Count}{bindSuffix}, qBulkKB={totalBulkPending / 1024})"
                : $"LocalTcpLoopback(Active={IsActive}, Peers={_peers.Count}{bindSuffix})";
            return _direct != null ? $"{baseLine} | {_direct.GetDebugStatsLine()}" : baseLine;
        }

        public bool TryGetPeerDiagnostics(byte peerPlayerId, out PeerConnectionDiag diag)
        {
            ResolvePeerBulkRoute(peerPlayerId, out _, out string bulkPath, out uint bulkKbps);
            diag = new PeerConnectionDiag
            {
                PlayerId = peerPlayerId,
                IsDirectUdp = false,
                PathSummary = ActivePathSummary,
                DirectRttMs = -1.0,
                BulkPathSummary = bulkPath,
                BulkKbps = bulkKbps
            };
            if (!IsActive) return false;
            if (!IsHost) return peerPlayerId == 1;
            for (int i = 0; i < _peers.Count; i++)
            {
                if (_peers[i].PlayerId == peerPlayerId) return true;
            }
            return false;
        }

        public bool TryGetPeerOutboundBulkPendingBytes(byte peerPlayerId, out long pendingBytes)
        {
            pendingBytes = 0;
            if (!IsActive) return false;
            bool found = false;
            if (_direct != null && _direct.TryGetPeerBulkPendingBytes(peerPlayerId, out long directPending))
            {
                pendingBytes += Math.Max(0L, directPending);
                found = true;
            }
            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    if (_clients[i].PeerId == peerPlayerId)
                    {
                        pendingBytes += _clients[i].PendingBulkBytes;
                        return true;
                    }
                }
                return found;
            }
            if (peerPlayerId == 1 && _hostSendWorker != null)
            {
                pendingBytes += _hostSendWorker.PendingBulkBytes;
                return true;
            }
            return found;
        }

        private void ResolvePeerBulkRoute(byte peerPlayerId, out bool useDirectSidecar, out string bulkSummary, out uint bulkKbps)
        {
            useDirectSidecar = false;
            string tcpLabel = ActivePathSummary;
            uint tcpKbps = _tcpPeerBw.TryGetValue(peerPlayerId, out var tbw) ? tbw.MeasuredBulkKbps : 0;

            if (_direct != null && _direct.TryGetPeerBulkRouteInfo(peerPlayerId, out string directSummary, out uint directKbps, out bool directActive) && directActive)
            {
                if ((tcpKbps > 0 && directKbps > (uint)(tcpKbps * 1.25))
                    || (tcpKbps == 0 && directKbps >= 1024))
                {
                    useDirectSidecar = true;
                    bulkSummary = directSummary;
                    bulkKbps = directKbps;
                    return;
                }
            }

            bulkSummary = tcpLabel;
            bulkKbps = tcpKbps;
        }

        public event Action<byte, PacketType, BinaryReader> OnPacketReceived;
        public event Action<PeerInfo> OnPeerConnected;
        public event Action<byte> OnPeerDisconnected;
        public event Action<string, string, string> OnVersionMismatch;

        public void StartHost(int maxPlayers = 3)
        {
            Dispose();
            IsHost = true;
            LocalPlayerId = 1;
            _maxPlayers = Math.Max(2, maxPlayers);
            _peers.Clear();
            _peers.Add(new PeerInfo { PlayerId = 1, PlayerName = "HostPlayer", IsReady = true });

            // Resolve the bind endpoint from the upstream property group. The fork constructor
            // normalises its IPAddress into BindAddress, so "0.0.0.0" / "*" / "::" / a literal
            // address all arrive here through one path.
            IPAddress bindAddr = IPAddress.Loopback;
            string bind = (BindAddress ?? string.Empty).Trim();
            if (bind.Length > 0)
            {
                if (bind == "0.0.0.0" || bind == "*")
                {
                    bindAddr = IPAddress.Any;
                }
                else if (bind == "::")
                {
                    bindAddr = IPAddress.IPv6Any;
                }
                else if (!IPAddress.TryParse(bind, out bindAddr))
                {
                    bindAddr = IPAddress.Any;
                }
            }

            int port = (ListenPort > 0 && ListenPort <= 65535) ? ListenPort : DefaultPort;
            bool started = false;
            _dualStack = false;
            // Dual-stack hosting. Binding only IPAddress.Any (IPv4) makes the room unreachable for
            // anyone whose path to us is IPv6 -- which is the common case behind carrier-grade NAT
            // (IPv4 100.64/10), where the host has a routable 240e::/IPv6 address but no reachable
            // IPv4 address at all. IPv6Any with DualMode=true accepts IPv4 *and* IPv6 clients on the
            // same port, and still leaves Loopback-only sessions untouched.
            if (IsLanMode && (bindAddr.Equals(IPAddress.Any) || bindAddr.Equals(IPAddress.IPv6Any)))
            {
                try
                {
                    var dualListener = new TcpListener(IPAddress.IPv6Any, port);
                    dualListener.Server.DualMode = true;
                    // Belt and suspenders: some dual-mode stacks still honour IPV6_V6ONLY from the
                    // machine default unless it is cleared explicitly.
                    dualListener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, false);
                    dualListener.Start();
                    _listener = dualListener;
                    bindAddr = IPAddress.IPv6Any;
                    _dualStack = true;
                    started = true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LocalTcpLoopbackTransport] Dual-stack listen failed ({ex.Message}); falling back to IPv4-only.");
                    if (bindAddr.Equals(IPAddress.IPv6Any)) bindAddr = IPAddress.Any;
                }
            }

            if (!started)
            {
                _listener = new TcpListener(bindAddr, port);
                _listener.Start();
            }
            IsActive = true;
            if (ShouldEnableDirectSidecar)
                InitializeDirectSidecar(isHost: true);
            ModLogger.Info($"[LocalTcpLoopbackTransport] Host listening on {bindAddr}:{port} (LanMode={IsLanMode}, DualStack={_dualStack}, DirectSidecar={_direct != null})");

            if (IsLanMode)
            {
                // Windows Firewall drops inbound TCP by default, which is indistinguishable from
                // "no one is listening" for the joining player. Try to open it once per host start.
                EnsureFirewallOpen(port);
            }
        }

        public void ConnectToHost(string targetAddressOrSteamId)
        {
            Dispose();
            IsHost = false;
            LocalPlayerId = 0; // Assigned by Host upon HandshakeAccept
            _peers.Clear();

            // Fork ParseEndpoint understands "1.2.3.4", "1.2.3.4:27099", bare IPv6 ("240e:345::1")
            // and bracketed IPv6 with a port ("[240e:345::1]:27099"); it is a superset of the
            // inline upstream parser, so it is the single endpoint-parsing path here. When no
            // explicit target is given, fall back to the JoinAddress/JoinPort property group.
            string host;
            int port;
            string target = targetAddressOrSteamId?.Trim();
            if (!string.IsNullOrEmpty(target))
            {
                ParseEndpoint(target, (JoinPort > 0 && JoinPort <= 65535) ? JoinPort : DefaultPort, out host, out port);
            }
            else
            {
                host = string.IsNullOrWhiteSpace(JoinAddress) ? "127.0.0.1" : JoinAddress.Trim();
                port = (JoinPort > 0 && JoinPort <= 65535) ? JoinPort : DefaultPort;
            }

            JoinAddress = host;
            JoinPort = port;
            ConnectedRemoteAddress = string.Empty;

            // Bounded connect: a wrong IP or a firewalled host must surface as a clear error
            // instead of blocking the render thread on the OS default (~21s SYN retries).
            // TABCOOP_LAN_CONNECT_TIMEOUT_MS overrides the default budget.
            int timeoutMs = ConnectTimeoutMs;
            if (int.TryParse(Environment.GetEnvironmentVariable("TABCOOP_LAN_CONNECT_TIMEOUT_MS"), out int envTimeout) && envTimeout > 0)
                timeoutMs = envTimeout;

            try
            {
                // ConnectTcpFastest resolves every A/AAAA record and races them, and creates each
                // probe socket with the family of its candidate address -- an IPv6 literal therefore
                // never reaches an IPv4-only TcpClient (which throws "address family not supported").
                _clientToHost = ConnectTcpFastest(host, port, timeoutMs, out string connectedAddress);
                ConnectedRemoteAddress = connectedAddress;
            }
            catch (TimeoutException ex)
            {
                Dispose();
                throw new TimeoutException(
                    $"连接 {FormatEndpoint(host, port)} 超时（{timeoutMs} ms 无响应）。" +
                    "请确认房主已点【创建局域网房间】、双方在同一网段、" +
                    "且房主已放行 TCP 防火墙（IPv6 同样需要放行）。", ex);
            }
            catch (InvalidOperationException)
            {
                // ConnectTcpFastest already produced a Chinese, actionable message (DNS failure).
                Dispose();
                throw;
            }
            catch (Exception ex)
            {
                Dispose();
                throw new InvalidOperationException(
                    $"无法连接 {FormatEndpoint(host, port)} — {ex.Message}。" +
                    "请确认房主已创建局域网房间、IP 填写正确、且未被防火墙拦截。", ex);
            }

            _streamToHost = _clientToHost.GetStream();
            _hostSendWorker = new TcpPeerSendWorker(1, _clientToHost, _streamToHost, IsLanMode);
            IsActive = true;
            if (ShouldEnableDirectSidecar)
                InitializeDirectSidecar(isHost: false);

            ModLogger.Info($"[LocalTcpLoopbackTransport] Connected to Host at {FormatEndpoint(host, port)} ({ConnectedRemoteAddress}), sending HandshakeRequest...");
            SendToPeer(1, SendChannel.ReliableCommand, PacketType.HandshakeRequest, w =>
            {
                w.Write(Environment.UserName ?? "ClientPlayer");
                w.Write(ModInfo.Version);
                w.Write(IsLoopbackOrPrivateLanTarget);
            });
        }

        private static byte[] SerializePayload(Action<BinaryWriter> writePayload)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                writePayload?.Invoke(w);
                w.Flush();
                return ms.ToArray();
            }
        }

        private static byte[] BuildFrameFromPayload(byte senderId, PacketType type, byte[] payload)
        {
            int plen = payload?.Length ?? 0;
            byte[] frame = new byte[8 + plen];
            frame[0] = 0x54; // 'T'
            frame[1] = 0x42; // 'B'
            frame[2] = (byte)type;
            frame[3] = senderId;
            Buffer.BlockCopy(BitConverter.GetBytes(plen), 0, frame, 4, 4);
            if (plen > 0)
                Buffer.BlockCopy(payload, 0, frame, 8, plen);
            return frame;
        }

        private void SendToPeerPayload(byte targetPlayerId, SendChannel channel, PacketType type, byte[] payload, byte[] prebuiltTcpFrame = null, bool forceTcpForSnapshot = false)
        {
            if (!IsActive) return;

            bool isSnapshotBulk = type == PacketType.SnapshotBegin || type == PacketType.SnapshotChunk;
            if (IsHost && isSnapshotBulk && !forceTcpForSnapshot && _direct != null)
            {
                bool useDirectSidecar;
                if (type == PacketType.SnapshotBegin || !_pinnedSnapshotUseSidecar.TryGetValue(targetPlayerId, out useDirectSidecar))
                {
                    ResolvePeerBulkRoute(targetPlayerId, out useDirectSidecar, out string chosenBulk, out uint chosenKbps);
                    _pinnedSnapshotUseSidecar[targetPlayerId] = useDirectSidecar;
                    if (type == PacketType.SnapshotBegin)
                    {
                        ModLogger.Info($"[LocalTcpLoopbackTransport] Snapshot route for P{targetPlayerId}: BulkPath=\"{chosenBulk}\" ({chosenKbps:N0} KB/s, useDirectSidecar={useDirectSidecar}) | MatchCmdPath=\"{ActivePathSummary}\"");
                    }
                }
                if (useDirectSidecar && _direct.TrySendPacket(targetPlayerId, SendChannel.ReliableOrdered, type, payload))
                    return;
            }

            byte[] frame = prebuiltTcpFrame ?? BuildFrameFromPayload(LocalPlayerId, type, payload);
            if (IsHost)
            {
                foreach (var c in _clients)
                {
                    if (c.PeerId == targetPlayerId)
                    {
                        c.Enqueue(channel, frame);
                        break;
                    }
                }
            }
            else
            {
                _hostSendWorker?.Enqueue(channel, frame);
            }
        }

        public void SendToPeer(byte targetPlayerId, SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            if (!IsActive) return;
            byte[] payload = SerializePayload(writePayload);
            // Targeted SendToPeer for SnapshotBegin/SnapshotChunk is only invoked on SnapshotChunkRequest
            // stall recovery; bypass Direct UDP sidecar so retransmitted chunks are guaranteed over TCP.
            SendToPeerPayload(targetPlayerId, channel, type, payload, prebuiltTcpFrame: null, forceTcpForSnapshot: true);
        }

        public void Broadcast(SendChannel channel, PacketType type, Action<BinaryWriter> writePayload)
        {
            if (!IsActive) return;
            byte[] payload = SerializePayload(writePayload);
            byte[] sharedTcpFrame = BuildFrameFromPayload(LocalPlayerId, type, payload);

            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    SendToPeerPayload(_clients[i].PeerId, channel, type, payload, sharedTcpFrame, forceTcpForSnapshot: false);
                }
            }
            else
            {
                _hostSendWorker?.Enqueue(channel, sharedTcpFrame);
            }
        }

        public void PollEvents()
        {
            if (!IsActive) return;

            try
            {
                while (_mainThreadActions.TryDequeue(out var act))
                {
                    try { act(); } catch { }
                }

                if (_direct != null)
                {
                    PumpDirectSidecarRetry();
                    while (_direct.TryDequeueIncoming(out var directPkt))
                    {
                        using (var ms = new MemoryStream(directPkt.Payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
                            OnPacketReceived?.Invoke(directPkt.SenderId, directPkt.Type, reader);
                        }
                    }
                }

                PumpTcpBandwidthProbes();

                if (IsHost)
                {
                    while (_listener != null && _listener.Pending())
                    {
                        var tcp = _listener.AcceptTcpClient();
                        tcp.NoDelay = true;
                        _pendingAccepts.Add((tcp, tcp.GetStream(), DateTime.UtcNow.Ticks));
                    }

                    long nowTicks = DateTime.UtcNow.Ticks;
                    for (int i = _pendingAccepts.Count - 1; i >= 0; i--)
                    {
                        var pending = _pendingAccepts[i];
                        if (pending.Client == null || pending.Client.Client == null || !pending.Client.Connected)
                        {
                            ClosePending(i);
                            continue;
                        }

                        if (!pending.Stream.DataAvailable)
                        {
                            if (nowTicks - pending.AcceptedAtTicks > TimeSpan.FromSeconds(3).Ticks || IsSocketDisconnected(pending.Client))
                                ClosePending(i);
                            continue;
                        }

                        if (!TryReadSingleFrame(pending.Stream, out var pktType, out byte senderId, out byte[] payload))
                        {
                            ClosePending(i);
                            continue;
                        }

                        if (pktType == PacketType.LobbyProbe)
                        {
                            byte phase = HostRoomPhaseProvider != null ? HostRoomPhaseProvider() : (byte)1;
                            string hostName = _peers.Count > 0 ? (_peers[0].PlayerName ?? "HostPlayer") : "HostPlayer";
                            byte[] ack = BuildFrame(1, PacketType.LobbyProbeAck, w =>
                            {
                                w.Write((byte)_peers.Count);
                                w.Write((byte)_maxPlayers);
                                w.Write(phase);
                                w.Write(hostName);
                            });
                            TryWriteFrame(pending.Stream, ack);
                            ClosePending(i);
                            continue;
                        }

                        if (pktType == PacketType.HandshakeRequest)
                        {
                            byte assignedId = AllocateLowestFreePlayerId();
                            if (_peers.Count >= _maxPlayers || assignedId == 0)
                            {
                                byte[] reject = BuildFrame(1, PacketType.JoinRejected,
                                    w => w.Write("房间已满（最多 3 人）"));
                                TryWriteFrame(pending.Stream, reject);
                                ModLogger.Info($"[LocalTcpLoopbackTransport] Rejected client: room full ({_peers.Count}/{_maxPlayers}).");
                                ClosePending(i);
                                continue;
                            }

                            _pendingAccepts.RemoveAt(i);
                            var worker = new TcpPeerSendWorker(assignedId, pending.Client, pending.Stream, IsLanMode);
                            _clients.Add(worker);
                            ModLogger.Info($"[LocalTcpLoopbackTransport] Accepted client connection -> Assigned PlayerId={assignedId}");

                            using (var ms = new MemoryStream(payload, false))
                            using (var reader = new BinaryReader(ms))
                            {
                                HandleInternalOrDispatch(assignedId, pktType, reader);
                            }

                            bool stillConnected = false;
                            for (int c = 0; c < _clients.Count; c++)
                            {
                                if (_clients[c].PeerId == assignedId)
                                {
                                    stillConnected = true;
                                    break;
                                }
                            }
                            if (!stillConnected) continue;

                            if (worker.IsFaulted || !ReadAvailableFrames(pending.Stream, assignedId))
                            {
                                RemoveClientById(assignedId);
                            }
                            continue;
                        }

                        ClosePending(i);
                    }

                    for (int i = _clients.Count - 1; i >= 0; i--)
                    {
                        var entry = _clients[i];
                        if (entry.IsFaulted || !ReadAvailableFrames(entry.Stream, entry.PeerId) || IsSocketDisconnected(entry.Client))
                        {
                            byte deadId = entry.PeerId;
                            entry.Dispose();
                            _clients.RemoveAt(i);
                            _tcpPeerBw.Remove(deadId);
                            _pinnedSnapshotUseSidecar.Remove(deadId);
                            _direct?.RemovePeer(deadId);
                            _peers.RemoveAll(p => p.PlayerId == deadId);
                            OnPeerDisconnected?.Invoke(deadId);
                        }
                    }
                }
                else if (_streamToHost != null)
                {
                    if ((_hostSendWorker != null && _hostSendWorker.IsFaulted)
                        || !ReadAvailableFrames(_streamToHost, 1)
                        || IsSocketDisconnected(_clientToHost))
                    {
                        ModLogger.Warn("[LocalTcpLoopbackTransport] Disconnected from Host.");
                        Dispose();
                        OnPeerDisconnected?.Invoke(1);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error("[LocalTcpLoopbackTransport] Exception in PollEvents", ex);
            }
        }

        private byte AllocateLowestFreePlayerId()
        {
            int limit = Math.Min(255, Math.Max(2, _maxPlayers));
            for (int candidate = 2; candidate <= limit; candidate++)
            {
                byte id = (byte)candidate;
                bool used = false;
                for (int i = 0; i < _clients.Count; i++)
                {
                    if (_clients[i].PeerId == id) { used = true; break; }
                }
                if (!used)
                {
                    for (int i = 0; i < _peers.Count; i++)
                    {
                        if (_peers[i].PlayerId == id) { used = true; break; }
                    }
                }
                if (!used) return id;
            }
            return 0;
        }

        private void ClosePending(int index)
        {
            var p = _pendingAccepts[index];
            _pendingAccepts.RemoveAt(index);
            try { p.Stream?.Close(); p.Client?.Close(); } catch { }
        }

        public void DisconnectPeer(byte playerId)
        {
            if (!IsHost || playerId == 0 || playerId == 1) return;
            for (int i = _clients.Count - 1; i >= 0; i--)
            {
                if (_clients[i].PeerId == playerId)
                {
                    var entry = _clients[i];
                    entry.FlushCommandsBrief(50);
                    entry.Dispose();
                    _clients.RemoveAt(i);
                }
            }
            _tcpPeerBw.Remove(playerId);
            _pinnedSnapshotUseSidecar.Remove(playerId);
            _direct?.RemovePeer(playerId);
            _peers.RemoveAll(p => p.PlayerId == playerId);
        }

        private void RemoveClientById(byte playerId)
        {
            for (int i = _clients.Count - 1; i >= 0; i--)
            {
                if (_clients[i].PeerId == playerId)
                {
                    var entry = _clients[i];
                    entry.Dispose();
                    _clients.RemoveAt(i);
                }
            }
            _tcpPeerBw.Remove(playerId);
            _pinnedSnapshotUseSidecar.Remove(playerId);
            _direct?.RemovePeer(playerId);
            _peers.RemoveAll(p => p.PlayerId == playerId);
            OnPeerDisconnected?.Invoke(playerId);
        }

        /// <summary>
        /// A public LAN/frp hostname can resolve to multiple IPs with very different routes.
        /// Connect to all resolved addresses in parallel and keep the first TCP handshake that
        /// succeeds, so a slow/bad A record cannot mask a nearby one.
        /// </summary>
        private static TcpClient ConnectTcpFastest(string host, int port, int timeoutMs, out string connectedAddress)
        {
            connectedAddress = string.Empty;
            IPAddress[] addresses;
            try
            {
                addresses = Dns.GetHostAddresses(host);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"解析 {host} 失败。", ex);
            }

            const int maxWaitHandles = 64;
            var pending = new List<(TcpClient Client, IAsyncResult Result, WaitHandle WaitHandle, IPAddress Address)>();
            if (addresses != null)
            {
                foreach (var address in addresses)
                {
                    if (address == null) continue;
                    if (pending.Count >= maxWaitHandles) break;
                    TcpClient client = null;
                    try
                    {
                        client = new TcpClient(address.AddressFamily) { NoDelay = true };
                        var result = client.BeginConnect(address, port, null, null);
                        pending.Add((client, result, result.AsyncWaitHandle, address));
                    }
                    catch
                    {
                        try { client?.Close(); } catch { }
                    }
                }
            }

            if (pending.Count == 0)
                throw new TimeoutException($"连接 {host}:{port} 失败：没有可用地址。");

            var started = System.Diagnostics.Stopwatch.StartNew();
            TcpClient winner = null;
            while (pending.Count > 0)
            {
                int remaining = timeoutMs - (int)started.ElapsedMilliseconds;
                if (remaining <= 0) break;

                var handles = new WaitHandle[pending.Count];
                for (int i = 0; i < pending.Count; i++) handles[i] = pending[i].WaitHandle;

                int index;
                try
                {
                    index = WaitHandle.WaitAny(handles, remaining);
                }
                catch
                {
                    break;
                }
                if (index == WaitHandle.WaitTimeout) break;

                var entry = pending[index];
                pending.RemoveAt(index);
                try
                {
                    entry.Client.EndConnect(entry.Result);
                    winner = entry.Client;
                    connectedAddress = entry.Address.ToString();
                    try { entry.WaitHandle?.Close(); } catch { }
                    break;
                }
                catch
                {
                    try { entry.WaitHandle?.Close(); } catch { }
                    try { entry.Client.Close(); } catch { }
                }
            }

            foreach (var entry in pending)
            {
                try { entry.WaitHandle?.Close(); } catch { }
                try { entry.Client.Close(); } catch { }
            }

            if (winner == null)
                throw new TimeoutException($"连接 {host}:{port} 超时（{timeoutMs}ms）。");
            return winner;
        }

        private static bool IsLoopbackOrPrivateAddress(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            host = host.Trim();
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            return IPAddress.TryParse(host, out var ip) && IsLoopbackOrPrivateAddress(ip);
        }

        private static bool IsLoopbackOrPrivateAddress(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip)) return true;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254);
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal) return true;
                byte[] b = ip.GetAddressBytes();
                return (b[0] & 0xFE) == 0xFC;
            }
            return false;
        }

        private static bool IsSocketDisconnected(TcpClient client)
        {
            try
            {
                if (client == null || client.Client == null || !client.Connected) return true;
                return client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Creates a TcpClient whose socket family matches the target, so an IPv6 literal is not
        /// sent through an IPv4-only socket (which fails with AddressFamilyNotSupported instead of
        /// a useful result).
        /// </summary>
        private static TcpClient CreateProbeClient(string host, int timeoutMs)
        {
            IPAddress parsed;
            bool isV6 = IPAddress.TryParse(host, out parsed) && parsed.AddressFamily == AddressFamily.InterNetworkV6;
            var client = isV6 ? new TcpClient(AddressFamily.InterNetworkV6) : new TcpClient();
            client.NoDelay = true;
            client.ReceiveTimeout = timeoutMs;
            client.SendTimeout = timeoutMs;
            return client;
        }

        public static LocalProbeResult ProbeLocalHost(string host = "127.0.0.1", int port = DefaultPort, int timeoutMs = 250)
        {
            var result = new LocalProbeResult { IsOnline = false };
            TcpClient tcp = null;
            try
            {
                tcp = CreateProbeClient(host, timeoutMs);
                var iar = tcp.BeginConnect(host, port, null, null);
                if (!iar.AsyncWaitHandle.WaitOne(timeoutMs))
                    return result;
                tcp.EndConnect(iar);

                using (var stream = tcp.GetStream())
                {
                    stream.ReadTimeout = timeoutMs;
                    stream.WriteTimeout = timeoutMs;
                    byte[] probe = BuildFrame(0, PacketType.LobbyProbe, null);
                    stream.Write(probe, 0, probe.Length);
                    stream.Flush();

                    if (TryReadSingleFrame(stream, out var pktType, out _, out byte[] payload) && pktType == PacketType.LobbyProbeAck)
                    {
                        using (var ms = new MemoryStream(payload, false))
                        using (var reader = new BinaryReader(ms))
                        {
                            result.IsOnline = true;
                            result.PlayerCount = reader.ReadByte();
                            result.MaxPlayers = reader.ReadByte();
                            result.RoomPhase = reader.ReadByte();
                            result.HostName = reader.ReadString();
                        }
                    }
                }
            }
            catch
            {
                // Host not listening or timed out; keep IsOnline = false quietly.
            }
            finally
            {
                try { tcp?.Close(); } catch { }
            }
            return result;
        }

        /// <summary>
        /// Probes an arbitrary LAN host and reports *why* it failed instead of swallowing the
        /// error. A closed/blocked port and a wrong address both looked identical ("no host") in
        /// <see cref="ProbeLocalHost"/>, which made remote troubleshooting impossible.
        /// </summary>
        public static bool ProbeLanHost(string host, int port, int timeoutMs, out LocalProbeResult result, out string failure)
        {
            result = new LocalProbeResult { IsOnline = false };
            failure = string.Empty;
            TcpClient tcp = null;

            if (string.IsNullOrEmpty(host))
            {
                failure = "未填写 IP 地址";
                return false;
            }

            IPAddress parsedIp;
            bool targetIsV6 = IPAddress.TryParse(host, out parsedIp)
                              && parsedIp.AddressFamily == AddressFamily.InterNetworkV6;
            if (!targetIsV6 && !IPAddress.TryParse(host, out parsedIp))
            {
                // Allow a plain hostname too, but surface DNS failures clearly.
                try
                {
                    var addresses = Dns.GetHostAddresses(host);
                    if (addresses == null || addresses.Length == 0)
                    {
                        failure = "无法解析主机名（DNS 无结果）";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    failure = "无法解析主机名: " + ex.Message;
                    return false;
                }
            }

            if (IsApipa(host))
            {
                failure = "169.254.x.x 是无效地址（对方网卡没拿到 IP），请让对方运行 ipconfig 查看 192.168.x.x 地址";
                return false;
            }

            // A link-local fe80:: address needs a zone id and never crosses a router, so a peer
            // cannot be reached through it.
            if (targetIsV6 && parsedIp.IsIPv6LinkLocal)
            {
                failure = "fe80:: 是链路本地地址，只在同一台交换机内有效，跨网络无法连接";
                return false;
            }

            try
            {
                tcp = CreateProbeClient(host, timeoutMs);
                IAsyncResult iar = tcp.BeginConnect(host, port, null, null);
                if (!iar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    failure = targetIsV6
                        ? $"连接超时（{timeoutMs} ms 内没有任何响应）。检查：① 房主是否点了【创建局域网房间】 ② 房主的 Windows 防火墙是否放行了 TCP {port}（IPv6 也需要放行） ③ IPv6 地址是否抄错"
                        : $"连接超时（{timeoutMs} ms 内没有任何响应）。检查：① 房主是否点了【创建局域网房间】 ② 房主的 Windows 防火墙是否放行了 TCP {port} ③ IP 是否抄错 ④ 双方是否在不同网络（异地联机请用 IPv6 地址）";
                    return false;
                }

                try
                {
                    tcp.EndConnect(iar);
                }
                catch (SocketException se)
                {
                    switch (se.SocketErrorCode)
                    {
                        case SocketError.ConnectionRefused:
                            failure = "连接被拒绝（对方主机在线但 27099 端口没有监听，可能房主还没点【创建局域网房间】）";
                            break;
                        case SocketError.HostUnreachable:
                        case SocketError.NetworkUnreachable:
                            failure = "网络不可达（该 IP 与本机不在同一网络，检查网段或 VPN）";
                            break;
                        case SocketError.TimedOut:
                            failure = "连接超时（多半是防火墙丢弃了数据包）";
                            break;
                        default:
                            failure = "连接失败: " + se.SocketErrorCode;
                            break;
                    }
                    return false;
                }

                using (var stream = tcp.GetStream())
                {
                    stream.ReadTimeout = timeoutMs;
                    stream.WriteTimeout = timeoutMs;
                    byte[] probe = BuildFrame(0, PacketType.LobbyProbe, null);
                    stream.Write(probe, 0, probe.Length);
                    stream.Flush();

                    PacketType pktType;
                    byte senderId;
                    byte[] payload;
                    if (!TryReadSingleFrame(stream, out pktType, out senderId, out payload))
                    {
                        failure = $"TCP 已连上 {host}:{port}，但对方没有回应探测包（端口被别的程序占用，或对方版本不是 LAN 版）";
                        return false;
                    }

                    if (pktType != PacketType.LobbyProbeAck)
                    {
                        failure = $"对方端口有响应，但不是本 mod 的房主（返回包类型={pktType}）";
                        return false;
                    }

                    using (var ms = new MemoryStream(payload, false))
                    using (var reader = new BinaryReader(ms))
                    {
                        result.IsOnline = true;
                        result.PlayerCount = reader.ReadByte();
                        result.MaxPlayers = reader.ReadByte();
                        result.RoomPhase = reader.ReadByte();
                        result.HostName = reader.ReadString();
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                failure = "探测异常: " + ex.Message;
                return false;
            }
            finally
            {
                try { tcp?.Close(); } catch { }
            }
        }

        private static bool TryReadSingleFrame(NetworkStream stream, out PacketType pktType, out byte senderId, out byte[] payload)
        {
            pktType = 0;
            senderId = 0;
            payload = null;
            try
            {
                byte[] header = new byte[8];
                int read = 0;
                while (read < 8)
                {
                    int n = stream.Read(header, read, 8 - read);
                    if (n <= 0) return false;
                    read += n;
                }
                if (header[0] != 0x54 || header[1] != 0x42) return false;
                pktType = (PacketType)header[2];
                senderId = header[3];
                int payloadLen = BitConverter.ToInt32(header, 4);
                if (payloadLen < 0 || payloadLen > 4 * 1024 * 1024) return false;
                payload = new byte[payloadLen];
                int offset = 0;
                while (offset < payloadLen)
                {
                    int n = stream.Read(payload, offset, payloadLen - offset);
                    if (n <= 0) return false;
                    offset += n;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool ReadAvailableFrames(NetworkStream stream, byte defaultSenderId)
        {
            try
            {
                while (stream.DataAvailable)
                {
                    byte[] header = new byte[8];
                    int read = 0;
                    while (read < 8)
                    {
                        int n = stream.Read(header, read, 8 - read);
                        if (n <= 0) return false;
                        read += n;
                    }

                    if (header[0] != 0x54 || header[1] != 0x42)
                    {
                        ModLogger.Warn("[LocalTcpLoopbackTransport] Invalid frame magic!");
                        return false;
                    }

                    var pktType = (PacketType)header[2];
                    byte senderId = header[3] != 0 ? header[3] : defaultSenderId;
                    int payloadLen = BitConverter.ToInt32(header, 4);
                    if (payloadLen < 0 || payloadLen > 16 * 1024 * 1024)
                    {
                        ModLogger.Warn($"[LocalTcpLoopbackTransport] Invalid TCP frame payloadLen={payloadLen}; closing stream.");
                        return false;
                    }

                    byte[] payload = new byte[payloadLen];
                    int offset = 0;
                    while (offset < payloadLen)
                    {
                        int n = stream.Read(payload, offset, payloadLen - offset);
                        if (n <= 0) return false;
                        offset += n;
                    }

                    using (var ms = new MemoryStream(payload, false))
                    using (var reader = new BinaryReader(ms))
                    {
                        HandleInternalOrDispatch(senderId, pktType, reader);
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void HandleInternalOrDispatch(byte senderId, PacketType pktType, BinaryReader reader)
        {
            if (IsHost && pktType == PacketType.HandshakeRequest)
            {
                string clientName = reader.ReadString();
                string version = reader.ReadString();
                bool clientLocalLan = reader.BaseStream.Position < reader.BaseStream.Length
                    && reader.ReadBoolean();
                bool versionMatched = string.Equals(version, ModInfo.Version, StringComparison.Ordinal);
                if (!versionMatched)
                    ModLogger.Warn($"[LocalTcpLoopbackTransport] Version mismatch! Host={ModInfo.Version}, Client({clientName})={version}");
                else
                    ModLogger.Info($"[LocalTcpLoopbackTransport] Handshake from {clientName} (ver={version}, localLan={clientLocalLan}).");
                var peer = new PeerInfo
                {
                    PlayerId = senderId,
                    FactionSlot = senderId,
                    PlayerName = $"{clientName}#{senderId}",
                    IsReady = false,
                    IsLocalOrPrivateLan = clientLocalLan
                };
                _peers.RemoveAll(p => p.PlayerId == senderId);
                _peers.Add(peer);
                _tcpPeerBw[senderId] = new TcpPeerBwState { ConnectedTs = Stopwatch.GetTimestamp() };

                SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.HandshakeAccept, w =>
                {
                    w.Write(senderId);
                    w.Write((byte)_peers.Count);
                    foreach (var p in _peers)
                    {
                        w.Write(p.PlayerId);
                        w.Write(p.PlayerName);
                        w.Write(p.IsReady);
                    }
                    w.Write(ModInfo.Version);
                    w.Write((byte)_peers.Count);
                    foreach (var p in _peers)
                        w.Write(p.EffectiveFactionSlot);
                });

                if (_direct != null)
                {
                    _direct.SetLocalPlayerId(LocalPlayerId);
                    _direct.RefreshExternalCandidatesAsync();
                    SendDirectCandidatesOverTcp(senderId);
                }

                OnPeerConnected?.Invoke(peer);
                if (!versionMatched)
                    OnVersionMismatch?.Invoke(clientName, ModInfo.Version, version);
                return;
            }

            if (!IsHost && pktType == PacketType.HandshakeAccept)
            {
                LocalPlayerId = reader.ReadByte();
                byte count = reader.ReadByte();
                _peers.Clear();
                for (int i = 0; i < count; i++)
                {
                    byte pid = reader.ReadByte();
                    _peers.Add(new PeerInfo
                    {
                        PlayerId = pid,
                        FactionSlot = pid,
                        PlayerName = reader.ReadString(),
                        IsReady = reader.ReadBoolean()
                    });
                }
                string hostVersion = reader.BaseStream.Position < reader.BaseStream.Length
                    ? reader.ReadString()
                    : "<=0.1.2";
                if (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    byte slotCount = reader.ReadByte();
                    for (int i = 0; i < slotCount && reader.BaseStream.Position < reader.BaseStream.Length; i++)
                    {
                        byte slot = reader.ReadByte();
                        if (i < _peers.Count && slot >= 1 && slot <= 3)
                            _peers[i].FactionSlot = slot;
                    }
                }
                if (_direct != null)
                {
                    _direct.SetLocalPlayerId(LocalPlayerId);
                    _direct.RefreshExternalCandidatesAsync();
                    SendDirectCandidatesOverTcp(1);
                }
                ModLogger.Info($"[LocalTcpLoopbackTransport] HandshakeAccepted! LocalPlayerId={LocalPlayerId}, Peers={_peers.Count}, HostVer={hostVersion}");
                OnPeerConnected?.Invoke(_peers.Find(p => p.PlayerId == LocalPlayerId));
                if (!string.Equals(hostVersion, ModInfo.Version, StringComparison.Ordinal))
                {
                    string hostName = _peers.Find(p => p.PlayerId == 1)?.PlayerName ?? "Host";
                    ModLogger.Warn($"[LocalTcpLoopbackTransport] Version mismatch! Client={ModInfo.Version}, Host({hostName})={hostVersion}");
                    OnVersionMismatch?.Invoke(hostName, ModInfo.Version, hostVersion);
                }
                return;
            }

            if (pktType == PacketType.DirectEndpointExchange)
            {
                HandleDirectEndpointExchangeOverTcp(senderId, reader);
                return;
            }
            if (pktType == PacketType.DirectCutoverSync)
            {
                HandleDirectCutoverSyncOverTcp(senderId, reader);
                return;
            }
            if (pktType == PacketType.DirectFallbackBatch)
            {
                HandleDirectFallbackBatchOverTcp(senderId, reader);
                return;
            }
            if (pktType == PacketType.BandwidthProbeChunk)
            {
                HandleTcpBandwidthProbeChunk(senderId, reader);
                return;
            }
            if (pktType == PacketType.BandwidthProbeAck)
            {
                HandleTcpBandwidthProbeAck(senderId, reader);
                return;
            }

            OnPacketReceived?.Invoke(senderId, pktType, reader);
        }

        private void InitializeDirectSidecar(bool isHost)
        {
            DisposeDirectSidecar();
            try
            {
                _direct = new DirectFastPathManager(isHost);
                _direct.SetLocalPlayerId(LocalPlayerId);
                _direct.LocalCandidatesUpdated = (cands, token) =>
                    _mainThreadActions.Enqueue(() => BroadcastDirectCandidatesOverTcp(cands, token));
                _direct.PeerDirectCutoverNeeded = (peerId, _) =>
                    _mainThreadActions.Enqueue(() => SendDirectCutoverOverTcp(peerId));
                _direct.PeerFallbackTriggered = (peerId, msgs) =>
                    _mainThreadActions.Enqueue(() => SendFallbackBatchOverTcp(peerId, msgs));
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LocalTcpLoopbackTransport] DirectFastPath sidecar init skipped (TCP remains active): {ex.Message}");
                _direct = null;
            }
        }

        private void DisposeDirectSidecar()
        {
            _nextDirectRetryTs = 0;
            while (_mainThreadActions.TryDequeue(out _)) { }
            try { _direct?.Dispose(); } catch { }
            _direct = null;
        }

        private void PumpDirectSidecarRetry()
        {
            if (_direct == null || !IsActive || _clients.Count == 0) return;
            if (!_direct.HasUnverifiedPeers()) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;
            if (_nextDirectRetryTs != 0 && (nowTs - _nextDirectRetryTs) * swToMs < 3500.0)
                return;
            _nextDirectRetryTs = nowTs;
            _direct.RefreshExternalCandidatesAsync();
            var cands = _direct.GetLocalCandidatesSnapshot();
            if (cands != null && cands.Count > 0)
            {
                for (int i = 0; i < _clients.Count; i++)
                {
                    byte pid = _clients[i].PeerId;
                    if (!_direct.IsPeerDirectActive(pid))
                        SendDirectCandidatesPayloadOverTcp(pid, cands, _direct.SessionToken);
                }
            }
        }

        private void SendDirectCandidatesOverTcp(byte targetPlayerId)
        {
            if (_direct == null || targetPlayerId == 0) return;
            var cands = _direct.GetLocalCandidatesSnapshot();
            SendDirectCandidatesPayloadOverTcp(targetPlayerId, cands, _direct.SessionToken);
        }

        private void BroadcastDirectCandidatesOverTcp(IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (!IsActive || _direct == null || cands == null || cands.Count == 0) return;
            if (IsHost)
            {
                for (int i = 0; i < _clients.Count; i++)
                    SendDirectCandidatesPayloadOverTcp(_clients[i].PeerId, cands, token);
            }
            else if (LocalPlayerId != 0)
            {
                SendDirectCandidatesPayloadOverTcp(1, cands, token);
            }
        }

        private void SendDirectCandidatesPayloadOverTcp(byte targetPlayerId, IReadOnlyList<DirectEndpointCandidate> cands, ulong token)
        {
            if (cands == null || cands.Count == 0) return;
            SendToPeer(targetPlayerId, SendChannel.ReliableCommand, PacketType.DirectEndpointExchange, w =>
            {
                w.Write(token);
                int maxCount = Math.Min(cands.Count, 24);
                w.Write((byte)maxCount);
                for (int i = 0; i < maxCount; i++)
                {
                    var c = cands[i];
                    byte[] ipBytes = c.Address.GetAddressBytes();
                    w.Write((byte)c.Kind);
                    w.Write((byte)ipBytes.Length);
                    w.Write(ipBytes);
                    w.Write((ushort)c.Port);
                }
            });
        }

        private void HandleDirectEndpointExchangeOverTcp(byte senderId, BinaryReader reader)
        {
            if (_direct == null || senderId == 0) return;
            ulong token = reader.ReadUInt64();
            byte count = reader.ReadByte();
            var list = new List<DirectEndpointCandidate>(count);
            for (int i = 0; i < count; i++)
            {
                var kind = (DirectCandidateKind)reader.ReadByte();
                byte ipLen = reader.ReadByte();
                byte[] ipBytes = reader.ReadBytes(ipLen);
                ushort port = reader.ReadUInt16();
                if (ipBytes.Length == 4 || ipBytes.Length == 16)
                {
                    list.Add(new DirectEndpointCandidate
                    {
                        Kind = kind,
                        Address = new IPAddress(ipBytes),
                        Port = port
                    });
                }
            }
            _direct.SetRemotePeerCandidates(senderId, token, list);
        }

        private void SendDirectCutoverOverTcp(byte peerId)
        {
            if (!IsActive || _direct == null || peerId == 0 || _direct.IsPeerDirectActive(peerId)) return;
            _direct.GetTxNextSeqs(peerId, out uint cmdNextSeq, out uint bulkNextSeq);
            SendToPeer(peerId, SendChannel.ReliableCommand, PacketType.DirectCutoverSync, w =>
            {
                w.Write((byte)0);
                w.Write(cmdNextSeq);
                w.Write(bulkNextSeq);
            });
        }

        private void HandleDirectCutoverSyncOverTcp(byte senderId, BinaryReader reader)
        {
            if (senderId == 0 || _direct == null) return;
            byte phase = reader.ReadByte();
            if (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
            {
                uint remoteCmdNextSeq = reader.ReadUInt32();
                uint remoteBulkNextSeq = reader.ReadUInt32();
                _direct.SyncRxExpectedSeq(senderId, remoteCmdNextSeq, remoteBulkNextSeq);
            }
            if (phase == 0)
            {
                _direct.GetTxNextSeqs(senderId, out uint cmdNextSeq, out uint bulkNextSeq);
                SendToPeer(senderId, SendChannel.ReliableCommand, PacketType.DirectCutoverSync, w =>
                {
                    w.Write((byte)1);
                    w.Write(cmdNextSeq);
                    w.Write(bulkNextSeq);
                });
                return;
            }
            _direct.EnableDirectTxAfterBarrier(senderId, true);
        }

        private void SendFallbackBatchOverTcp(byte peerId, List<DirectFastPathManager.FallbackMessage> msgs)
        {
            if (!IsActive || msgs == null || msgs.Count == 0) return;
            uint cmdNextSeq = 1;
            uint bulkNextSeq = 1;
            _direct?.GetTxNextSeqs(peerId, out cmdNextSeq, out bulkNextSeq);

            int idx = 0;
            while (idx < msgs.Count)
            {
                int batchStart = idx;
                int batchBytes = 0;
                while (idx < msgs.Count)
                {
                    int entryBytes = 10 + (msgs[idx].Payload?.Length ?? 0);
                    if (idx > batchStart && batchBytes + entryBytes > MaxTcpFallbackBatchPayloadBytes)
                        break;
                    batchBytes += entryBytes;
                    idx++;
                }

                int batchCount = idx - batchStart;
                SendToPeer(peerId, SendChannel.ReliableOrdered, PacketType.DirectFallbackBatch, w =>
                {
                    w.Write(cmdNextSeq);
                    w.Write(bulkNextSeq);
                    w.Write((ushort)batchCount);
                    for (int i = batchStart; i < idx; i++)
                    {
                        var m = msgs[i];
                        w.Write(m.MsgId);
                        w.Write((byte)m.Channel);
                        w.Write((byte)m.Type);
                        byte[] payload = m.Payload ?? Array.Empty<byte>();
                        w.Write(payload.Length);
                        if (payload.Length > 0) w.Write(payload);
                    }
                });
            }
        }

        private void HandleDirectFallbackBatchOverTcp(byte senderId, BinaryReader reader)
        {
            uint remoteCmdNextSeq = reader.ReadUInt32();
            uint remoteBulkNextSeq = reader.ReadUInt32();
            _direct?.SyncRxExpectedSeq(senderId, remoteCmdNextSeq, remoteBulkNextSeq);

            ushort count = reader.ReadUInt16();
            for (int i = 0; i < count; i++)
            {
                uint msgId = reader.ReadUInt32();
                var channel = (SendChannel)reader.ReadByte();
                var innerType = (PacketType)reader.ReadByte();
                int len = reader.ReadInt32();
                byte[] payload = len > 0 ? reader.ReadBytes(len) : Array.Empty<byte>();

                if (_direct != null && _direct.WasMessageDeliveredViaDirect(senderId, channel, msgId))
                    continue;

                using (var ms = new MemoryStream(payload, false))
                using (var innerReader = new BinaryReader(ms))
                {
                    OnPacketReceived?.Invoke(senderId, innerType, innerReader);
                }
            }
        }

        private void PumpTcpBandwidthProbes()
        {
            if (!IsActive || !IsHost || !ShouldEnableDirectSidecar || _clients.Count == 0) return;
            long nowTs = Stopwatch.GetTimestamp();
            double swToMs = 1000.0 / Stopwatch.Frequency;

            for (int c = 0; c < _clients.Count; c++)
            {
                var worker = _clients[c];
                byte pid = worker.PeerId;
                if (worker.PendingBulkBytes > 0) continue;
                if (_direct != null && _direct.TryGetPeerBulkPendingBytes(pid, out long dp) && dp > 0) continue;

                if (!_tcpPeerBw.TryGetValue(pid, out var st))
                {
                    st = new TcpPeerBwState { ConnectedTs = nowTs };
                    _tcpPeerBw[pid] = st;
                }

                double sinceConnectMs = (nowTs - st.ConnectedTs) * swToMs;
                if (sinceConnectMs < 900.0) continue;

                double sinceLastProbeMs = st.LastProbeSentTs > 0 ? (nowTs - st.LastProbeSentTs) * swToMs : double.MaxValue;
                bool needsWarmup = !st.WarmupDone && sinceLastProbeMs >= 4000.0;
                bool needsBurst = st.WarmupDone && st.MeasuredBulkKbps == 0 && sinceLastProbeMs >= 6000.0;
                bool needsRefresh = st.MeasuredBulkKbps > 0 && sinceLastProbeMs >= 90000.0;
                if (!needsWarmup && !needsBurst && !needsRefresh) continue;

                st.LastProbeSentTs = nowTs;
                ushort probeId = st.NextProbeId++;
                if (probeId == 0) probeId = st.NextProbeId++;

                if (!st.WarmupDone)
                {
                    long startTs = Stopwatch.GetTimestamp();
                    byte[] frame = BuildFrame(LocalPlayerId, PacketType.BandwidthProbeChunk, w =>
                    {
                        w.Write(probeId);
                        w.Write((byte)0);
                        w.Write((byte)1);
                        w.Write(startTs);
                        w.Write((ushort)0);
                    });
                    worker.Enqueue(SendChannel.ReliableOrdered, frame);
                }
                else
                {
                    long startTs = Stopwatch.GetTimestamp();
                    for (int i = 0; i < TcpBwProbeChunks; i++)
                    {
                        byte idx = (byte)i;
                        byte[] frame = BuildFrame(LocalPlayerId, PacketType.BandwidthProbeChunk, w =>
                        {
                            w.Write(probeId);
                            w.Write(idx);
                            w.Write((byte)TcpBwProbeChunks);
                            w.Write(startTs);
                            w.Write((ushort)TcpBwProbePadBytes);
                            w.Write(SharedTcpProbePad, 0, TcpBwProbePadBytes);
                        });
                        worker.Enqueue(SendChannel.ReliableOrdered, frame);
                    }
                }
                break;
            }
        }

        private void HandleTcpBandwidthProbeChunk(byte senderId, BinaryReader reader)
        {
            if (reader.BaseStream.Length - reader.BaseStream.Position < 14) return;
            ushort probeId = reader.ReadUInt16();
            byte idx = reader.ReadByte();
            byte total = reader.ReadByte();
            long senderStartTs = reader.ReadInt64();
            ushort padLen = reader.ReadUInt16();
            int chunkWireBytes = 14 + padLen;
            if (padLen > 0 && reader.BaseStream.Position + padLen <= reader.BaseStream.Length)
                reader.BaseStream.Seek(padLen, SeekOrigin.Current);

            long nowTs = Stopwatch.GetTimestamp();
            byte peerKey = senderId != 0 ? senderId : (byte)1;
            if (!_tcpPeerBw.TryGetValue(peerKey, out var st))
            {
                st = new TcpPeerBwState { ConnectedTs = nowTs };
                _tcpPeerBw[peerKey] = st;
            }

            if (st.RxProbeId != probeId || idx == 0)
            {
                st.RxProbeId = probeId;
                st.RxFirstTs = nowTs;
                st.RxLastTs = nowTs;
                st.RxTotalBytes = chunkWireBytes;
            }
            else
            {
                st.RxLastTs = nowTs;
                st.RxTotalBytes += chunkWireBytes;
            }

            if (idx + 1 >= total)
            {
                long recvSpanUs = (long)((st.RxLastTs - st.RxFirstTs) * 1000000.0 / Stopwatch.Frequency);
                int rxBytes = st.RxTotalBytes;
                SendToPeer(1, SendChannel.ReliableCommand, PacketType.BandwidthProbeAck, w =>
                {
                    w.Write(probeId);
                    w.Write(total);
                    w.Write(rxBytes);
                    w.Write(recvSpanUs);
                    w.Write(senderStartTs);
                });
            }
        }

        private void HandleTcpBandwidthProbeAck(byte senderId, BinaryReader reader)
        {
            if (!IsHost || senderId == 0) return;
            if (reader.BaseStream.Length - reader.BaseStream.Position < 23) return;
            ushort probeId = reader.ReadUInt16();
            byte total = reader.ReadByte();
            int rxBytes = reader.ReadInt32();
            long recvSpanUs = reader.ReadInt64();
            long senderStartTs = reader.ReadInt64();

            long nowTs = Stopwatch.GetTimestamp();
            double roundTripMs = Math.Max(0.5, (nowTs - senderStartTs) * 1000.0 / Stopwatch.Frequency);
            if (!_tcpPeerBw.TryGetValue(senderId, out var st))
            {
                st = new TcpPeerBwState { ConnectedTs = nowTs };
                _tcpPeerBw[senderId] = st;
            }

            if (total <= 1 || rxBytes < 1024)
            {
                st.BaseRttMs = st.BaseRttMs <= 0.0 ? roundTripMs : Math.Min(st.BaseRttMs, roundTripMs);
                st.WarmupDone = true;
                st.LastProbeSentTs = 0;
                return;
            }

            double baseRtt = st.BaseRttMs > 0.0 ? st.BaseRttMs : 20.0;
            double recvSpanMs = Math.Max(0.4, recvSpanUs / 1000.0);
            double rttSubMs = Math.Max(0.6, roundTripMs - baseRtt * 0.90);
            double effectiveMs = Math.Max(recvSpanMs, rttSubMs);
            uint kbps = (uint)Math.Max(16.0, Math.Min(500000.0, (rxBytes / 1024.0) / (effectiveMs / 1000.0)));

            st.MeasuredBulkKbps = st.MeasuredBulkKbps == 0
                ? kbps
                : (uint)(st.MeasuredBulkKbps * 0.4 + kbps * 0.6);

            ResolvePeerBulkRoute(senderId, out bool useSidecar, out string bestBulk, out uint bestKbps);
            ModLogger.Info($"[LocalTcpLoopbackTransport] Idle TCP BW probe P{senderId}: {st.MeasuredBulkKbps:N0} KB/s (baseRtt={baseRtt:F1}ms, xfer={effectiveMs:F1}ms) -> SelectedBulkPath=\"{bestBulk}\" ({bestKbps:N0} KB/s, useDirectSidecar={useSidecar})");
        }

        public void SyncPeers(IEnumerable<PeerInfo> peers)
        {
            _peers.Clear();
            if (peers == null) return;
            foreach (var p in peers)
            {
                if (p == null) continue;
                _peers.Add(new PeerInfo
                {
                    PlayerId = p.PlayerId,
                    FactionSlot = p.EffectiveFactionSlot,
                    PlayerName = p.PlayerName ?? string.Empty,
                    SteamId64 = p.SteamId64,
                    IsReady = p.IsReady,
                    IsLocalOrPrivateLan = p.IsLocalOrPrivateLan
                });
            }
        }

        internal static byte[] BuildFrame(byte senderId, PacketType type, Action<BinaryWriter> writePayload)
        {
            using (var payloadMs = new MemoryStream())
            using (var payloadWriter = new BinaryWriter(payloadMs))
            {
                writePayload?.Invoke(payloadWriter);
                payloadWriter.Flush();
                byte[] payloadBytes = payloadMs.ToArray();

                using (var frameMs = new MemoryStream(8 + payloadBytes.Length))
                using (var frameWriter = new BinaryWriter(frameMs))
                {
                    frameWriter.Write((byte)0x54); // 'T'
                    frameWriter.Write((byte)0x42); // 'B'
                    frameWriter.Write((byte)type);
                    frameWriter.Write(senderId);
                    frameWriter.Write(payloadBytes.Length);
                    frameWriter.Write(payloadBytes);
                    frameWriter.Flush();
                    return frameMs.ToArray();
                }
            }
        }

        private static void TryWriteFrame(NetworkStream stream, byte[] frame)
        {
            try
            {
                stream.Write(frame, 0, frame.Length);
                stream.Flush();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            IsActive = false;
            DisposeDirectSidecar();
            _tcpPeerBw.Clear();
            _pinnedSnapshotUseSidecar.Clear();
            try { _listener?.Stop(); } catch { }
            _listener = null;

            foreach (var p in _pendingAccepts)
            {
                try { p.Stream?.Close(); p.Client?.Close(); } catch { }
            }
            _pendingAccepts.Clear();

            foreach (var c in _clients)
            {
                try { c.Dispose(); } catch { }
            }
            _clients.Clear();

            try { _hostSendWorker?.Dispose(); } catch { }
            _hostSendWorker = null;
            try { _streamToHost?.Close(); _clientToHost?.Close(); } catch { }
            _streamToHost = null;
            _clientToHost = null;
        }
    }
}
