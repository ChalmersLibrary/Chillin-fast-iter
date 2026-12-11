using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using Chalmers.ILL.Controllers.SurfaceControllers;
using Chalmers.ILL.MediaItems;
using Chalmers.ILL.Models;
using Chalmers.ILL.Tests.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.MediaItems
{
    // Characterization tests for the file-based attachment storage. It was the isolated test
    // server's fake for Blob Storage; it now backs production too (attachments under
    // DataPath/media instead of Azure Blob Storage). Tested through MediaItemSurfaceController where
    // the behavior is user-visible, so the tests don't depend on the on-disk layout.
    [TestClass]
    public class FileMediaItemManagerTest
    {
        private const string BaseUrl = "https://chillin.example/";

        private static FileMediaItemManager CreateManager(out string dataPath)
        {
            dataPath = Path.Combine(Path.GetTempPath(), "chillin-filemediaitemmanager-test-" + Guid.NewGuid());
            return new FileMediaItemManager(new StubChillinConfiguration { DataPath = dataPath, BaseUrl = BaseUrl });
        }

        private static FileMediaItemManager CreateManager() => CreateManager(out _);

        private static MediaItemModel Create(FileMediaItemManager manager, string name = "Ärende åäö.pdf", int nodeId = 42, byte[] data = null) =>
            manager.CreateMediaItem(name, nodeId, "ORD-1", new MemoryStream(data ?? new byte[] { 1, 2, 3 }), "application/pdf");

        private static MediaItemSurfaceController Controller(FileMediaItemManager manager)
        {
            var controller = new MediaItemSurfaceController(manager);
            var httpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "testuser") }, "TestAuth"))
            };
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return controller;
        }

        private static bool IsNotFoundResponse(ActionResult result) =>
            result is JsonResult json && json.Value is ResultResponse response && !response.Success;

        [TestMethod]
        public void CreateMediaItem_ReturnsMetadataAndUrlUnderTheLegacySurfaceRoute()
        {
            var created = Create(CreateManager());

            Assert.IsTrue(Guid.TryParse(created.Id, out _), "Id ska vara en GUID: " + created.Id);
            Assert.AreEqual("Ärende åäö.pdf", created.Name);
            Assert.AreEqual(42, created.OrderItemNodeId);
            Assert.AreEqual("application/pdf", created.ContentType);
            Assert.AreEqual(BaseUrl + "umbraco/surface/MediaItemSurface/GetMediaItem/" + created.Id, created.Url);
            Assert.IsTrue((DateTime.Now - created.CreateDate).Duration() < TimeSpan.FromMinutes(1));
        }

        [TestMethod]
        public void GetMediaItem_ServesTheStoredBytesWithNameAndContentType()
        {
            var manager = CreateManager();
            var created = Create(manager, data: new byte[] { 9, 8, 7, 6 });
            var controller = Controller(manager);

            var result = controller.GetMediaItem(created.Id) as FileStreamResult;

            Assert.IsNotNull(result);
            Assert.AreEqual("application/pdf", result.ContentType);
            using var copy = new MemoryStream();
            result.FileStream.CopyTo(copy);
            CollectionAssert.AreEqual(new byte[] { 9, 8, 7, 6 }, copy.ToArray());
            StringAssert.Contains(controller.Response.Headers["Content-Disposition"].ToString(), "inline");
        }

        [TestMethod]
        public void GetOne_RoundTripsAllMetadata()
        {
            var manager = CreateManager();
            var created = Create(manager);

            var fetched = manager.GetOne(created.Id);

            Assert.AreEqual(created.Id, fetched.Id);
            Assert.AreEqual(created.Name, fetched.Name);
            Assert.AreEqual(created.OrderItemNodeId, fetched.OrderItemNodeId);
            Assert.AreEqual(created.ContentType, fetched.ContentType);
            Assert.AreEqual(created.Url, fetched.Url);
            Assert.AreEqual(created.CreateDate, fetched.CreateDate);
        }

        [TestMethod]
        public void GetMediaItem_UnknownId_ReturnsJsonError()
        {
            var manager = CreateManager();
            Create(manager);

            Assert.IsTrue(IsNotFoundResponse(Controller(manager).GetMediaItem(Guid.NewGuid().ToString())));
        }

        [TestMethod]
        public void DeleteOlderThan_DeletesOnlyOlderItemsAndReportsTheirOrders()
        {
            var manager = CreateManager();
            var first = Create(manager, nodeId: 10);
            var second = Create(manager, nodeId: 20);

            var none = manager.DeleteOlderThan(DateTime.Now.AddMinutes(-5));
            Assert.AreEqual(0, none.Count);
            Assert.IsNotNull(manager.GetOne(first.Id));

            var deleted = manager.DeleteOlderThan(DateTime.Now.AddMinutes(5));

            CollectionAssert.AreEquivalent(
                new[] { first.Id + ":10", second.Id + ":20" },
                deleted.Select(d => d.MediaItemId + ":" + d.OrderItemId).ToArray());
            Assert.IsTrue(IsNotFoundResponse(Controller(manager).GetMediaItem(first.Id)));
        }

        [TestMethod]
        public void DeleteOlderThan_AnItemWhoseLinkIsNotRemoved_IsKept()
        {
            var manager = CreateManager();
            var kept = Create(manager, nodeId: 10);
            var deleted = Create(manager, nodeId: 20);

            var result = manager.DeleteOlderThan(DateTime.Now.AddMinutes(5), item => item.OrderItemId != 10);

            CollectionAssert.AreEqual(new[] { deleted.Id }, result.Select(d => d.MediaItemId).ToArray());
            Assert.IsNotNull(manager.GetOne(kept.Id));
            Assert.IsNull(manager.GetOne(deleted.Id));
        }

        [TestMethod]
        public void DeleteOlderThan_AnUnreadableMetaFile_DoesNotStopTheRest()
        {
            var manager = CreateManager(out var dataPath);
            var broken = Create(manager, nodeId: 10);
            var old = Create(manager, nodeId: 20);
            File.WriteAllText(Directory.GetFiles(dataPath, broken.Id + ".meta.json", SearchOption.AllDirectories).Single(), "{ not json");

            var result = manager.DeleteOlderThan(DateTime.Now.AddMinutes(5));

            CollectionAssert.AreEqual(new[] { old.Id }, result.Select(d => d.MediaItemId).ToArray());
        }

        // The id comes straight from the URL - nothing but a GUID may reach a file path.
        [DataTestMethod]
        [DataRow("../members")]
        [DataRow("..%2Fmembers")]
        [DataRow("/etc/passwd")]
        [DataRow("")]
        [DataRow(null)]
        public void GetMediaItem_IdThatIsNotAGuid_ReturnsJsonErrorWithoutTouchingOtherFiles(string id)
        {
            var manager = CreateManager(out var dataPath);
            Create(manager);
            File.WriteAllText(Path.Combine(dataPath, "members"), "secret");
            File.WriteAllText(Path.Combine(dataPath, "members.meta.json"), "{\"Name\":\"x\",\"ContentType\":\"text/plain\"}");

            Assert.IsNull(manager.GetOne(id));
            Assert.IsTrue(IsNotFoundResponse(Controller(manager).GetMediaItem(id)));
        }

        [TestMethod]
        public void GetOne_AcceptsTheIdInAnyGuidFormat()
        {
            var manager = CreateManager();
            var created = Create(manager);

            var fetched = manager.GetOne(created.Id.ToUpperInvariant());

            Assert.IsNotNull(fetched);
            Assert.AreEqual(created.Id, fetched.Id);
        }

        [TestMethod]
        public void CreateMediaItem_LeavesNoTempFilesBehind()
        {
            var manager = CreateManager(out var dataPath);
            var created = Create(manager);

            CollectionAssert.AreEquivalent(
                new[] { created.Id, created.Id + ".meta.json" },
                Directory.GetFiles(Path.Combine(dataPath, "media")).Select(Path.GetFileName).ToArray());
        }

        // A crash between writing the payload and the meta file leaves a payload nothing can reach.
        [TestMethod]
        public void DeleteOlderThan_SweepsUpOldUnfinishedWritesButKeepsRecentOnes()
        {
            var manager = CreateManager(out var dataPath);
            var kept = Create(manager);
            var media = Path.Combine(dataPath, "media");
            var oldOrphan = Path.Combine(media, Guid.NewGuid().ToString());
            var oldTemp = Path.Combine(media, Guid.NewGuid() + ".meta.json." + Guid.NewGuid().ToString("N") + ".tmp");
            var recentOrphan = Path.Combine(media, Guid.NewGuid().ToString());
            foreach (var file in new[] { oldOrphan, oldTemp, recentOrphan })
                File.WriteAllText(file, "x");
            File.SetLastWriteTime(oldOrphan, DateTime.Now.AddDays(-40));
            File.SetLastWriteTime(oldTemp, DateTime.Now.AddDays(-40));

            var deleted = manager.DeleteOlderThan(DateTime.Now.AddDays(-30));

            Assert.AreEqual(0, deleted.Count);
            Assert.IsFalse(File.Exists(oldOrphan));
            Assert.IsFalse(File.Exists(oldTemp));
            Assert.IsTrue(File.Exists(recentOrphan));
            Assert.IsNotNull(manager.GetOne(kept.Id));
        }

        [TestMethod]
        public void Import_KeepsIdAndCreateDate_AndOverwritesOnRerun()
        {
            var manager = CreateManager();
            var id = Guid.NewGuid();
            var createDate = new DateTime(2026, 10, 1, 12, 30, 0, DateTimeKind.Local);

            manager.Import(id, "gammal.pdf", 7, createDate, "application/pdf", new MemoryStream(new byte[] { 1 }));
            manager.Import(id, "gammal.pdf", 7, createDate, "application/pdf", new MemoryStream(new byte[] { 2, 3 }));

            var fetched = manager.GetOne(id.ToString());
            Assert.AreEqual(BaseUrl + "umbraco/surface/MediaItemSurface/GetMediaItem/" + id, fetched.Url);
            Assert.AreEqual(createDate, fetched.CreateDate);
            CollectionAssert.AreEqual(new byte[] { 2, 3 }, ((MemoryStream)fetched.Data).ToArray());
            Assert.AreEqual(1, manager.DeleteOlderThan(new DateTime(2026, 10, 2)).Count);
        }

        [TestMethod]
        public void DeleteOlderThan_NothingStoredYet_ReturnsEmpty()
        {
            Assert.AreEqual(0, CreateManager().DeleteOlderThan(DateTime.Now).Count);
        }
    }
}
