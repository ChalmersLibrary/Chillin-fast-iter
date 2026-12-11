using System;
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
            var provider = new FolioPatronDataProvider(null, null, new UnreachableFolio());

            var result = provider.GetPatronInfoFromLibraryCardNumberOrPersonnummer(barcode, pnr);

            Assert.IsNotNull(result);
            Assert.IsTrue(string.IsNullOrEmpty(result.id));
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
