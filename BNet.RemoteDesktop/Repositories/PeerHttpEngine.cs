using BNet.RemoteDesktop.Controllers;
using BNet.RemoteDesktop.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace BNet.RemoteDesktop.Repositories
{
    public class PeerHttpEngine : IDisposable
    {
        public const int DefaultTcpPort = 7891;
        public readonly int ListenerPort;
        public PeerInfo MyInfo { get; private set; }
        public PeerInfo PeerInfo { get; private set; }
        public string LastError { get; private set; }

        private TcpListener _tcpListener;
        private TcpClient _client;
        private Stream _netStream;
        private CancellationTokenSource _cts = new CancellationTokenSource();

        private volatile int _selectedScreenIndex = 0;
        private bool _hosting;
        private bool _viewing;
        private long _jpegQuality = 65L;
        private double _imageScale = 1.00;
        private double _smoothedAckMs = 40.0;
        private int _goodAckStreak = 0;
        private int _badAckStreak = 0;

        private const int ActiveDelayMs = 10;

        // ---- Frame flow control (keeps the picture from lagging/freezing on slow links such as Tailscale Funnel) ----
        private const int MaxFramesInFlight = 3;
        private const int AckWaitTimeoutMs = 1500;
        private int _framesInFlight;
        private volatile bool _peerSendsAcks;

        // ---- Smooth streaming: tile updates + adaptive quality & resolution ----
        private const int IdleDelayMs = 20;
        private const long MinJpegQuality = 25L;
        private const long MaxJpegQuality = 70L;

        // ---- LAN mode: same-network peers keep full resolution and high JPEG quality (sharp text) ----
        private const long LanMinJpegQuality = 75L;
        private const long LanMaxJpegQuality = 92L;
        private volatile bool _lanPeer;
        private volatile bool _needKeyframe = true;
        private readonly ConcurrentQueue<long> _sentTicks = new ConcurrentQueue<long>();
        private double _baseAckMs = 100000;
        private Bitmap _canvas;
        private readonly object _canvasLock = new object();

        /// <summary>Viewer side: raised with a private copy of the up-to-date remote screen (the receiver owns and disposes it).</summary>
        public event Action<Bitmap> FrameImageReceived;

        // ---- Non-blocking input sending (the UI thread must never wait on the network) ----
        private const long MinMouseMoveIntervalMs = 16;
        private readonly object _inputLock = new object();
        private readonly LinkedList<RemoteInputEvent> _inputQueue = new LinkedList<RemoteInputEvent>();
        private readonly AutoResetEvent _inputSignal = new AutoResetEvent(false);
        private Thread _inputThread;
        private long _lastMouseMoveSentTicks = 0;

        // ---- File streaming tuning ----
        private const int FileChunkSize = 80 * 1024;

        private readonly SynchronizationContext _ui;

        // ---- Clipboard sync (files + text, both directions) ----
        private const int MaxClipboardTextBytes = 16 * 1024 * 1024;
        private volatile bool _stopping;
        private volatile bool _clipBaseline;
        private volatile bool _forceClipboardSend;
        private string _lastFileSig = "";
        private string _lastTextSig = "";

        // ---- Virtual file clipboard (RDP-style: announce list, stream bytes on paste) ----
        private const int FileChunksPerYield = 8;
        private const int StreamReadTimeoutSec = 60;

        private sealed class OfferEntry
        {
            public string Rel;
            public string Abs;
            public long Size;
            public bool IsDir;
            public long WriteTime;
        }

        private sealed class PendingRead
        {
            public long StartOffset;
            public byte[] Data;
            public int Received;
            public volatile bool Error;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private readonly object _offerLock = new object();
        private readonly Dictionary<int, List<OfferEntry>> _offers = new Dictionary<int, List<OfferEntry>>();
        private readonly Queue<int> _offerOrder = new Queue<int>();
        private int _announceCounter;
        private readonly ConcurrentDictionary<int, PendingRead> _pending = new ConcurrentDictionary<int, PendingRead>();
        private int _reqCounter;

        private readonly object _clipStaLock = new object();
        private System.Windows.Forms.Control _clipInvoker;
        private ComTypes.IDataObject _virtualClipObject;

        public bool AutoSyncClipboard { get; set; } = true;

        public event Action<byte[]> FrameReceived;
        public event Action<PeerInfo> PeerConnected;
        public event Action PeerDisconnected;

        public PeerHttpEngine(int port)
        {
            ListenerPort = port > 0 ? port : DefaultTcpPort;
            _ui = SynchronizationContext.Current;
            var clipThread = new Thread(ClipboardWatchLoop) { IsBackground = true, Name = "ClipboardWatch" };
            clipThread.SetApartmentState(ApartmentState.STA);
            clipThread.Start();
            MyInfo = new PeerInfo
            {
                MachineName = Environment.MachineName,
                AccountName = Environment.UserName,
                OSVersion = Environment.OSVersion.VersionString,
                Architecture = Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit",
                ListenerPort = ListenerPort
            };
        }

        public void Start()
        {
            try
            {
                _tcpListener = new TcpListener(IPAddress.Any, ListenerPort);
                _tcpListener.Start();
                Task.Run(AcceptTcpLoop);
            }
            catch (Exception ex)
            {
                MessageBox.Show("TCP Listener start error: " + ex.Message);
            }
        }

        public void Stop()
        {
            _stopping = true;
            try { _clipInvoker?.BeginInvoke(new Action(Application.ExitThread)); } catch { }
            _cts.Cancel();
            StopHosting();
            StopViewing();
            try { _tcpListener?.Stop(); } catch { }
            try { _client?.Close(); } catch { }
            lock (_canvasLock)
            {
                _canvas?.Dispose();
                _canvas = null;
            }
            _cts.Dispose();
        }

        public void Dispose() => Stop();

        private static void SendPacket(Stream stream, byte[] packet)
        {
            if (stream == null || packet == null || packet.Length == 0) return;
            lock (stream)
            {
                stream.Write(packet, 0, packet.Length);
                stream.Flush();
            }
        }

        private async Task AcceptTcpLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var tcpClient = await _tcpListener.AcceptTcpClientAsync();

                    // A previous connection that is already dead must not block a new one.
                    if (_client != null && !_client.Connected)
                    {
                        TriggerDisconnect();
                    }

                    if (_client != null)
                    {
                        tcpClient.Close();
                        continue;
                    }

                    _client = tcpClient;
                    _client.NoDelay = true;
                    try { _client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
                    _netStream = _client.GetStream();

                    Task.Run(() => HandleHostHandshakeAndReadLoop(_netStream));
                }
                catch { break; }
            }
        }

        private async Task HandleHostHandshakeAndReadLoop(Stream stream)
        {
            try
            {
                var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

                string peerInfoJson = reader.ReadString();
                PeerInfo = Json.Deserialize<PeerInfo>(peerInfoJson);

                string myInfoJson = Json.Serialize(MyInfo);
                writer.Write(myInfoJson);
                writer.Flush();

                _clipBaseline = true;
                Interlocked.Exchange(ref _framesInFlight, 0);
                _peerSendsAcks = false;
                _needKeyframe = true;
                _imageScale = 1.00;
                _smoothedAckMs = 40.0;
                _goodAckStreak = 0;
                _badAckStreak = 0;
                while (_sentTicks.TryDequeue(out _)) { }
                _lanPeer = IsLanPeer(_client);
                _jpegQuality = _lanPeer ? LanMaxJpegQuality : MaxJpegQuality;
                PeerConnected?.Invoke(PeerInfo);

                await StartPacketReadLoop(reader, stream);
            }
            catch
            {
                // Disconnected
            }
            finally
            {
                TriggerDisconnect();
            }
        }

        public async Task<bool> ConnectAsync(string peerIp, int peerPort)
        {
            try
            {
                string targetHost = (peerIp ?? "").Trim();
                if (string.IsNullOrEmpty(targetHost)) return false;

                if (targetHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    targetHost = targetHost.Substring(7);
                else if (targetHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    targetHost = targetHost.Substring(8);

                int slashIdx = targetHost.IndexOf('/');
                if (slashIdx >= 0) targetHost = targetHost.Substring(0, slashIdx);

                int colonIdx = targetHost.LastIndexOf(':');
                if (colonIdx > 0 && targetHost.IndexOf(':') == colonIdx && int.TryParse(targetHost.Substring(colonIdx + 1), out int parsedPort))
                {
                    targetHost = targetHost.Substring(0, colonIdx);
                    if (peerPort <= 0 || peerPort == 80) peerPort = parsedPort;
                }

                int targetPort = peerPort > 0 ? peerPort : DefaultTcpPort;

                _client = new TcpClient();
                _client.NoDelay = true;
                await _client.ConnectAsync(targetHost, targetPort);
                Stream connStream = _client.GetStream();

                bool useTls = targetHost.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                              && (targetPort == 443 || targetPort == 8443 || targetPort == 10000);
                if (useTls)
                {
                    var ssl = new SslStream(connStream, false);
                    await ssl.AuthenticateAsClientAsync(targetHost, null, SslProtocols.Tls12, true);
                    connStream = ssl;
                }
                _netStream = connStream;

                var reader = new BinaryReader(_netStream, Encoding.UTF8, leaveOpen: true);
                var writer = new BinaryWriter(_netStream, Encoding.UTF8, leaveOpen: true);

                string myInfoJson = Json.Serialize(MyInfo);
                writer.Write(myInfoJson);
                writer.Flush();

                string peerInfoJson = reader.ReadString();
                PeerInfo = Json.Deserialize<PeerInfo>(peerInfoJson);

                _clipBaseline = true;
                Interlocked.Exchange(ref _framesInFlight, 0);
                _peerSendsAcks = false;
                _needKeyframe = true;
                _imageScale = 1.00;
                _smoothedAckMs = 40.0;
                _goodAckStreak = 0;
                _badAckStreak = 0;
                while (_sentTicks.TryDequeue(out _)) { }
                _lanPeer = IsLanPeer(_client);
                _jpegQuality = _lanPeer ? LanMaxJpegQuality : MaxJpegQuality;
                PeerConnected?.Invoke(PeerInfo);

                Task.Run(() => StartPacketReadLoop(reader, _netStream));

                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + ": " + ex.Message;
                TriggerDisconnect();
                return false;
            }
        }

        private async Task StartPacketReadLoop(BinaryReader reader, Stream stream)
        {
            try
            {
                while (!_cts.IsCancellationRequested && _client != null && _client.Connected)
                {
                    byte packetType = reader.ReadByte();
                    if (packetType == 1)
                    {
                        int len = reader.ReadInt32();
                        if (len < 0 || len > 64 * 1024 * 1024) throw new InvalidDataException("Bad frame length");
                        byte[] frameData = reader.ReadBytes(len);
                        SendFrameAck(stream);
                        if (FrameImageReceived != null)
                        {
                            try { ApplyFullFrame(frameData); } catch { }
                        }
                        else
                        {
                            FrameReceived?.Invoke(frameData);
                        }
                    }
                    else if (packetType == 12)
                    {
                        int fw = reader.ReadInt32();
                        int fh = reader.ReadInt32();
                        int rx = reader.ReadInt32();
                        int ry = reader.ReadInt32();
                        int rw = reader.ReadInt32();
                        int rh = reader.ReadInt32();
                        int len = reader.ReadInt32();
                        if (len < 0 || len > 64 * 1024 * 1024) throw new InvalidDataException("Bad region length");
                        byte[] regionData = reader.ReadBytes(len);
                        SendFrameAck(stream);
                        try { ApplyRegion(fw, fh, rx, ry, rw, rh, regionData); } catch { }
                    }
                    else if (packetType == 13) // Tile batch packet: fw, fh, tileCount, [x, y, w, h, len, jpegBytes]...
                    {
                        int fw = reader.ReadInt32();
                        int fh = reader.ReadInt32();
                        int count = reader.ReadInt32();
                        if (count < 0 || count > 4096) throw new InvalidDataException("Bad tile count");

                        var tiles = new List<TileUpdate>(count);
                        for (int i = 0; i < count; i++)
                        {
                            int tx = reader.ReadInt32();
                            int ty = reader.ReadInt32();
                            int tw = reader.ReadInt32();
                            int th = reader.ReadInt32();
                            int tLen = reader.ReadInt32();
                            if (tLen < 0 || tLen > 16 * 1024 * 1024) throw new InvalidDataException("Bad tile length");
                            byte[] tBytes = reader.ReadBytes(tLen);
                            tiles.Add(new TileUpdate { X = tx, Y = ty, W = tw, H = th, Jpeg = tBytes });
                        }

                        SendFrameAck(stream);
                        try { ApplyTileBatch(fw, fh, tiles); } catch { }
                    }
                    else if (packetType == 2)
                    {
                        int len = reader.ReadInt32();
                        byte[] jsonBytes = reader.ReadBytes(len);
                        string json = Encoding.UTF8.GetString(jsonBytes);
                        var ev = Json.Deserialize<RemoteInputEvent>(json);
                        if (ev != null)
                        {
                            RemapToPhysical(ev);
                            InputInjector.Dispatch(ev);
                        }
                    }
                    else if (packetType == 6)
                    {
                        int len = reader.ReadInt32();
                        if (len < 0 || len > MaxClipboardTextBytes) throw new InvalidDataException("Bad clipboard text length");
                        byte[] textBytes = reader.ReadBytes(len);
                        ApplyRemoteText(Encoding.UTF8.GetString(textBytes));
                    }
                    else if (packetType == 8)
                    {
                        int len = reader.ReadInt32();
                        if (len < 0 || len > 256 * 1024 * 1024) throw new InvalidDataException("Bad file list length");
                        byte[] payload = reader.ReadBytes(len);
                        HandleFileListAnnounce(payload);
                    }
                    else if (packetType == 9)
                    {
                        int announceId = reader.ReadInt32();
                        int fileIndex = reader.ReadInt32();
                        long offset = reader.ReadInt64();
                        int length = reader.ReadInt32();
                        int reqId = reader.ReadInt32();
                        _ = Task.Run(() => ServeReadAsync(stream, announceId, fileIndex, offset, length, reqId));
                    }
                    else if (packetType == 10)
                    {
                        int reqId = reader.ReadInt32();
                        int status = reader.ReadInt32();
                        long offset = reader.ReadInt64();
                        int len = reader.ReadInt32();
                        bool last = reader.ReadByte() != 0;
                        if (len < 0 || len > 16 * 1024 * 1024) throw new InvalidDataException("Bad read response length");
                        byte[] data = len > 0 ? reader.ReadBytes(len) : new byte[0];
                        HandleReadResponse(reqId, status, offset, data, last);
                    }
                    else if (packetType == 11)
                    {
                        _peerSendsAcks = true;
                        if (Interlocked.Decrement(ref _framesInFlight) < 0)
                            Interlocked.Exchange(ref _framesInFlight, 0);
                        if (_sentTicks.TryDequeue(out long sentAt))
                        {
                            double ackMs = (System.Diagnostics.Stopwatch.GetTimestamp() - sentAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                            AdaptQualityAndScale(ackMs);
                        }
                    }
                    else if (packetType == 7)
                    {
                        _forceClipboardSend = true;
                    }
                }
            }
            catch
            {
                // Stream closed or error
            }
            finally
            {
                TriggerDisconnect();
            }
        }

        private void TriggerDisconnect()
        {
            if (_client == null) return;
            try { _client?.Close(); } catch { }
            _client = null;
            _netStream = null;
            foreach (var pr in _pending.Values) { pr.Error = true; pr.Done.Set(); }
            PeerDisconnected?.Invoke();
        }

        public async Task DisconnectAsync()
        {
            StopHosting();
            StopViewing();
            TriggerDisconnect();
            await Task.CompletedTask;
        }

        public void StartHosting()
        {
            if (_hosting) return;
            _hosting = true;
            Task.Run(() => HostCaptureLoop(_cts.Token));
        }

        public void StopHosting() => _hosting = false;

        private sealed class TileUpdate
        {
            public int X, Y, W, H;
            public byte[] Jpeg;
        }

        private async Task HostCaptureLoop(CancellationToken ct)
        {
            var compressor = new ImageCompressor();
            var tracker = new TileDirtyTracker();

            while (!ct.IsCancellationRequested && _hosting)
            {
                List<Bitmap> screens = null;
                try
                {
                    if (_netStream == null || _client == null || !_client.Connected)
                    {
                        await Task.Delay(100, ct);
                        continue;
                    }

                    if (_peerSendsAcks && Volatile.Read(ref _framesInFlight) >= MaxFramesInFlight)
                    {
                        int waited = 0;
                        while (_peerSendsAcks && Volatile.Read(ref _framesInFlight) >= MaxFramesInFlight
                               && waited < AckWaitTimeoutMs && _hosting)
                        {
                            await Task.Delay(2, ct);
                            waited += 2;
                        }
                        if (waited >= AckWaitTimeoutMs)
                        {
                            // Link stalled: drop stale bookkeeping together so counter and timestamps stay in sync.
                            while (_sentTicks.TryDequeue(out _)) { }
                            Interlocked.Exchange(ref _framesInFlight, 0);
                        }
                    }

                    screens = await ScreenCaptured.TakeScreenshot(false, _selectedScreenIndex).ConfigureAwait(false);
                    if (screens == null || screens.Count == 0 || screens[0] == null)
                    {
                        _needKeyframe = true;
                        await Task.Delay(30, ct);
                        continue;
                    }

                    Bitmap bmp = screens[0];
                    double activeScale = _imageScale;
                    long activeQuality = _jpegQuality;

                    if (_needKeyframe)
                    {
                        tracker.Reset();
                        _needKeyframe = false;
                    }

                    List<Rectangle> dirtyTiles;
                    int changeKind = tracker.DetectTiles(bmp, out dirtyTiles);
                    if (changeKind == 2)
                    {
                        await Task.Delay(IdleDelayMs, ct);
                        continue;
                    }

                    var sendStream = _netStream;
                    if (sendStream == null) continue;

                    byte[] packet;
                    if (changeKind == 0 || dirtyTiles == null || dirtyTiles.Count == 0 || activeScale < 0.999)
                    {
                        using (var ms = await compressor.CompressImage(bmp, activeQuality, activeScale).ConfigureAwait(false))
                        {
                            // Same wire format as before: [1][int length][jpeg bytes], built with a single copy.
                            int jpegLen = (int)ms.Length;
                            packet = new byte[5 + jpegLen];
                            packet[0] = 1;
                            Buffer.BlockCopy(BitConverter.GetBytes(jpegLen), 0, packet, 1, 4);
                            Buffer.BlockCopy(ms.GetBuffer(), 0, packet, 5, jpegLen);
                        }
                    }
                    else
                    {
                        var encodedTiles = new List<TileUpdate>(dirtyTiles.Count);
                        int totalPayloadBytes = 12;
                        foreach (var tile in dirtyTiles)
                        {
                            using (var part = bmp.Clone(tile, bmp.PixelFormat))
                            using (var ms = await compressor.CompressImage(part, activeQuality, 1.0).ConfigureAwait(false))
                            {
                                byte[] raw = ms.ToArray();
                                encodedTiles.Add(new TileUpdate
                                {
                                    X = tile.X,
                                    Y = tile.Y,
                                    W = tile.Width,
                                    H = tile.Height,
                                    Jpeg = raw
                                });
                                totalPayloadBytes += 20 + raw.Length;
                            }
                        }

                        using (var pktMs = new MemoryStream(totalPayloadBytes))
                        using (var writer = new BinaryWriter(pktMs, Encoding.UTF8, true))
                        {
                            writer.Write((byte)13);
                            writer.Write(bmp.Width);
                            writer.Write(bmp.Height);
                            writer.Write(encodedTiles.Count);
                            foreach (var t in encodedTiles)
                            {
                                writer.Write(t.X);
                                writer.Write(t.Y);
                                writer.Write(t.W);
                                writer.Write(t.H);
                                writer.Write(t.Jpeg.Length);
                                writer.Write(t.Jpeg);
                            }
                            writer.Flush();
                            packet = pktMs.ToArray();
                        }
                    }

                    // Register the frame BEFORE sending: on a fast LAN the ack can arrive before SendPacket returns,
                    // which previously leaked in-flight slots and desynchronised the ack timing.
                    _sentTicks.Enqueue(System.Diagnostics.Stopwatch.GetTimestamp());
                    Interlocked.Increment(ref _framesInFlight);
                    try
                    {
                        SendPacket(sendStream, packet);
                    }
                    catch
                    {
                        _sentTicks.TryDequeue(out _);
                        if (Interlocked.Decrement(ref _framesInFlight) < 0)
                            Interlocked.Exchange(ref _framesInFlight, 0);
                        throw;
                    }

                    await Task.Delay(ActiveDelayMs, ct);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(50, ct); }
                finally
                {
                    if (screens != null)
                        foreach (var b in screens)
                            try { b?.Dispose(); } catch { }
                }
            }
            tracker.Dispose();
        }

        private static bool IsLanPeer(TcpClient client)
        {
            try
            {
                var ip = (client?.Client?.RemoteEndPoint as IPEndPoint)?.Address;
                if (ip == null) return false;
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                if (IPAddress.IsLoopback(ip)) return true;

                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    byte[] b = ip.GetAddressBytes();
                    if (b[0] == 10) return true;                              // 10.0.0.0/8
                    if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
                    if (b[0] == 192 && b[1] == 168) return true;              // 192.168.0.0/16
                    if (b[0] == 169 && b[1] == 254) return true;              // link-local
                    return false;                                             // incl. Tailscale 100.64.0.0/10
                }

                if (ip.AddressFamily == AddressFamily.InterNetworkV6)
                    return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal;
            }
            catch { }
            return false;
        }

        private void AdaptQualityAndScale(double ackMs)
        {
            if (ackMs < _baseAckMs) _baseAckMs = ackMs;
            _baseAckMs += 0.2;

            _smoothedAckMs = (_smoothedAckMs * 0.75) + (ackMs * 0.25);

            // Very low, stable latency means a direct local path (e.g. Tailscale 100.x between two laptops on one LAN).
            if (!_lanPeer && _baseAckMs < 12.0 && _smoothedAckMs < 30.0)
            {
                _lanPeer = true;
                _imageScale = 1.00;
                _needKeyframe = true;
            }

            long q = _jpegQuality;
            if (ackMs > _baseAckMs + 120) q -= 5;
            else if (ackMs < _baseAckMs + 35) q += 2;
            long minQ = _lanPeer ? LanMinJpegQuality : MinJpegQuality;
            long maxQ = _lanPeer ? LanMaxJpegQuality : MaxJpegQuality;
            _jpegQuality = Math.Max(minQ, Math.Min(maxQ, q));

            if (_lanPeer)
            {
                // On a local network never shrink the picture; only quality may adapt a little.
                if (Math.Abs(_imageScale - 1.0) > 0.001)
                {
                    _imageScale = 1.00;
                    _needKeyframe = true;
                }
                return;
            }

            double oldScale = _imageScale;
            if (_smoothedAckMs > 260 || Volatile.Read(ref _framesInFlight) >= MaxFramesInFlight)
            {
                _badAckStreak++;
                _goodAckStreak = 0;
                if (_badAckStreak >= 3)
                {
                    _badAckStreak = 0;
                    if (_imageScale > 0.85) _imageScale = 0.85;
                    else if (_imageScale > 0.70) _imageScale = 0.70;
                    else if (_imageScale > 0.60) _imageScale = 0.60;
                }
            }
            else if (_smoothedAckMs < 110)
            {
                _goodAckStreak++;
                _badAckStreak = 0;
                if (_goodAckStreak >= 12)
                {
                    _goodAckStreak = 0;
                    if (_imageScale < 0.70) _imageScale = 0.70;
                    else if (_imageScale < 0.85) _imageScale = 0.85;
                    else if (_imageScale < 1.00) _imageScale = 1.00;
                }
            }
            else
            {
                _goodAckStreak = 0;
                _badAckStreak = 0;
            }

            if (Math.Abs(_imageScale - oldScale) > 0.001)
                _needKeyframe = true;
        }
        private static void SendFrameAck(Stream stream)
        {
            try
            {
                SendPacket(stream, new byte[] { 11 });
            }
            catch { }
        }

        private void ApplyFullFrame(byte[] jpeg)
        {
            using (var ms = new MemoryStream(jpeg, 0, jpeg.Length, false, true))
            using (var img = Image.FromStream(ms))
            {
                lock (_canvasLock)
                {
                    if (_canvas == null || _canvas.Width != img.Width || _canvas.Height != img.Height)
                    {
                        _canvas?.Dispose();
                        _canvas = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppPArgb);
                    }
                    using (var g = Graphics.FromImage(_canvas))
                    {
                        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                        g.DrawImage(img, new Rectangle(0, 0, img.Width, img.Height));
                    }
                }
            }
            PublishCanvas();
        }

        private void ApplyRegion(int fw, int fh, int x, int y, int w, int h, byte[] jpeg)
        {
            if (w <= 0 || h <= 0 || x < 0 || y < 0 || x + w > fw || y + h > fh) return;

            using (var ms = new MemoryStream(jpeg, 0, jpeg.Length, false, true))
            using (var img = Image.FromStream(ms))
            {
                lock (_canvasLock)
                {
                    if (_canvas == null || _canvas.Width != fw || _canvas.Height != fh) return;
                    using (var g = Graphics.FromImage(_canvas))
                    {
                        g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                        g.DrawImage(img, new Rectangle(x, y, w, h));
                    }
                }
            }
            PublishCanvas();
        }

        private void ApplyTileBatch(int fw, int fh, List<TileUpdate> tiles)
        {
            if (tiles == null || tiles.Count == 0) return;

            lock (_canvasLock)
            {
                if (_canvas == null || _canvas.Width != fw || _canvas.Height != fh) return;
                using (var g = Graphics.FromImage(_canvas))
                {
                    g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                    foreach (var t in tiles)
                    {
                        if (t.W <= 0 || t.H <= 0 || t.X < 0 || t.Y < 0 || t.X + t.W > fw || t.Y + t.H > fh) continue;
                        using (var ms = new MemoryStream(t.Jpeg, 0, t.Jpeg.Length, false, true))
                        using (var img = Image.FromStream(ms))
                        {
                            g.DrawImage(img, new Rectangle(t.X, t.Y, t.W, t.H));
                        }
                    }
                }
            }
            PublishCanvas();
        }

        private void PublishCanvas()
        {
            var handler = FrameImageReceived;
            if (handler == null) return;

            Bitmap copy = null;
            lock (_canvasLock)
            {
                if (_canvas != null)
                    copy = _canvas.Clone(new Rectangle(0, 0, _canvas.Width, _canvas.Height), _canvas.PixelFormat);
            }
            if (copy != null)
                handler(copy);
        }

        // Host side: detects changed 64x64 tiles instead of one large bounding box.
        private sealed class TileDirtyTracker : IDisposable
        {
            [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
            private static extern int memcmp(IntPtr a, IntPtr b, UIntPtr count);

            [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
            private static extern void CopyMemory(IntPtr dst, IntPtr src, UIntPtr count);

            private const int TileSize = 64;
            private const double FullFrameTileRatio = 0.55;

            private IntPtr _prev = IntPtr.Zero;
            private long _allocSize;
            private int _w, _h, _stride;

            public void Reset() { _w = 0; _h = 0; _stride = 0; }

            /// <returns>0 = send whole picture, 1 = send dirty tiles, 2 = nothing changed</returns>
            public int DetectTiles(Bitmap bmp, out List<Rectangle> dirtyTiles)
            {
                dirtyTiles = null;
                int w = bmp.Width, h = bmp.Height;
                BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int stride = bd.Stride;
                    if (stride <= 0) return 0;

                    long size = (long)stride * h;
                    bool needFull = _prev == IntPtr.Zero || w != _w || h != _h || stride != _stride;
                    if (needFull)
                    {
                        if (_allocSize != size)
                        {
                            if (_prev != IntPtr.Zero) Marshal.FreeHGlobal(_prev);
                            _prev = Marshal.AllocHGlobal(new IntPtr(size));
                            _allocSize = size;
                        }
                        CopyMemory(_prev, bd.Scan0, new UIntPtr((ulong)size));
                        _w = w; _h = h; _stride = stride;
                        return 0;
                    }

                    int cols = (w + TileSize - 1) / TileSize;
                    int rows = (h + TileSize - 1) / TileSize;
                    int totalTiles = cols * rows;
                    var changed = new List<Rectangle>();

                    for (int ty = 0; ty < rows; ty++)
                    {
                        int y0 = ty * TileSize;
                        int th = Math.Min(TileSize, h - y0);

                        for (int tx = 0; tx < cols; tx++)
                        {
                            int x0 = tx * TileSize;
                            int tw = Math.Min(TileSize, w - x0);
                            int spanBytes = tw * 4;

                            bool tileDiff = false;
                            for (int y = y0; y < y0 + th; y++)
                            {
                                IntPtr curRow = IntPtr.Add(bd.Scan0, y * stride + x0 * 4);
                                IntPtr oldRow = IntPtr.Add(_prev, y * stride + x0 * 4);
                                if (memcmp(curRow, oldRow, new UIntPtr((uint)spanBytes)) != 0)
                                {
                                    tileDiff = true;
                                    break;
                                }
                            }

                            if (tileDiff)
                            {
                                for (int y = y0; y < y0 + th; y++)
                                {
                                    IntPtr curRow = IntPtr.Add(bd.Scan0, y * stride + x0 * 4);
                                    IntPtr oldRow = IntPtr.Add(_prev, y * stride + x0 * 4);
                                    CopyMemory(oldRow, curRow, new UIntPtr((uint)spanBytes));
                                }
                                changed.Add(new Rectangle(x0, y0, tw, th));
                            }
                        }
                    }

                    if (changed.Count == 0) return 2;
                    if ((double)changed.Count / totalTiles > FullFrameTileRatio) return 0;

                    dirtyTiles = changed;
                    return 1;
                }
                finally
                {
                    bmp.UnlockBits(bd);
                }
            }

            public void Dispose()
            {
                if (_prev != IntPtr.Zero) { Marshal.FreeHGlobal(_prev); _prev = IntPtr.Zero; }
            }
        }

        public void SendInput(RemoteInputEvent e)
        {
            if (e == null || _netStream == null || _client == null || !_client.Connected) return;

            lock (_inputLock)
            {
                if (e.Type == "mousemove")
                {
                    long nowMs = Environment.TickCount & int.MaxValue;
                    if (nowMs - _lastMouseMoveSentTicks < MinMouseMoveIntervalMs &&
                        _inputQueue.Last != null &&
                        _inputQueue.Last.Value.Type == "mousemove")
                    {
                        _inputQueue.Last.Value = e;
                        return;
                    }

                    if (_inputQueue.Last != null && _inputQueue.Last.Value.Type == "mousemove")
                        _inputQueue.Last.Value = e;
                    else
                        _inputQueue.AddLast(e);
                }
                else
                {
                    _inputQueue.AddLast(e);
                }

                if (_inputThread == null)
                {
                    _inputThread = new Thread(InputSendLoop) { IsBackground = true, Name = "InputSender" };
                    _inputThread.Start();
                }
            }
            _inputSignal.Set();
        }

        private void InputSendLoop()
        {
            while (!_stopping)
            {
                _inputSignal.WaitOne(200);

                while (true)
                {
                    RemoteInputEvent e = null;
                    lock (_inputLock)
                    {
                        if (_inputQueue.First != null)
                        {
                            e = _inputQueue.First.Value;
                            _inputQueue.RemoveFirst();
                        }
                    }
                    if (e == null) break;

                    var stream = _netStream;
                    if (stream == null || _client == null || !_client.Connected) continue;
                    try
                    {
                        if (e.Type == "mousemove")
                            _lastMouseMoveSentTicks = Environment.TickCount & int.MaxValue;

                        string json = Json.Serialize(e);
                        byte[] data = Encoding.UTF8.GetBytes(json);

                        byte[] packet;
                        using (var ms = new MemoryStream(5 + data.Length))
                        using (var writer = new BinaryWriter(ms, Encoding.UTF8, true))
                        {
                            writer.Write((byte)2);
                            writer.Write(data.Length);
                            writer.Write(data);
                            writer.Flush();
                            packet = ms.ToArray();
                        }
                        SendPacket(stream, packet);
                    }
                    catch { }
                }
            }
        }

        public void StartViewing()
        {
            _viewing = true;
            _needKeyframe = true;
            PublishCanvas();
        }
        public void StopViewing() => _viewing = false;

        private static void RemapToPhysical(RemoteInputEvent ev)
        {
            if (ev.Type == "keydown" || ev.Type == "keyup" || ev.Type == "wheel") return;
            if (ev.FrameW <= 0 || ev.FrameH <= 0) return;

            var screens = Screen.AllScreens;
            int idx = Math.Max(0, Math.Min(screens.Length - 1, ev.ScreenIndex));
            Screen screen = screens[idx];

            int physW, physH, physX, physY;
            try
            {
                decimal sf = ScreenScale.scale(screen);
                physW = (int)(screen.Bounds.Width * sf / 100m);
                physH = (int)(screen.Bounds.Height * sf / 100m);
                physX = (int)(screen.Bounds.X * sf / 100m);
                physY = (int)(screen.Bounds.Y * sf / 100m);
            }
            catch
            {
                physW = screen.Bounds.Width;
                physH = screen.Bounds.Height;
                physX = screen.Bounds.X;
                physY = screen.Bounds.Y;
            }

            ev.X = physX + (int)Math.Round((double)ev.X / ev.FrameW * physW);
            ev.Y = physY + (int)Math.Round((double)ev.Y / ev.FrameH * physH);
        }

        public bool OfferFilesToPeer(System.Collections.Specialized.StringCollection paths)
        {
            if (paths == null || paths.Count == 0 || _netStream == null || _client == null || !_client.Connected)
                return false;

            var list = new string[paths.Count];
            paths.CopyTo(list, 0);
            AnnounceFiles(list);
            return true;
        }

        public async Task<bool> DeleteRemoteFileAsync(string remotePath) => await Task.FromResult(false);
        public async Task<FileListingResponse> BrowseRemoteAsync(string remotePath) => await Task.FromResult(new FileListingResponse());
        public async Task<string> UploadFileAsync(string localPath, string remoteDestFolder = null) => await Task.FromResult("");
        public async Task UploadFolderAsync(string localFolderPath, string remoteDestFolder = null) => await Task.CompletedTask;
        public async Task<string> DownloadFileAsync(string remoteFilePath, string localDestFolder = null) => await Task.FromResult("");
        public async Task<List<string>> GetRemoteScreenLabelsAsync() => await Task.FromResult(new List<string> { "Screen 1" });
        public async Task SelectScreenAsync(int screenIndex) { _selectedScreenIndex = screenIndex; _needKeyframe = true; await Task.CompletedTask; }

        public Task<bool> PushClipboardToHostAsync()
        {
            if (_netStream == null || _client == null || !_client.Connected) return Task.FromResult(false);
            _forceClipboardSend = true;
            return Task.FromResult(true);
        }

        public Task PullClipboardFromHostAsync()
        {
            var stream = _netStream;
            if (stream == null || _client == null || !_client.Connected) return Task.CompletedTask;
            try
            {
                SendPacket(stream, new byte[] { 7 });
            }
            catch { }
            return Task.CompletedTask;
        }

        // =====================================================================
        //  CLIPBOARD SYNC
        // =====================================================================

        private void ClipboardWatchLoop()
        {
            while (!_stopping)
            {
                try
                {
                    Thread.Sleep(300);

                    var client = _client;
                    if (client == null || !client.Connected || _netStream == null) continue;

                    bool force = _forceClipboardSend;
                    if (!force && !_clipBaseline && !AutoSyncClipboard) continue;

                    string[] files; string text;
                    try
                    {
                        ReadLocalClipboard(out files, out text);
                    }
                    catch
                    {
                        continue;
                    }
                    _forceClipboardSend = false;
                    string fileSig = files != null ? string.Join("|", files) : "";

                    if (_clipBaseline && !force)
                    {
                        _clipBaseline = false;
                        _lastFileSig = fileSig;
                        _lastTextSig = text ?? "";
                        continue;
                    }
                    _clipBaseline = false;

                    if (files != null)
                    {
                        if (!force && fileSig == _lastFileSig) continue;
                        _lastFileSig = fileSig;
                        _lastTextSig = "";
                        AnnounceFiles(files);
                    }
                    else if (!string.IsNullOrEmpty(text))
                    {
                        if (!force && text == _lastTextSig) continue;
                        if (SendClipboardText(text))
                        {
                            _lastTextSig = text;
                            _lastFileSig = "";
                        }
                        else if (force)
                        {
                            _forceClipboardSend = true;
                        }
                    }
                    else
                    {
                        _lastFileSig = "";
                        _lastTextSig = "";
                    }
                }
                catch
                {
                }
            }
        }

        private static void ReadLocalClipboard(out string[] files, out string text)
        {
            files = null;
            text = null;
            IDataObject data = Clipboard.GetDataObject();
            if (data == null) return;

            if (data.GetDataPresent(DataFormats.FileDrop))
            {
                files = data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length == 0) files = null;
            }
            if (files == null && data.GetDataPresent(DataFormats.UnicodeText))
                text = data.GetData(DataFormats.UnicodeText) as string;
        }

        private bool SendClipboardText(string text)
        {
            var stream = _netStream;
            if (stream == null || _client == null || !_client.Connected) return false;

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length > MaxClipboardTextBytes) return true;

            try
            {
                byte[] packet;
                using (var ms = new MemoryStream(5 + bytes.Length))
                using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
                {
                    w.Write((byte)6);
                    w.Write(bytes.Length);
                    w.Write(bytes);
                    w.Flush();
                    packet = ms.ToArray();
                }
                SendPacket(stream, packet);
                return true;
            }
            catch { return false; }
        }

        private void ApplyRemoteText(string text)
        {
            _lastTextSig = text;
            _lastFileSig = "";
            RunOnUi(() =>
            {
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true, 10, 50);
                        return;
                    }
                    catch { Thread.Sleep(100); }
                }
            });
        }

        // =====================================================================
        //  VIRTUAL FILE CLIPBOARD
        // =====================================================================

        private void AnnounceFiles(string[] paths)
        {
            var stream = _netStream;
            if (stream == null || paths == null || paths.Length == 0) return;

            Task.Run(() =>
            {
                try
                {
                    var entries = new List<OfferEntry>();
                    foreach (string path in paths)
                    {
                        if (File.Exists(path))
                        {
                            var fi = new FileInfo(path);
                            entries.Add(new OfferEntry { Rel = fi.Name, Abs = path, Size = fi.Length, WriteTime = fi.LastWriteTimeUtc.ToFileTimeUtc() });
                        }
                        else if (Directory.Exists(path))
                        {
                            var di = new DirectoryInfo(path);
                            CollectOffer(di, di.Name, entries);
                        }
                    }
                    if (entries.Count == 0) return;

                    int id = Interlocked.Increment(ref _announceCounter);
                    lock (_offerLock)
                    {
                        _offers[id] = entries;
                        _offerOrder.Enqueue(id);
                        while (_offerOrder.Count > 4) _offers.Remove(_offerOrder.Dequeue());
                    }

                    byte[] payload;
                    using (var ms = new MemoryStream())
                    using (var w = new BinaryWriter(ms, Encoding.UTF8))
                    {
                        w.Write(id);
                        w.Write(entries.Count);
                        foreach (var e in entries)
                        {
                            w.Write(e.Rel);
                            w.Write(e.Size);
                            w.Write(e.IsDir);
                            w.Write(e.WriteTime);
                        }
                        w.Flush();
                        payload = ms.ToArray();
                    }

                    byte[] packet;
                    using (var pktMs = new MemoryStream(5 + payload.Length))
                    using (var w = new BinaryWriter(pktMs, Encoding.UTF8, true))
                    {
                        w.Write((byte)8);
                        w.Write(payload.Length);
                        w.Write(payload);
                        w.Flush();
                        packet = pktMs.ToArray();
                    }
                    SendPacket(stream, packet);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine("AnnounceFiles error: " + ex.Message);
                }
            });
        }

        private static void CollectOffer(DirectoryInfo dir, string rel, List<OfferEntry> results)
        {
            try
            {
                results.Add(new OfferEntry { Rel = rel, Abs = dir.FullName, IsDir = true, WriteTime = dir.LastWriteTimeUtc.ToFileTimeUtc() });
                foreach (var f in dir.GetFiles())
                    results.Add(new OfferEntry { Rel = Path.Combine(rel, f.Name), Abs = f.FullName, Size = f.Length, WriteTime = f.LastWriteTimeUtc.ToFileTimeUtc() });
                foreach (var d in dir.GetDirectories())
                    CollectOffer(d, Path.Combine(rel, d.Name), results);
            }
            catch { }
        }

        private async Task ServeReadAsync(Stream stream, int announceId, int index, long offset, int length, int reqId)
        {
            OfferEntry entry = null;
            lock (_offerLock)
            {
                List<OfferEntry> list;
                if (_offers.TryGetValue(announceId, out list) && index >= 0 && index < list.Count) entry = list[index];
            }

            if (entry == null || entry.IsDir || offset < 0 || length < 0)
            {
                try { WriteReadResponse(stream, reqId, 1, offset, null, 0, true); } catch { }
                return;
            }

            try
            {
                using (var fs = new FileStream(entry.Abs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, false))
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    byte[] buf = new byte[FileChunkSize];
                    long pos = offset;
                    int remaining = length;
                    int burst = 0;

                    while (true)
                    {
                        int toRead = Math.Min(buf.Length, remaining);
                        int n = toRead > 0 ? fs.Read(buf, 0, toRead) : 0;
                        remaining -= n;
                        bool last = n < toRead || remaining <= 0;

                        WriteReadResponse(stream, reqId, 0, pos, buf, n, last);
                        pos += n;
                        if (last) break;

                        if (++burst % FileChunksPerYield == 0)
                            await Task.Delay(1).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                try { WriteReadResponse(stream, reqId, 1, offset, null, 0, true); } catch { }
            }
        }

        private static void WriteReadResponse(Stream stream, int reqId, int status, long offset, byte[] buf, int count, bool last)
        {
            byte[] packet;
            using (var ms = new MemoryStream(24 + (count > 0 ? count : 0)))
            using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write((byte)10);
                w.Write(reqId);
                w.Write(status);
                w.Write(offset);
                w.Write(count);
                w.Write((byte)(last ? 1 : 0));
                if (count > 0 && buf != null) w.Write(buf, 0, count);
                w.Flush();
                packet = ms.ToArray();
            }
            SendPacket(stream, packet);
        }

        private void HandleFileListAnnounce(byte[] payload)
        {
            int id;
            var list = new List<RemoteFileEntry>();
            using (var br = new BinaryReader(new MemoryStream(payload), Encoding.UTF8))
            {
                id = br.ReadInt32();
                int count = br.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    var e = new RemoteFileEntry();
                    e.RelativePath = br.ReadString();
                    e.Size = br.ReadInt64();
                    e.IsDirectory = br.ReadBoolean();
                    e.LastWriteFileTime = br.ReadInt64();
                    list.Add(e);
                }
            }

            var obj = new VirtualFileDataObject(this, id, list);
            RunOnClipboardSta(() =>
            {
                _virtualClipObject = obj;
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    if (ClipNative.OleSetClipboard(obj) == 0) return;
                    Thread.Sleep(50);
                }
            });
        }

        internal byte[] RequestRange(int announceId, int fileIndex, long offset, int length)
        {
            var stream = _netStream;
            if (stream == null || _client == null || !_client.Connected)
                throw new IOException("Not connected");

            var pr = new PendingRead { StartOffset = offset, Data = new byte[length] };
            int id = Interlocked.Increment(ref _reqCounter);
            _pending[id] = pr;
            try
            {
                byte[] packet;
                using (var ms = new MemoryStream(25))
                using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
                {
                    w.Write((byte)9);
                    w.Write(announceId);
                    w.Write(fileIndex);
                    w.Write(offset);
                    w.Write(length);
                    w.Write(id);
                    w.Flush();
                    packet = ms.ToArray();
                }
                SendPacket(stream, packet);

                if (!pr.Done.Wait(TimeSpan.FromSeconds(StreamReadTimeoutSec))) throw new TimeoutException("Remote read timed out");
                if (pr.Error) throw new IOException("Remote read failed");

                if (pr.Received == length) return pr.Data;
                var part = new byte[pr.Received];
                Buffer.BlockCopy(pr.Data, 0, part, 0, pr.Received);
                return part;
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        private void HandleReadResponse(int reqId, int status, long offset, byte[] data, bool last)
        {
            if (!_pending.TryGetValue(reqId, out PendingRead pr)) return;

            if (status != 0) { pr.Error = true; pr.Done.Set(); return; }

            long rel = offset - pr.StartOffset;
            if (rel >= 0 && rel + data.Length <= pr.Data.Length)
            {
                Buffer.BlockCopy(data, 0, pr.Data, (int)rel, data.Length);
                pr.Received += data.Length;
            }
            if (last) pr.Done.Set();
        }

        private void RunOnClipboardSta(Action action)
        {
            lock (_clipStaLock)
            {
                if (_clipInvoker == null)
                {
                    var ready = new ManualResetEventSlim(false);
                    var t = new Thread(() =>
                    {
                        ClipNative.OleInitialize(IntPtr.Zero);
                        _clipInvoker = new System.Windows.Forms.Control();
                        var handle = _clipInvoker.Handle;
                        ready.Set();
                        Application.Run();
                        ClipNative.OleUninitialize();
                    });
                    t.Name = "VirtualClipboardSta";
                    t.IsBackground = true;
                    t.SetApartmentState(ApartmentState.STA);
                    t.Start();
                    ready.Wait();
                }
            }
            try { _clipInvoker.BeginInvoke(action); } catch { }
        }

        private void RunOnUi(Action action)
        {
            if (_ui != null) { _ui.Post(_ => action(), null); return; }

            try
            {
                if (Application.OpenForms.Count > 0)
                {
                    Application.OpenForms[0].BeginInvoke(action);
                    return;
                }
            }
            catch { }

            var t = new Thread(() => action());
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }
    }
}