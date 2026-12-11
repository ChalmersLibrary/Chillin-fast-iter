using System;
using System.Linq;
using Chalmers.ILL.Tests.Infrastructure;
using Chalmers.ILL.Connections;
using Chalmers.ILL.Patron;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Patron
{
    [TestClass]
    public class FolioPatronDataProviderTest
    {
        // A "#new" mail without the order form's hidden data has no card number. The lookup must
        // answer "not found", like an unknown patron, rather than throw: the mail loop looks up
        // every new mail before handling any of them, so one throw stopped the whole poll.
        [DataTestMethod]
        [DataRow(null, null)]
        [DataRow("", "")]
        public void MissingCardNumberAndPersonnummer_IsNotFound_NotAnError(string barcode, string pnr)
        {
            var provider = new FolioPatronDataProvider(null, null, new UnreachableFolio(), new System.Net.Http.HttpClient());

            var result = provider.GetPatronInfoFromLibraryCardNumberOrPersonnummer(barcode, pnr);

            Assert.IsNotNull(result);
            Assert.IsTrue(string.IsNullOrEmpty(result.id));
        }

        // The search box text is one literal value in the CQL query, wildcard appended - quotes,
        // backslashes and CQL's own masking characters in it are escaped.
        [TestMethod]
        public void GetPatrons_SearchText_IsOneEscapedValueInTheQuery()
        {
            using var server = new LocalHttpServer(_ => new LocalHttpServer.Response { Body = "{\"users\":[]}" });
            var provider = new FolioPatronDataProvider(null, null, new FolioAt(server.BaseAddress), new System.Net.Http.HttpClient());

            provider.GetPatrons("an\"na*");

            var cql = server.Requests.Single().Query["query"];
            var value = "an\\\"na\\*";
            Assert.AreEqual(
                "(personal.email=\"" + value + "*\" or barcode=\"" + value + "*\" or username=\"" + value + "*\" or personal.firstName=\"" + value +
                "*\" or personal.lastName=\"" + value + "*\")", cql);
        }

        private class FolioAt : IFolioConnection
        {
            private readonly string _baseAddress;
            public FolioAt(string baseAddress) { _baseAddress = baseAddress; }
            public void ClearToken() { }
            public bool NeedNewToken() => false;
            public bool IsRefreshTokenOk() => true;
            public void SetToken() { }
            public string GetFolioApiBaseAddress() => _baseAddress;
            public string GetToken() => "token";
            public string GetTenant() => "tenant";
        }

        private class UnreachableFolio : IFolioConnection
        {
            public void ClearToken() { }
            public bool NeedNewToken() => false;
            public bool IsRefreshTokenOk() => true;
            public void SetToken() { }
            public string GetFolioApiBaseAddress() => "http://127.0.0.1:9/";
            public string GetToken() => "token";
            public string GetTenant() => "tenant";
        }
    }
}
