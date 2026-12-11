using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;

namespace Chalmers.ILL.Members
{
    // Replaces the Umbraco member database (cmsMember tables in Umbraco.sdf) with a small,
    // manually maintained JSON file. There are only a handful of accounts, so a file is enough
    // and removes the last live database dependency on Umbraco.
    public static class MemberFileStore
    {
        private static readonly log4net.ILog _log = log4net.LogManager.GetLogger(typeof(MemberFileStore));

        // Guards the whole Load -> mutate -> Save cycle in Update (FileMembershipProvider.ChangePassword,
        // MemberAdminService). A single in-process lock is enough because the app is deployed as a
        // single instance (see Fastställda designbeslut). Reentrant, so Update can call Save.
        private static readonly object _lock = new object();

        // For reads (login, role lookup): an unreadable file means no accounts, logged.
        public static List<MemberAccount> Load(string path)
        {
            if (!File.Exists(path))
                return new List<MemberAccount>();

            lock (_lock)
            {
                try
                {
                    var json = File.ReadAllText(path);
                    return JsonConvert.DeserializeObject<List<MemberAccount>>(json) ?? new List<MemberAccount>();
                }
                catch (Exception e)
                {
                    _log.Error("Failed to load member accounts from " + path + ".", e);
                    return new List<MemberAccount>();
                }
            }
        }

        // For changes: the file is read, changed and written under one lock, so two changes at
        // once can't lose one of them. And a file that exists but can't be read throws instead
        // of counting as empty - otherwise a passing read error on the network disk made
        // CreateMember write a members.json holding only the new account.
        public static void Update(string path, Action<List<MemberAccount>> mutate)
        {
            lock (_lock)
            {
                List<MemberAccount> accounts;
                if (!File.Exists(path))
                {
                    accounts = new List<MemberAccount>();
                }
                else
                {
                    accounts = JsonConvert.DeserializeObject<List<MemberAccount>>(File.ReadAllText(path))
                        ?? throw new InvalidDataException(path + " is empty or not a list of accounts - not overwriting it.");
                }

                mutate(accounts);
                Save(accounts, path);
            }
        }

        public static void Save(List<MemberAccount> accounts, string path)
        {
            var json = JsonConvert.SerializeObject(accounts, Formatting.Indented);

            // Write to a temp file on the same volume, then swap it in with a rename, so a crash
            // mid-write can't leave members.json truncated (File.WriteAllText truncates first).
            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

            lock (_lock)
            {
                File.WriteAllText(tempPath, json);
                try
                {
                    if (File.Exists(path))
                        File.Replace(tempPath, path, null);
                    else
                        File.Move(tempPath, path);
                }
                catch
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                    throw;
                }
            }
        }
    }
}
