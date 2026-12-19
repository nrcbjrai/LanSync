using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace LanSync
{
    public static class JsonHelper
    {
        public static JavaScriptSerializer CreateSerializer()
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = 64 * 1024 * 1024; // 64 MB for huge file lists
            return s;
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static T Deserialize<T>(string json)
        {
            return CreateSerializer().Deserialize<T>(json);
        }
    }

    public class PeerInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Ip { get; set; }
        public List<string> LocalIps { get; set; }
        public int Port { get; set; }
        public long UtcMs { get; set; }
        public string Version { get; set; }
        public long LastSeenMs { get; set; }
        public bool IsSelf { get; set; }
    }

    public class FileEntry
    {
        public string RelPath { get; set; }
        public long Size { get; set; }
        public long MtimeMs { get; set; }
        public string Hash { get; set; }
        public bool IsDir { get; set; }
    }

    public class ScanRequest
    {
        public string RootPath { get; set; }
        public List<string> IgnorePatterns { get; set; }
        public bool ComputeHash { get; set; }
    }

    public class ScanResult
    {
        public string RootPath { get; set; }
        public long UtcMs { get; set; }
        public int FileCount { get; set; }
        public long TotalBytes { get; set; }
        public List<FileEntry> Files { get; set; }
        public List<string> Warnings { get; set; }
        public string Error { get; set; }
    }

    public class CompareRequest
    {
        public string LocalRoot { get; set; }
        public string PeerAddress { get; set; } // ip:port
        public string RemoteRoot { get; set; }
        public List<string> IgnorePatterns { get; set; }
        public bool DeepHash { get; set; }
        public int TimeToleranceSec { get; set; }
    }

    public class DiffItem
    {
        public string RelPath { get; set; }
        public string Folder { get; set; }
        public string FileName { get; set; }
        // Status: "newer_local", "newer_remote", "only_local", "only_remote", "different_same_time", "identical"
        public string Status { get; set; }
        public bool ExistsLocal { get; set; }
        public bool ExistsRemote { get; set; }
        public long LocalSize { get; set; }
        public long RemoteSize { get; set; }
        public long LocalMtimeMs { get; set; }
        public long RemoteMtimeMs { get; set; }
        public string LocalHash { get; set; }
        public string RemoteHash { get; set; }
        public long TimeDiffMs { get; set; } // local - remote (adjusted for clock skew)
    }

    public class CompareResult
    {
        public string LocalRoot { get; set; }
        public string RemoteRoot { get; set; }
        public string PeerAddress { get; set; }
        public string PeerName { get; set; }
        public long ClockSkewMs { get; set; } // remote - local
        public bool ClockSkewWarning { get; set; }
        public int TotalFiles { get; set; }
        public List<DiffItem> Items { get; set; }
        public List<string> Warnings { get; set; }
        public string Error { get; set; }
    }

    public class SyncActionItem
    {
        public string RelPath { get; set; }
        // Action: "copy_to_remote", "copy_to_local", "delete_remote", "delete_local"
        public string Action { get; set; }
        public long Size { get; set; }
        public long MtimeMs { get; set; }
    }

    public class SyncRequest
    {
        public string LocalRoot { get; set; }
        public string PeerAddress { get; set; }
        public string RemoteRoot { get; set; }
        public bool UseRecycleBin { get; set; }
        public List<SyncActionItem> Actions { get; set; }
    }

    public class SyncProgress
    {
        public string JobId { get; set; }
        public string State { get; set; } // "idle", "running", "completed", "cancelled", "failed"
        public int TotalFiles { get; set; }
        public int DoneFiles { get; set; }
        public int FailedFiles { get; set; }
        public long TotalBytes { get; set; }
        public long DoneBytes { get; set; }
        public double BytesPerSec { get; set; }
        public string CurrentFile { get; set; }
        public string CurrentAction { get; set; }
        public List<string> Logs { get; set; }
        public List<string> Errors { get; set; }
    }

    public class BrowseEntry
    {
        public string Name { get; set; }
        public string FullPath { get; set; }
        public bool IsDrive { get; set; }
    }

    public class BrowseResult
    {
        public string CurrentPath { get; set; }
        public string ParentPath { get; set; }
        public List<BrowseEntry> Entries { get; set; }
        public string Error { get; set; }
    }

    public class SyncProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string LocalRoot { get; set; }
        public string PeerAddress { get; set; }
        public string PeerName { get; set; }
        public string RemoteRoot { get; set; }
        public string Direction { get; set; }
        public List<string> IgnorePatterns { get; set; }
    }
}
