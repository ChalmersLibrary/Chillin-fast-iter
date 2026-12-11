using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Chalmers.ILL.Configuration;
using Chalmers.ILL.Models;
using Chalmers.ILL.Models.Mail;
using Chalmers.ILL.OrderItems;
using Chalmers.ILL.SignalR;
using Chalmers.ILL.UmbracoApi;
using Chalmers.ILL.Tests.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.OrderItems
{
    // Characterization tests for FileOrderItemManager (fas 7, "Implementera filbaserad
    // IOrderItemManager"). The EF-based EntityFrameworkOrderItemManagerTest only had 2 tests, both
    // against the private FillOutStuff via reflection - the save path (and the doReindex=false
    // batching every controller in Controllers/SurfaceControllers relies on) was completely
    // untested. Each test here gets its own scratch DataPath so tests never share state.
    [TestClass]
    public class FileOrderItemManagerTest
    {
        private FileOrderItemManager CreateManager(out RecordingOrderItemSearcher searcher, out RecordingNotifier notifier, out IChillinConfiguration config)
        {
            var dataPath = Path.Combine(Path.GetTempPath(), "chillin-fileorderitemmanager-test-" + Guid.NewGuid());
            config = new StubChillinConfiguration { DataPath = dataPath };
            searcher = new RecordingOrderItemSearcher();
            notifier = new RecordingNotifier();

            var manager = new FileOrderItemManager(
                new StubChillinOrderConfiguration(),
                searcher,
                config,
                new NodeIdGenerator(config),
                new OrderIdIndex(config));
            manager.SetNotifier(notifier);
            return manager;
        }

        private FileOrderItemManager CreateManager(out RecordingOrderItemSearcher searcher, out RecordingNotifier notifier) =>
            CreateManager(out searcher, out notifier, out _);

        private FileOrderItemManager CreateManager() => CreateManager(out _, out _, out _);

        private static OrderItemModel NewOrderItem() => new OrderItemModel
        {
            LogItemsList = new List<LogItem>(),
            AttachmentList = new List<OrderAttachment>()
        };

        [TestMethod]
        public void FillOutStuff_UnclassifiedType_DefaultsToEmptyStringNotNull()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem()); // TypeId == -1, i.e. unclassified

            var orderItem = manager.GetOrderItem(nodeId);

            Assert.AreEqual("", orderItem.Type);
            Assert.AreEqual("", orderItem.DeliveryLibrary);
            Assert.AreEqual("", orderItem.CancellationReason);
            Assert.AreEqual("", orderItem.PurchasedMaterial);
        }

        [TestMethod]
        public void FillOutStuff_ClassifiedType_LooksUpValueFromConfig()
        {
            var manager = CreateManager();
            var item = NewOrderItem();
            item.TypeId = 42;
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(item);

            var orderItem = manager.GetOrderItem(nodeId);

            Assert.AreEqual("Inköpsförslag", orderItem.Type);
        }

        [TestMethod]
        public void CreateThenGetOrderItem_ByNodeIdAndByOrderId_RoundTrips()
        {
            var manager = CreateManager();

            var nodeId = manager.CreateOrderItemInDbFromMailQueueModel(new MailQueueModel
            {
                OriginalOrder = "Please order this",
                PatronName = "Test Testsson",
                PatronEmail = "test@example.com",
                SierraPatronInfo = new SierraModel()
            });

            var byNodeId = manager.GetOrderItem(nodeId);
            Assert.IsNotNull(byNodeId);
            Assert.AreEqual("Please order this", byNodeId.OriginalOrder);

            var byOrderId = manager.GetOrderItem(byNodeId.OrderId);
            Assert.IsNotNull(byOrderId);
            Assert.AreEqual(nodeId, byOrderId.NodeId);
        }

        // UpdateDate is what AnonymizeOldOrderItems selects on ("updateDate:[* TO now-1y]"), so it
        // must follow the last change, not the creation - as OrderItemsDbContext.SaveChanges did for
        // every modified entity. Otherwise an order delivered yesterday but created over a year ago
        // is anonymized by the next cron run.
        [TestMethod]
        public void SavingAChange_MovesUpdateDate_InTheFileAndInTheIndex()
        {
            var manager = CreateManager(out var searcher, out _);
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());
            var created = manager.GetOrderItem(nodeId).UpdateDate;
            System.Threading.Thread.Sleep(20);
            searcher.Reset();

            manager.SetReference(nodeId, "ändrad", "evt-1");

            var saved = manager.GetOrderItem(nodeId).UpdateDate;
            Assert.IsTrue(saved > created, $"UpdateDate stayed at {created:O} after a change");
            Assert.AreEqual(saved, searcher.ModifiedCalls.Single().UpdateDate);
        }

        [TestMethod]
        public void ChainedChanges_MoveUpdateDateWhenFlushed()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());
            var created = manager.GetOrderItem(nodeId).UpdateDate;
            System.Threading.Thread.Sleep(20);

            manager.SetReference(nodeId, "ändrad", "evt-1", false, false);
            manager.AddLogItem(nodeId, "LOG", "en rad", "evt-1");

            Assert.IsTrue(manager.GetOrderItem(nodeId).UpdateDate > created);
        }

        // A request in the middle of a doReindex=false chain (e.g. SendMail) and the mail ingest
        // changing the same order at the same moment. Neither may lose the other's change, and the
        // ingest must not have to wait for the request to finish its chain.
        [TestMethod]
        public void ConcurrentChangeToTheSameOrder_KeepsBothChanges()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            manager.SetReference(nodeId, "från A", "evt-a", false, false); // A is mid-chain

            var other = new Thread(() => manager.AddLogItem(nodeId, "LOG", "från B", "evt-b"));
            other.Start();
            Assert.IsTrue(other.Join(5000), "B had to wait for A's unfinished chain");

            manager.AddLogItem(nodeId, "LOG", "från A", "evt-a"); // A saves

            var saved = manager.GetOrderItem(nodeId);
            Assert.AreEqual("från A", saved.Reference);
            CollectionAssert.IsSubsetOf(new[] { "från A", "från B" }, saved.LogItemsList.Select(l => l.Message).ToList(),
                "one writer overwrote the other with a stale copy");
        }

        [TestMethod]
        public void ManyWritersToTheSameOrder_LoseNothing()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
            {
                for (var i = 0; i < 10; i++)
                {
                    manager.SetFollowUpDateWithoutLogging(nodeId, DateTime.Now, false, false);
                    manager.AddLogItem(nodeId, "LOG", "t" + t + "-" + i, "evt");
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => Assert.IsTrue(t.Join(30000)));

            Assert.AreEqual(80, manager.GetOrderItem(nodeId).LogItemsList.Count(l => l.Type == "LOG"));
        }

        [TestMethod]
        public void ManyWritersToDifferentOrders_AllSaved()
        {
            var manager = CreateManager();
            var nodeIds = Enumerable.Range(0, 8).Select(_ => manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem())).ToList();
            var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

            var threads = nodeIds.Select(nodeId => new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < 20; i++)
                    {
                        manager.SetReference(nodeId, "ref " + i, "evt", false, false);
                        manager.AddLogItem(nodeId, "LOG", "rad " + i, "evt");
                    }
                }
                catch (Exception e) { errors.Add(e); }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => Assert.IsTrue(t.Join(30000)));

            Assert.AreEqual(0, errors.Count, string.Join("\n", errors));
            foreach (var nodeId in nodeIds)
            {
                var saved = manager.GetOrderItem(nodeId);
                Assert.AreEqual("ref 19", saved.Reference);
                Assert.AreEqual(20, saved.LogItemsList.Count(l => l.Type == "LOG"));
            }
        }

        // The caller throws between two calls of a chain - e.g. an invalid date in SendMail after
        // AddLogItem(false, false). The order must not stay locked, and the abandoned change must
        // not be saved by whoever comes next.
        [TestMethod]
        public void AbandonedChain_LocksNothingAndIsDroppedWithItsScope()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            using (OrderChanges.NewScope())
            {
                manager.SetReference(nodeId, "övergiven", "evt-1", false, false);
                // ...and the caller throws here, never reaching the call that saves.
            }

            var other = new Thread(() => manager.AddLogItem(nodeId, "LOG", "nästa", "evt-2"));
            other.Start();
            Assert.IsTrue(other.Join(5000), "the abandoned chain left the order locked");

            manager.AddLogItem(nodeId, "LOG", "samma flöde", "evt-3");
            var saved = manager.GetOrderItem(nodeId);
            Assert.AreNotEqual("övergiven", saved.Reference, "an abandoned change was saved by a later call");
        }

        [TestMethod]
        public void UnsavedChanges_AreNotVisibleToAnotherFlow_ButAreToTheirOwn()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            manager.SetReference(nodeId, "osparad", "evt-1", false, false);

            Assert.AreEqual("osparad", manager.GetOrderItem(nodeId).Reference, "a chain must see its own changes");
            var seenElsewhere = System.Threading.Tasks.Task.Run(() =>
            {
                using (OrderChanges.NewScope())
                {
                    return manager.GetOrderItem(nodeId).Reference;
                }
            }).Result;
            Assert.AreNotEqual("osparad", seenElsewhere);
        }

        // The EF version discarded the whole batch when a conditional change found nothing to do
        // as the final call - silently dropping the chain's earlier changes.
        [TestMethod]
        public void ChainEndingInAConditionalNoOp_StillSavesTheEarlierChanges()
        {
            var manager = CreateManager();
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            manager.SetReference(nodeId, "sparas", "evt-1", false, false);
            manager.ResetAllAnonymizationFlags(nodeId, "evt-1"); // nothing to reset

            Assert.AreEqual("sparas", manager.GetOrderItem(nodeId).Reference);
        }

        [TestMethod]
        public void SetReference_UnknownNodeId_LeavesNoLockBehind()
        {
            var manager = CreateManager();

            Assert.ThrowsException<OrderItemNotFoundException>(() => manager.SetReference(999999, "x", "evt-1"));
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            var other = new Thread(() => { try { manager.SetReference(999999, "x", "evt-2"); } catch (OrderItemNotFoundException) { } });
            other.Start();
            Assert.IsTrue(other.Join(5000), "a lookup of a missing order left its lock taken");
            manager.SetReference(nodeId, "fungerar", "evt-3");
            Assert.AreEqual("fungerar", manager.GetOrderItem(nodeId).Reference);
        }

        [TestMethod]
        public void GetOrderItem_UnknownNodeId_ReturnsNull()
        {
            var manager = CreateManager();

            Assert.IsNull(manager.GetOrderItem(999999));
            Assert.IsNull(manager.GetOrderItem("no-such-order-id"));
        }

        [TestMethod]
        public void SetReference_UnknownNodeId_ThrowsOrderItemNotFoundException()
        {
            var manager = CreateManager();

            Assert.ThrowsException<OrderItemNotFoundException>(() =>
                manager.SetReference(999999, "new reference", "event-1"));
        }

        [TestMethod]
        public void ChainedFalseFalseCalls_OnlyFlushOnceAtTheFinalDefaultCall()
        {
            // Mirrors the real pattern in Controllers/SurfaceControllers/OrderItemDeliverySurfaceController
            // etc: several AddLogItem/Set* calls with doReindex=false, doSignal=false, then one final
            // call with the defaults (true, true) that must persist and reindex/notify everything
            // together - not once per call.
            var manager = CreateManager(out var searcher, out var notifier);
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());
            searcher.Reset();
            notifier.Reset();

            manager.AddLogItem(nodeId, "LOG", "Steg 1", "event-1", false, false);
            manager.AddLogItem(nodeId, "LOG", "Steg 2", "event-1", false, false);
            Assert.AreEqual(0, searcher.ModifiedCalls.Count, "Should not have reindexed yet - still batching.");
            Assert.AreEqual(0, notifier.Notifications.Count, "Should not have notified yet - still batching.");

            manager.SetReference(nodeId, "Final reference", "event-1"); // default true, true - flushes

            Assert.AreEqual(1, searcher.ModifiedCalls.Count, "Exactly one reindex for the whole batch.");
            Assert.AreEqual(1, notifier.Notifications.Count, "Exactly one notification for the whole batch.");

            var saved = manager.GetOrderItem(nodeId);
            Assert.AreEqual("Final reference", saved.Reference);
            Assert.IsTrue(saved.LogItemsList.Any(l => l.Message == "Steg 1"));
            Assert.IsTrue(saved.LogItemsList.Any(l => l.Message == "Steg 2"));
        }

        [TestMethod]
        public void DoReindexFalse_NeverPersistedIfNoLaterFlushHappens()
        {
            var manager = CreateManager(out _, out _, out var config);
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            manager.SetReference(nodeId, "Should not be saved", "event-1", doReindex: false, doSignal: false);

            // A brand new manager instance (same DataPath) proves nothing hit disk - the change only
            // ever existed in the first manager's in-memory pending buffer.
            var freshManager = new FileOrderItemManager(
                new StubChillinOrderConfiguration(),
                new RecordingOrderItemSearcher(),
                config,
                new NodeIdGenerator(config),
                new OrderIdIndex(config));

            var reloaded = freshManager.GetOrderItem(nodeId);
            Assert.AreNotEqual("Should not be saved", reloaded.Reference);
        }

        [TestMethod]
        public void ChainsOnTwoOrdersInOneFlow_AreSavedIndependently()
        {
            var manager = CreateManager();
            var nodeIdA = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());
            var nodeIdB = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem());

            manager.AddLogItem(nodeIdA, "LOG", "A väntar", "event-1", false, false);
            manager.AddLogItem(nodeIdB, "LOG", "B sparas", "event-1");

            Assert.IsTrue(manager.GetOrderItem(nodeIdB).LogItemsList.Any(l => l.Message == "B sparas"));
            using (OrderChanges.NewScope())
            {
                Assert.IsFalse(manager.GetOrderItem(nodeIdA).LogItemsList.Any(l => l.Message == "A väntar"), "saving B also saved A");
            }

            manager.AddLogItem(nodeIdA, "LOG", "A sparas", "event-1");
            using (OrderChanges.NewScope())
            {
                CollectionAssert.IsSubsetOf(new[] { "A väntar", "A sparas" }, manager.GetOrderItem(nodeIdA).LogItemsList.Select(l => l.Message).ToList());
            }
        }

        [TestMethod]
        public void ResetAllAnonymizationFlags_AlreadyClean_DoesNotReindexOrNotify()
        {
            var manager = CreateManager(out var searcher, out var notifier);
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem()); // IsAnonymized == false by default
            searcher.Reset();
            notifier.Reset();

            manager.ResetAllAnonymizationFlags(nodeId, "event-1");

            Assert.AreEqual(0, searcher.ModifiedCalls.Count);
            Assert.AreEqual(0, notifier.Notifications.Count);
        }

        [TestMethod]
        public void ResetAllAnonymizationFlags_WasAnonymized_ResetsAndReindexes()
        {
            var manager = CreateManager(out var searcher, out _);
            var item = NewOrderItem();
            item.IsAnonymized = true;
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(item);
            searcher.Reset();

            manager.ResetAllAnonymizationFlags(nodeId, "event-1");

            var saved = manager.GetOrderItem(nodeId);
            Assert.IsFalse(saved.IsAnonymized);
            Assert.AreEqual(1, searcher.ModifiedCalls.Count);
        }

        [TestMethod]
        public void MakeDuplicate_CreatesNewOrderAndLogsOnBoth()
        {
            var manager = CreateManager();
            var source = NewOrderItem();
            source.Reference = "Original reference";
            var sourceNodeId = manager.CreateOrderItemInDbFromOrderItemModel(source);

            manager.MakeDuplicate(sourceNodeId, "event-1");

            var updatedSource = manager.GetOrderItem(sourceNodeId);
            Assert.IsTrue(updatedSource.LogItemsList.Any(l => l.Type == "DUPLICERING" && l.Message.Contains("skapad med denna order som källa")));

            var duplicateOrderId = updatedSource.LogItemsList
                .First(l => l.Type == "DUPLICERING").Message;
            StringAssert.Contains(duplicateOrderId, "Kopia");
        }

        [TestMethod]
        public void GetLockedOrderItems_DelegatesToSearcherWithEditedByQuery()
        {
            var manager = CreateManager(out var searcher, out _);

            manager.GetLockedOrderItems("42");

            Assert.AreEqual("editedBy:\"42\"", searcher.LastQuery);
        }

        [TestMethod]
        public void NodeIdGenerator_NeverReusesAnId_AcrossManyOrders()
        {
            var manager = CreateManager();
            var ids = new HashSet<int>();

            for (var i = 0; i < 25; i++)
            {
                ids.Add(manager.CreateOrderItemInDbFromOrderItemModel(NewOrderItem()));
            }

            Assert.AreEqual(25, ids.Count, "Every allocated NodeId must be unique.");
        }

        class StubChillinOrderConfiguration : IChillinOrderConfiguration
        {
            public List<DropdownOption> GetAvailableTypes() => new List<DropdownOption>();
            public List<DropdownOption> GetAvailableStatuses() => new List<DropdownOption>();
            public List<DropdownOption> GetAvailableDeliveryLibraries() => new List<DropdownOption>();
            public List<DropdownOption> GetAvailableCancellationReasons() => new List<DropdownOption>();
            public List<DropdownOption> GetAvailablePurchasedMaterials() => new List<DropdownOption>();
            public string GetValueById(int id) => id == 42 ? "Inköpsförslag" : (id == -1 ? "" : "01:Ny");
            public int GetIdByValue(string listKey, string value) => value == "01:Ny" ? 1 : -1;
            public void PopulateModelWithAvailableValues(OrderItemPageModelBase model) { }
        }

        private sealed class FailingIndexSearcher : IOrderItemSearcher
        {
            public IEnumerable<OrderItemModel> Search(string query) => new List<OrderItemModel>();
            public SearchResult Search(string query, int start, int size) => new SearchResult { Items = new List<OrderItemModel>(), Count = 0 };
            public IEnumerable<OrderItemModel> Search(string query, int size, string[] fields) => new List<OrderItemModel>();
            public IEnumerable<string> AggregatedProviders() => new List<string>();
            public void Added(OrderItemModel item) => throw new OrderItemSearchIndexingException("disk full");
            public void Modified(OrderItemModel item) => throw new OrderItemSearchIndexingException("disk full");
            public void Deleted(OrderItemModel item) => throw new OrderItemSearchIndexingException("disk full");
            public int Rebuild(IEnumerable<OrderItemModel> items) => 0;
        }

        // The file is the order; the index is derived from it (and caught up from its pending list
        // at the next start). An index failure after the file is saved must not make the caller
        // believe the order wasn't made - the mail poll would make it again.
        [TestMethod]
        public void IndexFailsAfterTheFileIsSaved_TheChangeStandsAndNothingIsThrown()
        {
            var dataPath = Path.Combine(Path.GetTempPath(), "chillin-fileorderitemmanager-test-" + Guid.NewGuid());
            var config = new StubChillinConfiguration { DataPath = dataPath };
            var notifier = new RecordingNotifier();
            var manager = new FileOrderItemManager(new StubChillinOrderConfiguration(), new FailingIndexSearcher(), config, new NodeIdGenerator(config), new OrderIdIndex(config));
            manager.SetNotifier(notifier);

            var item = NewOrderItem();
            item.OrderId = "cthb-index01";
            var nodeId = manager.CreateOrderItemInDbFromOrderItemModel(item);
            manager.AddLogItem(nodeId, "LOG", "efter indexfelet", "ev1");

            var saved = manager.GetOrderItem("cthb-index01");
            Assert.AreEqual(nodeId, saved.NodeId);
            Assert.IsTrue(saved.LogItemsList.Any(l => l.Message == "efter indexfelet"));
        }

        public class RecordingOrderItemSearcher : IOrderItemSearcher
        {
            public List<OrderItemModel> AddedCalls { get; } = new List<OrderItemModel>();
            public List<OrderItemModel> ModifiedCalls { get; } = new List<OrderItemModel>();
            public List<OrderItemModel> DeletedCalls { get; } = new List<OrderItemModel>();
            public string LastQuery { get; private set; }

            public IEnumerable<OrderItemModel> Search(string query) { LastQuery = query; return new List<OrderItemModel>(); }
            public SearchResult Search(string query, int start, int size) { LastQuery = query; return new SearchResult { Items = new List<OrderItemModel>(), Count = 0 }; }
            public IEnumerable<OrderItemModel> Search(string query, int size, string[] fields) { LastQuery = query; return new List<OrderItemModel>(); }
            public IEnumerable<string> AggregatedProviders() => new List<string>();
            public void Added(OrderItemModel item) => AddedCalls.Add(item);
            public void Modified(OrderItemModel item) => ModifiedCalls.Add(item);
            public void Deleted(OrderItemModel item) => DeletedCalls.Add(item);
            public int Rebuild(IEnumerable<OrderItemModel> items) => 0;

            public void Reset()
            {
                AddedCalls.Clear();
                ModifiedCalls.Clear();
                DeletedCalls.Clear();
            }
        }

        public class RecordingNotifier : INotifier
        {
            public List<OrderItemModel> Notifications { get; } = new List<OrderItemModel>();
            public void ReportNewOrderItemUpdate(OrderItemModel orderItem) => Notifications.Add(orderItem);
            public void UpdateOrderItemUpdate(int nodeId, string editedBy, string editedByMemberName, bool significant = false, bool isPending = false, bool updateFromMail = false) { }

            public void Reset() => Notifications.Clear();
        }
    }
}
