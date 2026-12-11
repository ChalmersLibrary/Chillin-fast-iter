using System;
using System.Linq;
using System.Net.Http;
using Chalmers.ILL.Connections;
using Chalmers.ILL.Exceptions;
using Chalmers.ILL.Patron;
using Chalmers.ILL.Repositories;
using Chalmers.ILL.Tests.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Connections
{
    // What FolioRepository and FolioPatronDataProvider send to FOLIO, and how they recover from
    // an expired token - checked over the wire, independent of the HTTP stack.
    [TestClass]
    public class FolioRequestsTest
    {
        private sealed class CountingFolio : IFolioConnection
        {
            private readonly string _baseAddress;
            public int Cleared;
            public int Renewed;
            private bool _need = true;
            public CountingFolio(string baseAddress) { _baseAddress = baseAddress; }
            public void ClearToken() { Cleared++; _need = true; }
            public bool NeedNewToken() => _need;
            public bool IsRefreshTokenOk() => true;
            public void SetToken() { Renewed++; _need = false; }
            public string GetFolioApiBaseAddress() => _baseAddress;
            public string GetToken() => "token-" + Renewed;
            public string GetTenant() => "fs00001";
        }

        private static FolioRepository Repository(CountingFolio folio) => new FolioRepository(folio, new HttpClient());

        [TestMethod]
        public void Repository_Get_SendsTenantAndToken_AndReturnsTheBody()
        {
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Body = "{\"ok\":true}" });
            var folio = new CountingFolio(server.BaseAddress);

            var body = Repository(folio).ByQuery("/inventory/items?query=barcode%3D%3D123");

            Assert.AreEqual("{\"ok\":true}", body);
            var request = server.Requests.Single();
            Assert.AreEqual("GET", request.Method);
            Assert.AreEqual("/inventory/items?query=barcode%3D%3D123", request.RawUrl);
            Assert.AreEqual("fs00001", request.Headers["x-okapi-tenant"]);
            Assert.AreEqual("token-1", request.Headers["x-okapi-token"]);
        }

        [TestMethod]
        public void Repository_PostAndPut_SendTheBody_PutAcceptsText()
        {
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Status = 201, Body = "done" });
            var repository = Repository(new CountingFolio(server.BaseAddress));

            repository.Post("/circulation/loans", "{\"a\":\"å\"}");
            repository.Put("/item-storage/items/1", "{\"b\":1}");

            var requests = server.Requests.ToArray();
            Assert.AreEqual("POST", requests[0].Method);
            Assert.AreEqual("{\"a\":\"å\"}", requests[0].Body);
            StringAssert.StartsWith(requests[0].Headers["Content-Type"], "application/json");
            Assert.AreEqual("PUT", requests[1].Method);
            Assert.AreEqual("{\"b\":1}", requests[1].Body);
            Assert.AreEqual("text/plain", requests[1].Headers["Accept"]);
        }

        [TestMethod]
        public void Repository_Unauthorized_RenewsTheTokenAndTriesOnceMore()
        {
            var calls = 0;
            using var server = new LocalHttpServer(_ => ++calls == 1
                ? new LocalHttpServer.Response { Status = 401, Body = "Unauthorized" }
                : new LocalHttpServer.Response { Body = "{\"ok\":true}" });
            var folio = new CountingFolio(server.BaseAddress);

            var body = Repository(folio).ByQuery("/users");

            Assert.AreEqual("{\"ok\":true}", body);
            Assert.AreEqual(1, folio.Cleared);
            Assert.AreEqual("token-2", server.Requests.Last().Headers["x-okapi-token"]);
        }

        [TestMethod]
        public void Repository_InvalidTokenInTheBody_RenewsTheTokenAndTriesOnceMore()
        {
            var calls = 0;
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Body = ++calls == 1 ? "Invalid token" : "{}" });
            var folio = new CountingFolio(server.BaseAddress);

            Assert.AreEqual("{}", Repository(folio).ByQuery("/users"));
            Assert.AreEqual(2, server.Requests.Count);
        }

        [TestMethod]
        public void Repository_UnauthorizedTwice_Throws()
        {
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Status = 401, Body = "Unauthorized" });

            Assert.ThrowsException<FolioRequestException>(() => Repository(new CountingFolio(server.BaseAddress)).ByQuery("/users"));
            Assert.AreEqual(2, server.Requests.Count);
        }

        [TestMethod]
        public void Repository_ServerError_ThrowsWithoutRetrying()
        {
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Status = 500, Body = "boom" });

            var e = Assert.ThrowsException<FolioRequestException>(() => Repository(new CountingFolio(server.BaseAddress)).ByQuery("/users"));
            Assert.AreEqual(1, server.Requests.Count);
            StringAssert.Contains(e.Message, "500");
        }

        [TestMethod]
        public void PatronProvider_Unauthorized_RenewsTheTokenAndTriesOnceMore()
        {
            var calls = 0;
            using var server = new LocalHttpServer(_ => ++calls == 1
                ? new LocalHttpServer.Response { Status = 401, Body = "Unauthorized" }
                : new LocalHttpServer.Response { Body = "{\"users\":[]}" });
            var folio = new CountingFolio(server.BaseAddress);
            var provider = new FolioPatronDataProvider(null, null, folio, new HttpClient());

            var patrons = provider.GetPatrons("Åsa");

            Assert.AreEqual(0, patrons.Count);
            Assert.AreEqual(2, server.Requests.Count);
            Assert.AreEqual(1, folio.Cleared);
            Assert.AreEqual("fs00001", server.Requests.Last().Headers["x-okapi-tenant"]);
        }
    }
}
