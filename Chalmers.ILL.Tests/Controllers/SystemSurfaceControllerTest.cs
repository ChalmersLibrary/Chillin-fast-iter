using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Chalmers.ILL.Controllers.SurfaceControllers;
using Chalmers.ILL.Mail;
using Chalmers.ILL.Models;
using Chalmers.ILL.OrderItems;
using Chalmers.ILL.Tests.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Controllers
{
    // The cron jobs while the search index is being rebuilt in the background: they'd only see
    // part of the orders, so they wait for it instead.
    [TestClass]
    public class SystemSurfaceControllerTest
    {
        private static SystemSurfaceController NewController(IOrderItemSearcher searcher, IAutomaticMailSendingEngine mail)
        {
            var controller = new SystemSurfaceController(null, null, null, null, null, searcher, mail, new StubChillinConfiguration());
            var context = new DefaultHttpContext();
            context.Request.Host = new HostString("localhost");
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            return controller;
        }

        [TestMethod]
        public void Update_WhileTheIndexIsRebuilt_SearchesNothing()
        {
            var searcher = new RebuildingSearcher();

            var result = (JsonResult)NewController(searcher, new RecordingMailEngine()).Update();

            Assert.AreEqual(0, searcher.Searches);
            Assert.AreEqual(0, ((List<SourcePollingResult>)result.Value).Count);
        }

        [TestMethod]
        public void SendOutAutomaticMails_WhileTheIndexIsRebuilt_SendsNothingAndSaysWhy()
        {
            var mail = new RecordingMailEngine();

            var result = (JsonResult)NewController(new RebuildingSearcher(), mail).SendOutAutomaticMailsThatAreDue();
            var response = (ResultResponseWithData)result.Value;

            Assert.AreEqual(0, mail.SendCalls);
            Assert.IsFalse(response.Success);
            StringAssert.Contains(response.Message, "Sökindexet byggs om");
        }

        private static SystemSurfaceController NewController(IOrderItemManager manager, IOrderItemSearcher searcher, ISourceFactory sources, IAutomaticMailSendingEngine mail)
        {
            var controller = new SystemSurfaceController(manager, new Chalmers.ILL.Tests.OrderItems.FileOrderItemManagerTest.RecordingNotifier(), null,
                new Chalmers.ILL.UmbracoApi.ChillinOrderConfiguration(), sources, searcher, mail, new StubChillinConfiguration());
            var context = new DefaultHttpContext();
            context.Request.Host = new HostString("localhost");
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            return controller;
        }

        // A slow poll, the cron server retrying after its timeout, or the manual button: a second
        // run while the first is still going would read the same mail and make the same orders.
        [TestMethod]
        public void Update_WhileThePreviousRunIsStillGoing_DoesNotRunAgain()
        {
            var source = new BlockingSource();
            var sources = new StubSources(source);
            var first = new Thread(() => NewController(null, new EmptySearcher(), sources, new RecordingMailEngine()).Update());
            first.Start();
            Assert.IsTrue(source.Started.Wait(5000), "the first run never reached the mail poll");

            try
            {
                NewController(null, new EmptySearcher(), sources, new RecordingMailEngine()).Update();
                Assert.AreEqual(1, source.Polls, "the second run polled the mailbox while the first was still at it");
            }
            finally
            {
                source.Release.Set();
                Assert.IsTrue(first.Join(5000));
            }

            NewController(null, new EmptySearcher(), sources, new RecordingMailEngine()).Update();
            Assert.AreEqual(2, source.Polls, "a run after the first had finished should poll again");
        }

        [TestMethod]
        public void SendOutAutomaticMails_WhileThePreviousRunIsStillGoing_SendsNothing()
        {
            var mail = new BlockingMailEngine();
            var first = new Thread(() => NewController(null, new EmptySearcher(), new StubSources(), mail).SendOutAutomaticMailsThatAreDue());
            first.Start();
            Assert.IsTrue(mail.Started.Wait(5000));

            try
            {
                var second = (ResultResponseWithData)((JsonResult)NewController(null, new EmptySearcher(), new StubSources(), mail).SendOutAutomaticMailsThatAreDue()).Value;
                Assert.AreEqual(1, mail.SendCalls);
                Assert.IsFalse(second.Success);
                StringAssert.Contains(second.Message, "pågår redan");
            }
            finally
            {
                mail.Release.Set();
                Assert.IsTrue(first.Join(5000));
            }
        }

        // An order that fails (here: gone from disk but still in the index) is skipped; the
        // others are still updated and the mail is still polled.
        [TestMethod]
        public void Update_AnOrderThatFails_DoesNotStopTheOthersOrTheMailPoll()
        {
            var dataPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "chillin-system-test-" + Guid.NewGuid());
            var config = new StubChillinConfiguration { DataPath = dataPath };
            var orderConfig = new Chalmers.ILL.UmbracoApi.ChillinOrderConfiguration();
            var manager = new FileOrderItemManager(orderConfig, new Chalmers.ILL.Tests.OrderItems.FileOrderItemManagerTest.RecordingOrderItemSearcher(),
                config, new NodeIdGenerator(config), new OrderIdIndex(config));
            manager.SetNotifier(new Chalmers.ILL.Tests.OrderItems.FileOrderItemManagerTest.RecordingNotifier());
            var waiting = orderConfig.GetIdByValue("OrderStatus", "04:Väntar");
            var existing = manager.CreateOrderItemInDbFromOrderItemModel(new OrderItemModel
            {
                StatusId = waiting, LogItemsList = new List<LogItem>(), AttachmentList = new List<OrderAttachment>()
            });
            var source = new CountingSource();

            NewController(manager, new WaitingOrdersSearcher(999999, existing), new StubSources(source), new RecordingMailEngine()).Update();

            Assert.AreEqual("02:Åtgärda", manager.GetOrderItem(existing).Status);
            Assert.AreEqual(1, source.Polls, "the mail poll was skipped");
        }

        private sealed class StubSources : ISourceFactory
        {
            private readonly ISource[] _sources;
            public StubSources(params ISource[] sources) { _sources = sources; }
            public List<ISource> Sources() => _sources.ToList();
        }

        private sealed class CountingSource : ISource
        {
            public int Polls;
            public SourcePollingResult Result { get; private set; }
            public SourcePollingResult Poll() { Polls++; return Result = new SourcePollingResult("test"); }
        }

        private sealed class BlockingSource : ISource
        {
            public int Polls;
            public readonly ManualResetEventSlim Started = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            public SourcePollingResult Result { get; private set; }
            public SourcePollingResult Poll()
            {
                Interlocked.Increment(ref Polls);
                if (!Started.IsSet) { Started.Set(); Release.Wait(10000); }
                return new SourcePollingResult("test");
            }
        }

        private sealed class BlockingMailEngine : IAutomaticMailSendingEngine
        {
            public int SendCalls;
            public readonly ManualResetEventSlim Started = new ManualResetEventSlim();
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            public IEnumerable<MailOperationResult> SendOutMailsThatAreDue()
            {
                Interlocked.Increment(ref SendCalls);
                Started.Set();
                Release.Wait(10000);
                return new List<MailOperationResult>();
            }
            public void RemoveOldSentMails() { }
        }

        private class EmptySearcher : IOrderItemSearcher
        {
            public SearchIndexStatus Status => SearchIndexStatus.Ready;
            public virtual IEnumerable<OrderItemModel> Search(string query) => Enumerable.Empty<OrderItemModel>();
            public SearchResult Search(string query, int start, int size) => new SearchResult { Items = new List<OrderItemModel>() };
            public IEnumerable<OrderItemModel> Search(string query, int size, string[] fields) => Enumerable.Empty<OrderItemModel>();
            public IEnumerable<string> AggregatedProviders() => Enumerable.Empty<string>();
            public void Added(OrderItemModel item) { }
            public void Modified(OrderItemModel item) { }
            public void Deleted(OrderItemModel item) { }
            public int Rebuild(IEnumerable<OrderItemModel> items) => 0;
        }

        private sealed class WaitingOrdersSearcher : EmptySearcher
        {
            private readonly int[] _nodeIds;
            public WaitingOrdersSearcher(params int[] nodeIds) { _nodeIds = nodeIds; }
            public override IEnumerable<OrderItemModel> Search(string query) =>
                query.Contains("Väntar") ? _nodeIds.Select(id => new OrderItemModel { NodeId = id }) : Enumerable.Empty<OrderItemModel>();
        }

        private sealed class RebuildingSearcher : IOrderItemSearcher
        {
            public int Searches;

            public SearchIndexStatus Status => new SearchIndexStatus { Rebuilding = true, Indexed = 10, Total = 100 };

            public IEnumerable<OrderItemModel> Search(string query) { Searches++; return Enumerable.Empty<OrderItemModel>(); }
            public SearchResult Search(string query, int start, int size) { Searches++; return new SearchResult { Items = new List<OrderItemModel>() }; }
            public IEnumerable<OrderItemModel> Search(string query, int size, string[] fields) { Searches++; return Enumerable.Empty<OrderItemModel>(); }
            public IEnumerable<string> AggregatedProviders() => throw new NotSupportedException();
            public void Added(OrderItemModel item) => throw new NotSupportedException();
            public void Modified(OrderItemModel item) => throw new NotSupportedException();
            public void Deleted(OrderItemModel item) => throw new NotSupportedException();
            public int Rebuild(IEnumerable<OrderItemModel> items) => throw new NotSupportedException();
        }

        private sealed class RecordingMailEngine : IAutomaticMailSendingEngine
        {
            public int SendCalls;

            public IEnumerable<MailOperationResult> SendOutMailsThatAreDue() { SendCalls++; return new List<MailOperationResult>(); }
            public void RemoveOldSentMails() { }
        }
    }
}
