using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LanSync
{
    public class DiscoveryService : IDisposable
    {
        public const int DiscoveryPort = 45777;
        private readonly string _instanceId;
        private readonly string _machineName;
        private readonly int _httpPort;
        private readonly ConcurrentDictionary<string, PeerInfo> _peers = new ConcurrentDictionary<string, PeerInfo>();
        private volatile bool _running;
        private Thread _listenThread;
        private Thread _broadcastThread;
        private UdpClient _listener;

        public DiscoveryService(string instanceId, string machineName, int httpPort)
        {
            _instanceId = instanceId;
            _machineName = machineName;
            _httpPort = httpPort;
        }

        public static List<string> GetLocalIPv4Addresses()
        {
            var ips = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var props = ni.GetIPProperties();
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = ua.Address.ToString();
                            if (!ip.StartsWith("169.254.") && !ips.Contains(ip))
                                ips.Add(ip);
                        }
                    }
                }
            }
            catch { }
            if (ips.Count == 0) ips.Add("127.0.0.1");
            return ips;
        }

        public void Start()
        {
            _running = true;

            _listenThread = new Thread(ListenLoop) { IsBackground = true, Name = "LanDiscoveryListen" };
            _listenThread.Start();

            _broadcastThread = new Thread(BroadcastLoop) { IsBackground = true, Name = "LanDiscoveryBroadcast" };
            _broadcastThread.Start();
        }

        private void ListenLoop()
        {
            try
            {
                _listener = new UdpClient();
                _listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                _listener.EnableBroadcast = true;

                while (_running)
                {
                    try
                    {
                        var remote = new IPEndPoint(IPAddress.Any, 0);
                        byte[] data = _listener.Receive(ref remote);
                        string msg = Encoding.UTF8.GetString(data);
                        if (!msg.StartsWith("LANSYNC|")) continue;

                        // Format: LANSYNC|id|name|port|version
                        var parts = msg.Split('|');
                        if (parts.Length < 4) continue;
                        string id = parts[1];
                        string name = parts[2];
                        int port;
                        if (!int.TryParse(parts[3], out port)) continue;
                        string version = parts.Length > 4 ? parts[4] : "1.0";

                        if (id == _instanceId) continue;

                        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        string ip = remote.Address.ToString();
                        string key = id;

                        _peers[key] = new PeerInfo
                        {
                            Id = id,
                            Name = name,
                            Ip = ip,
                            Port = port,
                            Version = version,
                            LastSeenMs = now,
                            IsSelf = false
                        };
                    }
                    catch (SocketException)
                    {
                        if (!_running) break;
                        Thread.Sleep(500);
                    }
                    catch
                    {
                        if (!_running) break;
                    }
                }
            }
            catch
            {
                // Discovery port unavailable; manual IP still works
            }
        }

        private void BroadcastLoop()
        {
            string payload = "LANSYNC|" + _instanceId + "|" + _machineName.Replace("|", "_") + "|" + _httpPort + "|1.0";
            byte[] bytes = Encoding.UTF8.GetBytes(payload);

            while (_running)
            {
                try
                {
                    // Send global + directed broadcast bound to EACH active IPv4 interface
                    // (critical on Windows machines with Tailscale / VPN / WSL adapters)
                    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (ni.OperationalStatus != OperationalStatus.Up) continue;
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                            string ipStr = ua.Address.ToString();
                            if (ipStr.StartsWith("169.254.")) continue;

                            try
                            {
                                using (var sender = new UdpClient(new IPEndPoint(ua.Address, 0)))
                                {
                                    sender.EnableBroadcast = true;
                                    try
                                    {
                                        sender.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
                                    }
                                    catch { }

                                    if (ua.IPv4Mask != null)
                                    {
                                        byte[] ipBytes = ua.Address.GetAddressBytes();
                                        byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                                        byte[] bcast = new byte[4];
                                        for (int i = 0; i < 4; i++)
                                            bcast[i] = (byte)(ipBytes[i] | ~maskBytes[i]);
                                        try
                                        {
                                            sender.Send(bytes, bytes.Length, new IPEndPoint(new IPAddress(bcast), DiscoveryPort));
                                        }
                                        catch { }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                // Prune peers not seen for > 15s
                long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 15000;
                foreach (var kv in _peers.ToArray())
                {
                    if (kv.Value.LastSeenMs < cutoff)
                    {
                        PeerInfo removed;
                        _peers.TryRemove(kv.Key, out removed);
                    }
                }

                for (int i = 0; i < 30 && _running; i++)
                    Thread.Sleep(100);
            }
        }

        public List<PeerInfo> GetDiscoveredPeers()
        {
            long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 15000;
            return _peers.Values
                .Where(p => p.LastSeenMs >= cutoff)
                .OrderBy(p => p.Name)
                .ToList();
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Close(); } catch { }
        }
    }
}
