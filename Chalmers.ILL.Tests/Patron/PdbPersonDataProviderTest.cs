using System.Linq;
using System.Net.Http;
using Chalmers.ILL.Patron;
using Chalmers.ILL.Tests.Configuration;
using Chalmers.ILL.Tests.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Patron
{
    [TestClass]
    public class PdbPersonDataProviderTest
    {
        // The looked-up value is one query parameter, whatever characters it holds.
        [TestMethod]
        public void Lookup_ValuesAreSentAsSingleQueryParameters()
        {
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Body = "{\"errorStr\":\"not found\"}" });
            var provider = new PdbPersonDataProvider(new HttpClient(), new StubChillinConfiguration
            {
                LibPSearchUrl = server.BaseAddress,
                LibPSearchApiKey = "the-key",
            });

            provider.GetPatronInfoFromLibraryCidPersonnummerOrEmail("abc&x=1", "a+b@example.se");

            var requests = server.Requests.ToArray();
            Assert.AreEqual(2, requests.Length);
            Assert.AreEqual("abc&x=1", requests[0].Query["pnr"]);
            Assert.AreEqual("a+b@example.se", requests[1].Query["pnr"]);
            Assert.IsTrue(requests.All(r => r.Query["apikey"] == "the-key" && r.Query.Count == 2));
        }
    }
}
