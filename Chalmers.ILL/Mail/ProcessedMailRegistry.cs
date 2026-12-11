using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Chalmers.ILL.Mail
{
    // The mailbox ids of mails whose order has already been created or updated. Archiving the
    // mail (moving it out of the inbox) is a separate step after that; when it fails - Graph
    // throttling, a timeout - the mail stays in the inbox and is read again at the next poll.
    // Without this, that next poll made the order a second time (or logged the reply twice).
    // With it, the mail is only archived again.
    //
    // One line per mail, "id<TAB>yyyy-MM-dd", under DataPath. Kept for 60 days: a mail that
    // still can't be archived after that is long since someone's manual concern.
    public class ProcessedMailRegistry
    {
        private static readonly TimeSpan KeepFor = TimeSpan.FromDays(60);

        private readonly string _path;
        private readonly object _lock = new object();

        public ProcessedMailRegistry(string dataPath)
        {
            _path = Path.Combine(dataPath, "mail-processed.txt");
        }

        public bool Contains(string mailId)
        {
            if (string.IsNullOrEmpty(mailId))
                return false;
            lock (_lock)
            {
                return Read().ContainsKey(mailId);
            }
        }

        public void Add(string mailId)
        {
            if (string.IsNullOrEmpty(mailId))
                return;
            lock (_lock)
            {
                var entries = Read();
                entries[mailId] = DateTime.Now.Date;
                var cutoff = DateTime.Now.Date - KeepFor;
                var lines = entries.Where(e => e.Value >= cutoff)
                    .Select(e => e.Key + "\t" + e.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                var tempPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(tempPath, lines);
                if (File.Exists(_path))
                    File.Replace(tempPath, _path, null);
                else
                    File.Move(tempPath, _path);
            }
        }

        private Dictionary<string, DateTime> Read()
        {
            var entries = new Dictionary<string, DateTime>();
            if (!File.Exists(_path))
                return entries;
            foreach (var line in File.ReadAllLines(_path))
            {
                var parts = line.Split('\t');
                if (parts.Length == 2 && DateTime.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    entries[parts[0]] = date;
            }
            return entries;
        }
    }
}
