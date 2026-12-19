using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LanSync
{
    public class SimpleHttpServer : IDisposable
    {
        private const int BufferSize = 262144;
        private readonly int _port;
        private readonly string _instanceId;
        private readonly string _machineName;
        private readonly DiscoveryService _discovery;
        private readonly PeerClient _peerClient;
        private TcpListener _listener;
        private volatile bool _running;
        private Thread _acceptThread;
        private readonly byte[] _indexHtmlBytes;

        public SimpleHttpServer(int port, string instanceId, string machineName, DiscoveryService discovery, PeerClient peerClient)
        {
            _port = port;
            _instanceId = instanceId;
            _machineName = machineName;
            _discovery = discovery;
            _peerClient = peerClient;
            _indexHtmlBytes = LoadEmbeddedHtml();
        }

        private static byte[] LoadEmbeddedHtml()
        {
            var asm = Assembly.GetExecutingAssembly();
            foreach (var name in asm.GetManifestResourceNames())
            {
                if (name.EndsWith("index.html", StringComparison.OrdinalIgnoreCase))
                {
                    using (var s = asm.GetManifestResourceStream(name))
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        return ms.ToArray();
                    }
                }
            }
            return Encoding.UTF8.GetBytes("<html><body><h1>LanSync UI resource not found</h1></body></html>");
        }

        public void Start()
        {
            _listener = new TcpListener(IPAddress.Any, _port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start(64);
            _running = true;

            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "HttpAcceptLoop" };
            _acceptThread.Start();
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    client.NoDelay = true;
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch (SocketException)
                {
                    if (!_running) break;
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void HandleClient(object state)
        {
            var client = (TcpClient)state;
            try
            {
                client.ReceiveTimeout = 600000;
                client.SendTimeout = 600000;
                using (client)
                using (var ns = client.GetStream())
                {
                    // Read HTTP request header up to \r\n\r\n while preserving any buffered body bytes!
                    byte[] leftover;
                    string headerText = ReadHttpHeaders(ns, out leftover);
                    if (string.IsNullOrEmpty(headerText)) return;

                    string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;

                    string[] reqLine = lines[0].Split(' ');
                    if (reqLine.Length < 2) return;

                    string method = reqLine[0].ToUpperInvariant();
                    string rawTarget = reqLine[1];
                    string path;
                    Dictionary<string, string> query = ParseTarget(rawTarget, out path);

                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0)
                        {
                            string k = lines[i].Substring(0, colon).Trim();
                            string v = lines[i].Substring(colon + 1).Trim();
                            headers[k] = v;
                        }
                    }

                    long contentLength = 0;
                    string clVal;
                    if (headers.TryGetValue("Content-Length", out clVal))
                        long.TryParse(clVal, out contentLength);

                    // Handle Expect: 100-continue (HttpWebRequest sends this on PUT)
                    string expectVal;
                    if (headers.TryGetValue("Expect", out expectVal) &&
                        expectVal.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                        ns.Write(cont, 0, cont.Length);
                    }

                    // Route request
                    RouteRequest(ns, method, path, query, headers, contentLength, leftover);
                }
            }
            catch
            {
                // Client disconnected or malformed request
            }
        }

        private void RouteRequest(
            NetworkStream ns,
            string method,
            string path,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            long contentLength,
            byte[] leftover)
        {
            try
            {
                if (method == "OPTIONS")
                {
                    SendResponse(ns, 204, "No Content", "text/plain", new byte[0]);
                    return;
                }

                // UI Root
                if (method == "GET" && (path == "/" || path == "/index.html"))
                {
                    SendResponse(ns, 200, "OK", "text/html; charset=utf-8", _indexHtmlBytes);
                    return;
                }

                // === PEER-TO-PEER ENDPOINTS (called by remote peers over LAN) ===
                if (method == "GET" && path == "/api/peer/info")
                {
                    var info = new PeerInfo
                    {
                        Id = _instanceId,
                        Name = _machineName,
                        LocalIps = DiscoveryService.GetLocalIPv4Addresses(),
                        Port = _port,
                        UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Version = "1.0",
                        IsSelf = true
                    };
                    SendJson(ns, 200, info);
                    return;
                }

                if (method == "GET" && path == "/api/peer/browse")
                {
                    string browsePath = GetQuery(query, "path");
                    SendJson(ns, 200, FileScanner.BrowseDirectory(browsePath));
                    return;
                }

                if (method == "POST" && path == "/api/peer/mkdir")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    var dict = JsonHelper.Deserialize<Dictionary<string, string>>(body);
                    string targetDir = dict != null && dict.ContainsKey("path") ? dict["path"] : "";
                    if (string.IsNullOrWhiteSpace(targetDir))
                    {
                        SendJson(ns, 400, new { error = "Path is empty" });
                        return;
                    }
                    Directory.CreateDirectory(targetDir);
                    SendJson(ns, 200, new { ok = true, path = Path.GetFullPath(targetDir) });
                    return;
                }

                if (method == "POST" && path == "/api/peer/scan")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    var scanReq = JsonHelper.Deserialize<ScanRequest>(body);
                    var scanRes = FileScanner.ScanFolder(scanReq.RootPath, scanReq.IgnorePatterns, scanReq.ComputeHash);
                    SendJson(ns, 200, scanRes);
                    return;
                }

                if (method == "GET" && path == "/api/peer/file")
                {
                    HandlePeerFileDownload(ns, query);
                    return;
                }

                if (method == "PUT" && path == "/api/peer/file")
                {
                    HandlePeerFileUpload(ns, query, headers, contentLength, leftover);
                    return;
                }

                if (method == "DELETE" && path == "/api/peer/file")
                {
                    string root = GetQuery(query, "root");
                    string rel = GetQuery(query, "rel");
                    bool recycle = GetQuery(query, "recycle") == "1";
                    string full = FileScanner.ResolveSafePath(root, rel);
                    if (File.Exists(full))
                    {
                        var attrs = File.GetAttributes(full);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(full, attrs & ~FileAttributes.ReadOnly);
                        if (recycle) NativeDialogs.SendToRecycleBin(full);
                        if (File.Exists(full)) File.Delete(full);
                    }
                    SendJson(ns, 200, new { ok = true });
                    return;
                }

                // === LOCAL UI API ENDPOINTS ===
                if (method == "GET" && path == "/api/self")
                {
                    SendJson(ns, 200, new
                    {
                        id = _instanceId,
                        name = _machineName,
                        port = _port,
                        ips = DiscoveryService.GetLocalIPv4Addresses(),
                        defaultIgnores = FileScanner.DefaultIgnorePatterns
                    });
                    return;
                }

                if (method == "GET" && path == "/api/peers")
                {
                    SendJson(ns, 200, _discovery.GetDiscoveredPeers());
                    return;
                }

                if (method == "POST" && path == "/api/pick-folder")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    string initial = "";
                    try
                    {
                        var d = JsonHelper.Deserialize<Dictionary<string, string>>(body);
                        if (d != null && d.ContainsKey("initialPath")) initial = d["initialPath"];
                    }
                    catch { }
                    string picked = NativeDialogs.PickFolder(initial, "Select Local Folder to Sync");
                    SendJson(ns, 200, new { path = picked ?? "" });
                    return;
                }

                if (method == "GET" && path == "/api/remote/info")
                {
                    string peer = GetQuery(query, "peer");
                    long rtt;
                    long tBefore = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var info = _peerClient.GetRemoteInfo(peer, out rtt);
                    long tAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    long skew = info.UtcMs - ((tBefore + tAfter) / 2);
                    SendJson(ns, 200, new { info = info, rttMs = rtt, clockSkewMs = skew });
                    return;
                }

                if (method == "GET" && path == "/api/remote/browse")
                {
                    string peer = GetQuery(query, "peer");
                    string rpath = GetQuery(query, "path");
                    SendJson(ns, 200, _peerClient.BrowseRemote(peer, rpath));
                    return;
                }

                if (method == "POST" && path == "/api/remote/mkdir")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    var d = JsonHelper.Deserialize<Dictionary<string, string>>(body);
                    string peer = d["peer"];
                    string rpath = d["path"];
                    string respJson = _peerClient.CreateRemoteDir(peer, rpath);
                    SendResponse(ns, 200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(respJson));
                    return;
                }

                if (method == "POST" && path == "/api/compare")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    var req = JsonHelper.Deserialize<CompareRequest>(body);
                    var res = _peerClient.Compare(req);
                    SendJson(ns, 200, res);
                    return;
                }

                if (method == "POST" && path == "/api/sync/start")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    var req = JsonHelper.Deserialize<SyncRequest>(body);
                    var prog = _peerClient.StartSync(req);
                    SendJson(ns, 200, prog);
                    return;
                }

                if (method == "GET" && path == "/api/sync/status")
                {
                    SendJson(ns, 200, _peerClient.GetProgress());
                    return;
                }

                if (method == "POST" && path == "/api/sync/cancel")
                {
                    _peerClient.CancelSync();
                    SendJson(ns, 200, new { ok = true });
                    return;
                }

                if (method == "GET" && path == "/api/profiles")
                {
                    SendJson(ns, 200, ProfileStore.Load());
                    return;
                }

                if (method == "POST" && path == "/api/profiles")
                {
                    string body = ReadBodyString(ns, contentLength, leftover);
                    var prof = JsonHelper.Deserialize<SyncProfile>(body);
                    SendJson(ns, 200, ProfileStore.Save(prof));
                    return;
                }

                if (method == "DELETE" && path == "/api/profiles")
                {
                    string id = GetQuery(query, "id");
                    SendJson(ns, 200, ProfileStore.Delete(id));
                    return;
                }

                SendJson(ns, 404, new { error = "Not Found: " + path });
            }
            catch (Exception ex)
            {
                try { SendJson(ns, 500, new { error = ex.Message }); } catch { }
            }
        }

        private void HandlePeerFileDownload(NetworkStream ns, Dictionary<string, string> query)
        {
            string root = GetQuery(query, "root");
            string rel = GetQuery(query, "rel");
            string full = FileScanner.ResolveSafePath(root, rel);
            var fi = new FileInfo(full);
            if (!fi.Exists)
            {
                SendJson(ns, 404, new { error = "File not found" });
                return;
            }

            long mtimeMs = FileScanner.ToUnixMs(fi.LastWriteTimeUtc);
            string sha256 = FileScanner.ComputeSha256(full, fi.Length, mtimeMs);

            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/octet-stream\r\n");
            sb.Append("Content-Length: ").Append(fi.Length).Append("\r\n");
            sb.Append("X-File-Mtime: ").Append(mtimeMs).Append("\r\n");
            sb.Append("X-File-Sha256: ").Append(sha256).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(headerBytes, 0, headerBytes.Length);

            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize))
            {
                byte[] buf = new byte[BufferSize];
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    ns.Write(buf, 0, read);
                }
            }
            ns.Flush();
        }

        private void HandlePeerFileUpload(
            NetworkStream ns,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            long contentLength,
            byte[] leftover)
        {
            string root = GetQuery(query, "root");
            string rel = GetQuery(query, "rel");
            long mtimeMs = 0;
            long.TryParse(GetQuery(query, "mtime"), out mtimeMs);
            bool recycle = GetQuery(query, "recycle") == "1";

            string expectedSha = null;
            headers.TryGetValue("X-File-Sha256", out expectedSha);

            string targetPath = FileScanner.ResolveSafePath(root, rel);
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string tempPath = targetPath + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".lansync.tmp";
            try
            {
                string actualSha;
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
                using (var sha = SHA256.Create())
                {
                    long remaining = contentLength;
                    if (leftover != null && leftover.Length > 0 && remaining > 0)
                    {
                        int take = (int)Math.Min(leftover.Length, remaining);
                        fs.Write(leftover, 0, take);
                        sha.TransformBlock(leftover, 0, take, null, 0);
                        remaining -= take;
                    }

                    byte[] buf = new byte[BufferSize];
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(buf.Length, remaining);
                        int read = ns.Read(buf, 0, toRead);
                        if (read <= 0)
                            throw new IOException("Unexpected EOF during file upload");
                        fs.Write(buf, 0, read);
                        sha.TransformBlock(buf, 0, read, null, 0);
                        remaining -= read;
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    actualSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                }

                if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(expectedSha, actualSha, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("SHA-256 verification failed on upload");

                PeerClient.ReplaceFileAtomically(tempPath, targetPath, mtimeMs, recycle);
                SendJson(ns, 200, new { ok = true, sha256 = actualSha });
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        private static string ReadHttpHeaders(NetworkStream ns, out byte[] leftover)
        {
            leftover = new byte[0];
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                while (ms.Length < 65536)
                {
                    int read = ns.Read(buf, 0, buf.Length);
                    if (read <= 0) return null;
                    ms.Write(buf, 0, read);

                    byte[] arr = ms.ToArray();
                    int idx = FindHeaderEnd(arr);
                    if (idx >= 0)
                    {
                        int bodyStart = idx + 4;
                        if (bodyStart < arr.Length)
                        {
                            leftover = new byte[arr.Length - bodyStart];
                            Buffer.BlockCopy(arr, bodyStart, leftover, 0, leftover.Length);
                        }
                        return Encoding.UTF8.GetString(arr, 0, idx);
                    }
                }
            }
            return null;
        }

        private static int FindHeaderEnd(byte[] arr)
        {
            for (int i = 0; i <= arr.Length - 4; i++)
            {
                if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        private static string ReadBodyString(NetworkStream ns, long contentLength, byte[] leftover)
        {
            if (contentLength <= 0) return "";
            if (contentLength > 64 * 1024 * 1024)
                throw new InvalidOperationException("Request body too large");

            byte[] body = new byte[contentLength];
            int offset = 0;
            if (leftover != null && leftover.Length > 0)
            {
                int take = (int)Math.Min(leftover.Length, contentLength);
                Buffer.BlockCopy(leftover, 0, body, 0, take);
                offset += take;
            }
            while (offset < contentLength)
            {
                int read = ns.Read(body, offset, (int)(contentLength - offset));
                if (read <= 0) break;
                offset += read;
            }
            return Encoding.UTF8.GetString(body, 0, offset);
        }

        private static Dictionary<string, string> ParseTarget(string rawTarget, out string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int qIdx = rawTarget.IndexOf('?');
            if (qIdx < 0)
            {
                path = Uri.UnescapeDataString(rawTarget);
                return dict;
            }
            path = Uri.UnescapeDataString(rawTarget.Substring(0, qIdx));
            string qs = rawTarget.Substring(qIdx + 1);
            foreach (var pair in qs.Split('&'))
            {
                if (string.IsNullOrEmpty(pair)) continue;
                int eq = pair.IndexOf('=');
                if (eq >= 0)
                {
                    string k = Uri.UnescapeDataString(pair.Substring(0, eq).Replace('+', ' '));
                    string v = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                    dict[k] = v;
                }
                else
                {
                    dict[Uri.UnescapeDataString(pair.Replace('+', ' '))] = "";
                }
            }
            return dict;
        }

        private static string GetQuery(Dictionary<string, string> query, string key)
        {
            string val;
            return query.TryGetValue(key, out val) ? val : "";
        }

        private static void SendJson(NetworkStream ns, int statusCode, object obj)
        {
            string json = JsonHelper.Serialize(obj);
            string reason = statusCode == 200 ? "OK" : (statusCode == 404 ? "Not Found" : (statusCode == 400 ? "Bad Request" : "Error"));
            SendResponse(ns, statusCode, reason, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        private static void SendResponse(NetworkStream ns, int statusCode, string reason, string contentType, byte[] body)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, PUT, DELETE, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type, X-File-Sha256\r\n");
            sb.Append("Cache-Control: no-cache\r\n");
            sb.Append("Connection: close\r\n\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(headerBytes, 0, headerBytes.Length);
            if (body.Length > 0)
                ns.Write(body, 0, body.Length);
            ns.Flush();
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
        }
    }
}
