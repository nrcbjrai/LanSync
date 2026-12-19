using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LanSync
{
    public class PeerClient
    {
        private const int BufferSize = 262144; // 256 KB streaming chunks

        private readonly object _jobLock = new object();
        private SyncProgress _currentProgress = new SyncProgress
        {
            State = "idle",
            Logs = new List<string>(),
            Errors = new List<string>()
        };
        private volatile bool _cancelRequested;

        public static string NormalizePeerBaseUrl(string peerAddress)
        {
            string addr = (peerAddress ?? "").Trim();
            if (addr.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                addr = addr.Substring(7);
            else if (addr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                addr = addr.Substring(8);
            addr = addr.TrimEnd('/');
            if (!addr.Contains(":"))
                addr = addr + ":45778";
            return "http://" + addr;
        }

        public PeerInfo GetRemoteInfo(string peerAddress, out long rttMs)
        {
            var sw = Stopwatch.StartNew();
            string url = NormalizePeerBaseUrl(peerAddress) + "/api/peer/info";
            string json = HttpGetString(url, 6000);
            sw.Stop();
            rttMs = sw.ElapsedMilliseconds;
            return JsonHelper.Deserialize<PeerInfo>(json);
        }

        public BrowseResult BrowseRemote(string peerAddress, string path)
        {
            string url = NormalizePeerBaseUrl(peerAddress) + "/api/peer/browse?path=" + Uri.EscapeDataString(path ?? "");
            string json = HttpGetString(url, 10000);
            return JsonHelper.Deserialize<BrowseResult>(json);
        }

        public string CreateRemoteDir(string peerAddress, string path)
        {
            string url = NormalizePeerBaseUrl(peerAddress) + "/api/peer/mkdir";
            string body = JsonHelper.Serialize(new Dictionary<string, string> { { "path", path } });
            return HttpPostJson(url, body, 10000);
        }

        public ScanResult ScanRemote(string peerAddress, ScanRequest req)
        {
            string url = NormalizePeerBaseUrl(peerAddress) + "/api/peer/scan";
            string body = JsonHelper.Serialize(req);
            // Allow longer timeout for deep hash scans on large folders
            string json = HttpPostJson(url, body, 600000);
            return JsonHelper.Deserialize<ScanResult>(json);
        }

        public CompareResult Compare(CompareRequest req)
        {
            long rttMs;
            long tBefore = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PeerInfo peerInfo = GetRemoteInfo(req.PeerAddress, out rttMs);
            long tAfter = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long localMid = (tBefore + tAfter) / 2;
            long clockSkewMs = peerInfo.UtcMs - localMid;

            var ignoreList = (req.IgnorePatterns != null && req.IgnorePatterns.Count > 0)
                ? req.IgnorePatterns
                : FileScanner.DefaultIgnorePatterns;

            // Scan local and remote in parallel for speed
            ScanResult localScan = null;
            ScanResult remoteScan = null;
            Exception localEx = null;
            Exception remoteEx = null;

            var tLocal = Task.Run(() =>
            {
                try { localScan = FileScanner.ScanFolder(req.LocalRoot, ignoreList, req.DeepHash); }
                catch (Exception ex) { localEx = ex; }
            });
            var tRemote = Task.Run(() =>
            {
                try
                {
                    remoteScan = ScanRemote(req.PeerAddress, new ScanRequest
                    {
                        RootPath = req.RemoteRoot,
                        IgnorePatterns = ignoreList,
                        ComputeHash = req.DeepHash
                    });
                }
                catch (Exception ex) { remoteEx = ex; }
            });

            Task.WaitAll(tLocal, tRemote);

            if (localEx != null)
                return new CompareResult { Error = "Local scan failed: " + localEx.Message };
            if (remoteEx != null)
                return new CompareResult { Error = "Remote scan failed: " + remoteEx.Message };
            if (!string.IsNullOrEmpty(localScan.Error))
                return new CompareResult { Error = "Local: " + localScan.Error };
            if (!string.IsNullOrEmpty(remoteScan.Error))
                return new CompareResult { Error = "Remote: " + remoteScan.Error };

            int tolerance = req.TimeToleranceSec >= 0 ? req.TimeToleranceSec : 2;
            return FileScanner.CompareScans(
                localScan,
                remoteScan,
                req.PeerAddress,
                peerInfo.Name,
                clockSkewMs,
                tolerance);
        }

        public SyncProgress GetProgress()
        {
            lock (_jobLock)
            {
                return new SyncProgress
                {
                    JobId = _currentProgress.JobId,
                    State = _currentProgress.State,
                    TotalFiles = _currentProgress.TotalFiles,
                    DoneFiles = _currentProgress.DoneFiles,
                    FailedFiles = _currentProgress.FailedFiles,
                    TotalBytes = _currentProgress.TotalBytes,
                    DoneBytes = _currentProgress.DoneBytes,
                    BytesPerSec = _currentProgress.BytesPerSec,
                    CurrentFile = _currentProgress.CurrentFile,
                    CurrentAction = _currentProgress.CurrentAction,
                    Logs = new List<string>(_currentProgress.Logs),
                    Errors = new List<string>(_currentProgress.Errors)
                };
            }
        }

        public void CancelSync()
        {
            _cancelRequested = true;
        }

        public SyncProgress StartSync(SyncRequest req)
        {
            lock (_jobLock)
            {
                if (_currentProgress.State == "running")
                    throw new InvalidOperationException("A sync job is already running.");

                long totalBytes = 0;
                if (req.Actions != null)
                {
                    foreach (var a in req.Actions)
                    {
                        if (a.Action == "copy_to_remote" || a.Action == "copy_to_local")
                            totalBytes += Math.Max(0, a.Size);
                    }
                }

                _cancelRequested = false;
                _currentProgress = new SyncProgress
                {
                    JobId = Guid.NewGuid().ToString("N").Substring(0, 8),
                    State = "running",
                    TotalFiles = req.Actions != null ? req.Actions.Count : 0,
                    DoneFiles = 0,
                    FailedFiles = 0,
                    TotalBytes = totalBytes,
                    DoneBytes = 0,
                    BytesPerSec = 0,
                    CurrentFile = "",
                    CurrentAction = "Starting...",
                    Logs = new List<string>(),
                    Errors = new List<string>()
                };
            }

            Task.Run(() => RunSyncJob(req));
            return GetProgress();
        }

        private void RunSyncJob(SyncRequest req)
        {
            var sw = Stopwatch.StartNew();
            string baseUrl = NormalizePeerBaseUrl(req.PeerAddress);

            try
            {
                foreach (var act in req.Actions)
                {
                    if (_cancelRequested)
                    {
                        lock (_jobLock)
                        {
                            _currentProgress.State = "cancelled";
                            _currentProgress.CurrentAction = "Cancelled by user";
                            AppendLog("Sync cancelled by user.");
                        }
                        return;
                    }

                    lock (_jobLock)
                    {
                        _currentProgress.CurrentFile = act.RelPath;
                        _currentProgress.CurrentAction = act.Action;
                    }

                    try
                    {
                        if (act.Action == "copy_to_remote")
                        {
                            UploadFileToPeer(baseUrl, req.LocalRoot, req.RemoteRoot, act.RelPath, req.UseRecycleBin, sw);
                            AppendLog("[OK] Uploaded -> " + act.RelPath);
                        }
                        else if (act.Action == "copy_to_local")
                        {
                            DownloadFileFromPeer(baseUrl, req.LocalRoot, req.RemoteRoot, act.RelPath, req.UseRecycleBin, sw);
                            AppendLog("[OK] Downloaded <- " + act.RelPath);
                        }
                        else if (act.Action == "delete_remote")
                        {
                            DeleteRemoteFile(baseUrl, req.RemoteRoot, act.RelPath, req.UseRecycleBin);
                            AppendLog("[OK] Deleted remote: " + act.RelPath);
                        }
                        else if (act.Action == "delete_local")
                        {
                            DeleteLocalFile(req.LocalRoot, act.RelPath, req.UseRecycleBin);
                            AppendLog("[OK] Deleted local: " + act.RelPath);
                        }

                        lock (_jobLock)
                        {
                            _currentProgress.DoneFiles++;
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (_jobLock)
                        {
                            _currentProgress.FailedFiles++;
                            _currentProgress.DoneFiles++;
                            string errMsg = act.RelPath + ": " + ex.Message;
                            _currentProgress.Errors.Add(errMsg);
                            AppendLog("[ERR] " + errMsg);
                        }
                    }
                }

                lock (_jobLock)
                {
                    _currentProgress.State = _cancelRequested ? "cancelled" : "completed";
                    _currentProgress.CurrentAction = _currentProgress.FailedFiles > 0
                        ? "Completed with " + _currentProgress.FailedFiles + " error(s)"
                        : "Completed successfully";
                    _currentProgress.CurrentFile = "";
                }
            }
            catch (Exception ex)
            {
                lock (_jobLock)
                {
                    _currentProgress.State = "failed";
                    _currentProgress.Errors.Add(ex.Message);
                    AppendLog("[FATAL] " + ex.Message);
                }
            }
        }

        private void UploadFileToPeer(string baseUrl, string localRoot, string remoteRoot, string relPath, bool useRecycleBin, Stopwatch jobSw)
        {
            string localPath = FileScanner.ResolveSafePath(localRoot, relPath);
            var fi = new FileInfo(localPath);
            if (!fi.Exists)
                throw new FileNotFoundException("Local file not found", localPath);

            long mtimeMs = FileScanner.ToUnixMs(fi.LastWriteTimeUtc);
            string sha256 = FileScanner.ComputeSha256(localPath, fi.Length, mtimeMs);

            string url = baseUrl + "/api/peer/file?root=" + Uri.EscapeDataString(remoteRoot)
                + "&rel=" + Uri.EscapeDataString(relPath)
                + "&mtime=" + mtimeMs
                + "&recycle=" + (useRecycleBin ? "1" : "0");

            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "PUT";
            request.ContentType = "application/octet-stream";
            request.ContentLength = fi.Length;
            request.AllowWriteStreamBuffering = false; // Essential for multi-GB streaming!
            request.SendChunked = false;
            request.Timeout = Timeout.Infinite;
            request.ReadWriteTimeout = 600000;
            request.Headers["X-File-Sha256"] = sha256;

            using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSize))
            using (var reqStream = request.GetRequestStream())
            {
                byte[] buf = new byte[BufferSize];
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    if (_cancelRequested) throw new OperationCanceledException("Cancelled");
                    reqStream.Write(buf, 0, read);
                    AddProgressBytes(read, jobSw);
                }
            }

            using (var resp = (HttpWebResponse)request.GetResponse())
            {
                if ((int)resp.StatusCode >= 300)
                    throw new Exception("Remote returned HTTP " + (int)resp.StatusCode);
            }
        }

        private void DownloadFileFromPeer(string baseUrl, string localRoot, string remoteRoot, string relPath, bool useRecycleBin, Stopwatch jobSw)
        {
            string localPath = FileScanner.ResolveSafePath(localRoot, relPath);
            string dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string url = baseUrl + "/api/peer/file?root=" + Uri.EscapeDataString(remoteRoot)
                + "&rel=" + Uri.EscapeDataString(relPath);

            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "GET";
            request.Timeout = 60000;
            request.ReadWriteTimeout = 600000;

            string tempPath = localPath + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".lansync.tmp";
            try
            {
                long remoteMtimeMs = 0;
                string expectedSha = null;
                string actualSha;

                using (var resp = (HttpWebResponse)request.GetResponse())
                {
                    long.TryParse(resp.Headers["X-File-Mtime"], out remoteMtimeMs);
                    expectedSha = resp.Headers["X-File-Sha256"];

                    using (var respStream = resp.GetResponseStream())
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
                    using (var sha = SHA256.Create())
                    {
                        byte[] buf = new byte[BufferSize];
                        int read;
                        while ((read = respStream.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (_cancelRequested) throw new OperationCanceledException("Cancelled");
                            fs.Write(buf, 0, read);
                            sha.TransformBlock(buf, 0, read, null, 0);
                            AddProgressBytes(read, jobSw);
                        }
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        actualSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                    }
                }

                if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(expectedSha, actualSha, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("SHA-256 verification failed after download");

                ReplaceFileAtomically(tempPath, localPath, remoteMtimeMs, useRecycleBin);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        public static void ReplaceFileAtomically(string tempPath, string targetPath, long mtimeMs, bool useRecycleBin)
        {
            if (mtimeMs > 0)
            {
                File.SetLastWriteTimeUtc(tempPath, FileScanner.FromUnixMs(mtimeMs));
            }

            if (File.Exists(targetPath))
            {
                // Clear ReadOnly attribute if set so overwrite succeeds cleanly
                var attrs = File.GetAttributes(targetPath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(targetPath, attrs & ~FileAttributes.ReadOnly);

                if (useRecycleBin)
                {
                    NativeDialogs.SendToRecycleBin(targetPath);
                }
                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }
            }

            File.Move(tempPath, targetPath);
            if (mtimeMs > 0)
            {
                File.SetLastWriteTimeUtc(targetPath, FileScanner.FromUnixMs(mtimeMs));
            }
        }

        private void DeleteRemoteFile(string baseUrl, string remoteRoot, string relPath, bool useRecycleBin)
        {
            string url = baseUrl + "/api/peer/file?root=" + Uri.EscapeDataString(remoteRoot)
                + "&rel=" + Uri.EscapeDataString(relPath)
                + "&recycle=" + (useRecycleBin ? "1" : "0");

            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "DELETE";
            request.Timeout = 15000;
            using (var resp = (HttpWebResponse)request.GetResponse())
            {
                if ((int)resp.StatusCode >= 300)
                    throw new Exception("Remote delete failed: HTTP " + (int)resp.StatusCode);
            }
        }

        private void DeleteLocalFile(string localRoot, string relPath, bool useRecycleBin)
        {
            string localPath = FileScanner.ResolveSafePath(localRoot, relPath);
            if (!File.Exists(localPath)) return;

            var attrs = File.GetAttributes(localPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(localPath, attrs & ~FileAttributes.ReadOnly);

            if (useRecycleBin)
                NativeDialogs.SendToRecycleBin(localPath);
            if (File.Exists(localPath))
                File.Delete(localPath);
        }

        private void AddProgressBytes(long bytes, Stopwatch jobSw)
        {
            lock (_jobLock)
            {
                _currentProgress.DoneBytes += bytes;
                double secs = Math.Max(0.1, jobSw.Elapsed.TotalSeconds);
                _currentProgress.BytesPerSec = _currentProgress.DoneBytes / secs;
            }
        }

        private void AppendLog(string line)
        {
            lock (_jobLock)
            {
                _currentProgress.Logs.Add(DateTime.Now.ToString("HH:mm:ss") + " " + line);
                if (_currentProgress.Logs.Count > 300)
                    _currentProgress.Logs.RemoveAt(0);
            }
        }

        private static string HttpGetString(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static string HttpPostJson(string url, string jsonBody, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            byte[] data = Encoding.UTF8.GetBytes(jsonBody);
            req.ContentLength = data.Length;
            using (var s = req.GetRequestStream())
                s.Write(data, 0, data.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }
    }
}
