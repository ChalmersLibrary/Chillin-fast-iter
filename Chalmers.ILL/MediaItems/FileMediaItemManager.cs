using System;
using System.Collections.Generic;
using System.IO;
using Chalmers.ILL.Configuration;
using Chalmers.ILL.Models;
using Newtonsoft.Json;

namespace Chalmers.ILL.MediaItems
{
    // Attachments as files under DataPath/media: the payload as "<id>" and the same four metadata
    // fields Blob Storage held (name, orderItemNodeId, createDate, contentType) as "<id>.meta.json".
    // Started as the isolated test server's fake for Blob Storage (fas 6) and replaced Blob Storage
    // in production too, so attachments live next to the order files - no storage account, no
    // connection string, no network dependency at runtime. Existing blobs are moved over by the
    // migration tool (Chalmers.ILL.Migration, --storage-connection-string), keeping their ids so
    // links already stored in the orders keep working.
    //
    // The meta file is the commit marker: both files are written to a temp name and renamed into
    // place, payload first, so a reader either sees a complete item or none. A crash between the
    // two renames leaves a payload without meta; DeleteOlderThan sweeps those up.
    public class FileMediaItemManager : IMediaItemManager
    {
        private const string MetaSuffix = ".meta.json";
        private const string TempSuffix = ".tmp";

        private static readonly log4net.ILog _log = log4net.LogManager.GetLogger(typeof(FileMediaItemManager));

        private readonly string _dataPath;
        private readonly string _baseUrl;

        public FileMediaItemManager(IChillinConfiguration config) : this(config.DataPath, config.BaseUrl)
        {
        }

        // The migration tool's way in: it has a data path but no app configuration.
        public FileMediaItemManager(string dataPath, string baseUrl = "")
        {
            _dataPath = dataPath;
            _baseUrl = baseUrl;
        }

        private string MediaDirectory => Path.Combine(_dataPath, "media");
        private string PayloadPath(string id) => Path.Combine(MediaDirectory, id);
        private string MetaPath(string id) => Path.Combine(MediaDirectory, id + MetaSuffix);

        public MediaItemModel CreateMediaItem(string name, int orderItemNodeId, string orderId, Stream data, string contentType)
        {
            var meta = new MediaItemMeta
            {
                Name = name,
                OrderItemNodeId = orderItemNodeId,
                CreateDate = DateTime.Now,
                ContentType = contentType
            };
            var id = Guid.NewGuid().ToString();

            data.Position = 0;
            Write(id, meta, data);
            return ToModel(id, meta);
        }

        // For the migration tool: stores an existing item under its existing id and creation date.
        // Overwrites an item with the same id, so a rerun of the migration is harmless.
        public void Import(Guid id, string name, int orderItemNodeId, DateTime createDate, string contentType, Stream data)
        {
            Write(id.ToString(), new MediaItemMeta
            {
                Name = name,
                OrderItemNodeId = orderItemNodeId,
                CreateDate = createDate,
                ContentType = contentType
            }, data);
        }

        public IList<MediaItemIdAndOrderItemId> DeleteOlderThan(DateTime date, Func<MediaItemIdAndOrderItemId, bool> unlink = null)
        {
            var ret = new List<MediaItemIdAndOrderItemId>();

            if (!Directory.Exists(MediaDirectory))
                return ret;

            foreach (var metaFile in Directory.GetFiles(MediaDirectory, "*" + MetaSuffix))
            {
                var id = Path.GetFileName(metaFile).Substring(0, Path.GetFileName(metaFile).Length - MetaSuffix.Length);
                MediaItemMeta meta;
                try
                {
                    meta = JsonConvert.DeserializeObject<MediaItemMeta>(File.ReadAllText(metaFile));
                }
                catch (Exception e)
                {
                    // One unreadable item doesn't stop the rest; it stays for someone to look at.
                    _log.Error("Media item " + id + " has an unreadable " + MetaSuffix + " - skipped.", e);
                    continue;
                }

                if (meta != null && meta.CreateDate < date)
                {
                    // The link goes first: a file deleted while its order still links to it is a
                    // dead link that no later run can find again.
                    var item = new MediaItemIdAndOrderItemId(id, meta.OrderItemNodeId);
                    if (unlink != null && !unlink(item))
                        continue;

                    ret.Add(item);
                    File.Delete(metaFile);
                    File.Delete(PayloadPath(id));
                }
            }

            // Leftovers from a write that never completed: temp files, and payloads whose meta was
            // never renamed into place. Neither is reachable, and neither belongs to a known order.
            foreach (var file in Directory.GetFiles(MediaDirectory))
            {
                var fileName = Path.GetFileName(file);
                var isTemp = fileName.EndsWith(TempSuffix, StringComparison.Ordinal);
                var isOrphanPayload = Guid.TryParse(fileName, out _) && !File.Exists(MetaPath(fileName));

                if ((isTemp || isOrphanPayload) && File.GetLastWriteTime(file) < date)
                    File.Delete(file);
            }

            return ret;
        }

        // Null when there is no such item - including any id that isn't a GUID, so the id from the
        // URL is never used to build a path to anything outside the media directory.
        public MediaItemModel GetOne(string id)
        {
            if (!Guid.TryParse(id, out var guid))
                return null;

            var normalizedId = guid.ToString();
            if (!File.Exists(MetaPath(normalizedId)) || !File.Exists(PayloadPath(normalizedId)))
                return null;

            var meta = JsonConvert.DeserializeObject<MediaItemMeta>(File.ReadAllText(MetaPath(normalizedId)));
            var model = ToModel(normalizedId, meta);
            model.Data = new MemoryStream(File.ReadAllBytes(PayloadPath(normalizedId)));
            return model;
        }

        private void Write(string id, MediaItemMeta meta, Stream data)
        {
            Directory.CreateDirectory(MediaDirectory);

            var payloadTemp = TempPath(PayloadPath(id));
            using (var file = File.Create(payloadTemp))
            {
                data.CopyTo(file);
            }
            File.Move(payloadTemp, PayloadPath(id), overwrite: true);

            var metaTemp = TempPath(MetaPath(id));
            File.WriteAllText(metaTemp, JsonConvert.SerializeObject(meta));
            File.Move(metaTemp, MetaPath(id), overwrite: true);
        }

        private static string TempPath(string path) => path + "." + Guid.NewGuid().ToString("N") + TempSuffix;

        private MediaItemModel ToModel(string id, MediaItemMeta meta) => new MediaItemModel
        {
            Id = id,
            Name = meta.Name,
            OrderItemNodeId = meta.OrderItemNodeId,
            Url = MediaItemUrlBuilder.Build(_baseUrl, id),
            CreateDate = meta.CreateDate,
            ContentType = meta.ContentType
        };

        private class MediaItemMeta
        {
            public string Name { get; set; }
            public int OrderItemNodeId { get; set; }
            public DateTime CreateDate { get; set; }
            public string ContentType { get; set; }
        }
    }
}
