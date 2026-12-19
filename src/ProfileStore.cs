using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LanSync
{
    public static class ProfileStore
    {
        private static readonly object _lock = new object();

        private static string GetStorePath()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LanSync");
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            return Path.Combine(dir, "profiles.json");
        }

        public static List<SyncProfile> Load()
        {
            lock (_lock)
            {
                try
                {
                    string path = GetStorePath();
                    if (!File.Exists(path)) return new List<SyncProfile>();
                    string json = File.ReadAllText(path);
                    var list = JsonHelper.Deserialize<List<SyncProfile>>(json);
                    return list ?? new List<SyncProfile>();
                }
                catch
                {
                    return new List<SyncProfile>();
                }
            }
        }

        public static List<SyncProfile> Save(SyncProfile profile)
        {
            lock (_lock)
            {
                var list = Load();
                if (string.IsNullOrEmpty(profile.Id))
                    profile.Id = Guid.NewGuid().ToString("N").Substring(0, 8);

                int idx = list.FindIndex(p => p.Id == profile.Id);
                if (idx >= 0) list[idx] = profile;
                else list.Insert(0, profile);

                File.WriteAllText(GetStorePath(), JsonHelper.Serialize(list));
                return list;
            }
        }

        public static List<SyncProfile> Delete(string id)
        {
            lock (_lock)
            {
                var list = Load();
                list.RemoveAll(p => p.Id == id);
                File.WriteAllText(GetStorePath(), JsonHelper.Serialize(list));
                return list;
            }
        }
    }
}
