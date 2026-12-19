using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LanSync
{
    public static class FileScanner
    {
        // In-memory SHA-256 hash cache keyed by "fullPath|size|mtimeMs" for fast re-scans
        private static readonly ConcurrentDictionary<string, string> _hashCache = new ConcurrentDictionary<string, string>();

        public static readonly List<string> DefaultIgnorePatterns = new List<string>
        {
            "node_modules",
            ".git",
            "venv",
            ".venv",
            "__pycache__",
            ".vs",
            ".idea",
            "bin",
            "obj",
            "dist",
            "build",
            ".DS_Store",
            "Thumbs.db",
            "desktop.ini",
            "*.tmp",
            "~$*",
            "*.lansync.tmp"
        };

        public static long ToUnixMs(DateTime dtUtc)
        {
            return new DateTimeOffset(dtUtc.Kind == DateTimeKind.Utc ? dtUtc : dtUtc.ToUniversalTime()).ToUnixTimeMilliseconds();
        }

        public static DateTime FromUnixMs(long ms)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        }

        public static string ComputeSha256(string fullPath, long size, long mtimeMs)
        {
            string key = fullPath.ToLowerInvariant() + "|" + size + "|" + mtimeMs;
            string cached;
            if (_hashCache.TryGetValue(key, out cached))
                return cached;

            using (var sha = SHA256.Create())
            using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 262144))
            {
                byte[] hash = sha.ComputeHash(fs);
                string hex = BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                if (_hashCache.Count > 200000) _hashCache.Clear();
                _hashCache[key] = hex;
                return hex;
            }
        }

        public static ScanResult ScanFolder(string rootPath, List<string> ignorePatterns, bool computeHash)
        {
            var result = new ScanResult
            {
                RootPath = rootPath,
                UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Files = new List<FileEntry>(),
                Warnings = new List<string>()
            };

            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                result.Error = "Folder does not exist: " + rootPath;
                return result;
            }

            string normalizedRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var matcher = new IgnoreMatcher(ignorePatterns ?? DefaultIgnorePatterns);

            var stack = new Stack<string>();
            stack.Push(normalizedRoot);

            while (stack.Count > 0)
            {
                string currentDir = stack.Pop();

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(currentDir);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add("Skipped folder (" + ex.Message + "): " + currentDir);
                    continue;
                }

                foreach (string subDir in subDirs)
                {
                    try
                    {
                        var di = new DirectoryInfo(subDir);
                        // Skip symlinks / junctions to prevent infinite loops
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            result.Warnings.Add("Skipped symlink/junction: " + GetRelPath(normalizedRoot, subDir));
                            continue;
                        }

                        string relDir = GetRelPath(normalizedRoot, subDir);
                        if (matcher.IsIgnored(relDir, di.Name, true))
                            continue;

                        stack.Push(subDir);
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add("Skipped folder (" + ex.Message + "): " + subDir);
                    }
                }

                string[] files;
                try
                {
                    files = Directory.GetFiles(currentDir);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add("Skipped reading files (" + ex.Message + "): " + currentDir);
                    continue;
                }

                foreach (string file in files)
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;

                        string relPath = GetRelPath(normalizedRoot, file);
                        if (matcher.IsIgnored(relPath, fi.Name, false))
                            continue;

                        long mtimeMs = ToUnixMs(fi.LastWriteTimeUtc);
                        string hash = null;
                        if (computeHash)
                        {
                            try
                            {
                                hash = ComputeSha256(file, fi.Length, mtimeMs);
                            }
                            catch (Exception hex)
                            {
                                result.Warnings.Add("Hash failed (" + hex.Message + "): " + relPath);
                            }
                        }

                        result.Files.Add(new FileEntry
                        {
                            RelPath = relPath,
                            Size = fi.Length,
                            MtimeMs = mtimeMs,
                            Hash = hash,
                            IsDir = false
                        });
                        result.FileCount++;
                        result.TotalBytes += fi.Length;
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add("Skipped file (" + ex.Message + "): " + file);
                    }
                }
            }

            result.Files.Sort((a, b) => string.Compare(a.RelPath, b.RelPath, StringComparison.OrdinalIgnoreCase));
            result.UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return result;
        }

        public static CompareResult CompareScans(
            ScanResult localScan,
            ScanResult remoteScan,
            string peerAddress,
            string peerName,
            long clockSkewMs,
            int timeToleranceSec)
        {
            var res = new CompareResult
            {
                LocalRoot = localScan.RootPath,
                RemoteRoot = remoteScan.RootPath,
                PeerAddress = peerAddress,
                PeerName = peerName,
                ClockSkewMs = clockSkewMs,
                ClockSkewWarning = Math.Abs(clockSkewMs) > 3000,
                Items = new List<DiffItem>(),
                Warnings = new List<string>()
            };

            if (localScan.Warnings != null)
                foreach (var w in localScan.Warnings) res.Warnings.Add("[Local] " + w);
            if (remoteScan.Warnings != null)
                foreach (var w in remoteScan.Warnings) res.Warnings.Add("[Remote] " + w);

            long toleranceMs = Math.Max(0, timeToleranceSec) * 1000L;

            // Case-insensitive lookup for Windows
            var localMap = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in localScan.Files) localMap[f.RelPath] = f;

            var remoteMap = new Dictionary<string, FileEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in remoteScan.Files) remoteMap[f.RelPath] = f;

            var allKeys = new HashSet<string>(localMap.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in remoteMap.Keys) allKeys.Add(k);

            foreach (var key in allKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                FileEntry lf;
                FileEntry rf;
                bool hasL = localMap.TryGetValue(key, out lf);
                bool hasR = remoteMap.TryGetValue(key, out rf);

                string relPath = hasL ? lf.RelPath : rf.RelPath;
                int lastSlash = relPath.LastIndexOf('/');
                string folder = lastSlash >= 0 ? relPath.Substring(0, lastSlash) : "";
                string fileName = lastSlash >= 0 ? relPath.Substring(lastSlash + 1) : relPath;

                var item = new DiffItem
                {
                    RelPath = relPath,
                    Folder = folder,
                    FileName = fileName,
                    ExistsLocal = hasL,
                    ExistsRemote = hasR,
                    LocalSize = hasL ? lf.Size : 0,
                    RemoteSize = hasR ? rf.Size : 0,
                    LocalMtimeMs = hasL ? lf.MtimeMs : 0,
                    RemoteMtimeMs = hasR ? rf.MtimeMs : 0,
                    LocalHash = hasL ? lf.Hash : null,
                    RemoteHash = hasR ? rf.Hash : null
                };

                if (hasL && !hasR)
                {
                    item.Status = "only_local";
                }
                else if (!hasL && hasR)
                {
                    item.Status = "only_remote";
                }
                else
                {
                    // Adjust remote mtime by clockSkewMs (remote - local) so both are on local clock reference
                    long adjustedRemoteMtime = rf.MtimeMs - clockSkewMs;
                    long timeDiff = lf.MtimeMs - adjustedRemoteMtime;
                    item.TimeDiffMs = timeDiff;

                    bool bothHaveHash = !string.IsNullOrEmpty(lf.Hash) && !string.IsNullOrEmpty(rf.Hash);
                    if (bothHaveHash && lf.Hash == rf.Hash)
                    {
                        item.Status = "identical";
                    }
                    else if (!bothHaveHash && lf.Size == rf.Size && Math.Abs(timeDiff) <= toleranceMs)
                    {
                        item.Status = "identical";
                    }
                    else
                    {
                        if (timeDiff > toleranceMs)
                            item.Status = "newer_local";
                        else if (timeDiff < -toleranceMs)
                            item.Status = "newer_remote";
                        else
                            item.Status = "different_same_time";
                    }
                }

                res.Items.Add(item);
            }

            res.TotalFiles = res.Items.Count;
            return res;
        }

        public static string GetRelPath(string root, string fullPath)
        {
            string rel = fullPath.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return rel.Replace('\\', '/');
        }

        public static string ResolveSafePath(string rootPath, string relPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
                throw new ArgumentException("Root path is empty");
            if (string.IsNullOrWhiteSpace(relPath))
                throw new ArgumentException("Relative path is empty");

            string cleanRoot = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedRel = relPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            string combined = Path.GetFullPath(Path.Combine(cleanRoot, normalizedRel));

            if (!combined.StartsWith(cleanRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !combined.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("Path traversal detected: " + relPath);
            }
            return combined;
        }

        public static BrowseResult BrowseDirectory(string path)
        {
            var res = new BrowseResult { Entries = new List<BrowseEntry>() };
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    res.CurrentPath = "";
                    res.ParentPath = "";
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (!drive.IsReady) continue;
                        string label = string.IsNullOrEmpty(drive.VolumeLabel)
                            ? drive.Name
                            : drive.Name + " (" + drive.VolumeLabel + ")";
                        res.Entries.Add(new BrowseEntry
                        {
                            Name = label,
                            FullPath = drive.RootDirectory.FullName,
                            IsDrive = true
                        });
                    }
                    return res;
                }

                string full = Path.GetFullPath(path);
                if (!Directory.Exists(full))
                {
                    res.Error = "Directory does not exist: " + full;
                    return res;
                }

                res.CurrentPath = full;
                var parent = Directory.GetParent(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                res.ParentPath = parent != null ? parent.FullName : "";

                foreach (var dir in Directory.GetDirectories(full).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var di = new DirectoryInfo(dir);
                        if ((di.Attributes & FileAttributes.System) != 0 && (di.Attributes & FileAttributes.Hidden) != 0)
                            continue;
                        res.Entries.Add(new BrowseEntry
                        {
                            Name = di.Name,
                            FullPath = di.FullName,
                            IsDrive = false
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            return res;
        }
    }

    internal class IgnoreMatcher
    {
        private readonly List<Regex> _nameRegexes = new List<Regex>();
        private readonly List<Regex> _pathRegexes = new List<Regex>();

        public IgnoreMatcher(IEnumerable<string> patterns)
        {
            if (patterns == null) return;
            foreach (var raw in patterns)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string p = raw.Trim().Replace('\\', '/').TrimEnd('/');
                if (p.Length == 0 || p.StartsWith("#")) continue;

                string regexStr = "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                var rx = new Regex(regexStr, RegexOptions.IgnoreCase | RegexOptions.Compiled);
                if (p.Contains("/"))
                    _pathRegexes.Add(rx);
                else
                    _nameRegexes.Add(rx);
            }
        }

        public bool IsIgnored(string relPath, string name, bool isDir)
        {
            foreach (var rx in _nameRegexes)
            {
                if (rx.IsMatch(name)) return true;
            }
            foreach (var rx in _pathRegexes)
            {
                if (rx.IsMatch(relPath)) return true;
            }
            return false;
        }
    }
}
