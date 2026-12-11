using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chalmers.ILL.Connections;
using Chalmers.ILL.Tests.Configuration;
using Chalmers.ILL.Tests.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace Chalmers.ILL.Tests.Connections
{
    [TestClass]
    public class FolioConnectionTest
    {
        private static LocalHttpServer.Response LoginResponse(string token, int delayMs = 0)
        {
            if (delayMs > 0) Thread.Sleep(delayMs);
            return new LocalHttpServer.Response
            {
                Status = 201,
                Body = "{\"accessTokenExpiration\":\"2099-01-01T00:00:00Z\",\"refreshTokenExpiration\":\"2099-01-02T00:00:00Z\"}",
                SetCookies = new[]
                {
                    "folioAccessToken=" + token + "; Path=/; HttpOnly",
                    "folioRefreshToken=refresh-" + token + "; Path=/authn; HttpOnly",
                },
            };
        }

        private static FolioConnection Connect(LocalHttpServer server, string password = "secret") =>
            new FolioConnection(new StubChillinConfiguration
            {
                FolioApiBaseAddress = server.BaseAddress,
                FolioXOkapiTenant = "fs00001",
                FolioUsername = "chillin",
                FolioPassword = password,
            });

        [TestMethod]
        public void SetToken_LogsInWithTheCredentialsAsJson_AndKeepsTheTokenFromTheCookie()
        {
            const string password = "pa\"ss\\word";
            using var server = new LocalHttpServer(_ => LoginResponse("tok1"));
            var connection = Connect(server, password);

            connection.SetToken();

            var login = server.Requests.Single();
            Assert.AreEqual("/authn/login-with-expiry", login.Path);
            Assert.AreEqual("fs00001", login.Headers["x-okapi-tenant"]);
            var body = JObject.Parse(login.Body);
            Assert.AreEqual("chillin", (string)body["username"]);
            Assert.AreEqual(password, (string)body["password"]);
            Assert.AreEqual("tok1", connection.GetToken());
            Assert.IsFalse(connection.NeedNewToken());
        }

        // Every FOLIO call does "if NeedNewToken() SetToken()": callers arriving together while
        // the token is missing must share one login, not each start their own.
        [TestMethod]
        public void ManyCallersAtOnce_WithoutAToken_LogInOnce()
        {
            var logins = 0;
            using var server = new LocalHttpServer(_ => LoginResponse("tok" + Interlocked.Increment(ref logins), delayMs: 300));
            var connection = Connect(server);
            using var start = new ManualResetEventSlim();

            var callers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                start.Wait();
                if (connection.NeedNewToken())
                    connection.SetToken();
                return connection.GetToken();
            })).ToArray();
            start.Set();
            Task.WaitAll(callers);

            Assert.AreEqual(1, logins);
            Assert.IsTrue(callers.All(c => c.Result == "tok1"));
        }

        [TestMethod]
        public void SetToken_AfterClearToken_RenewsWithTheRefreshToken()
        {
            using var server = new LocalHttpServer(r => LoginResponse(r.Path.EndsWith("/refresh") ? "tok2" : "tok1"));
            var connection = Connect(server);
            connection.SetToken();

            connection.ClearToken();
            connection.SetToken();

            var refresh = server.Requests.Last();
            Assert.AreEqual("/authn/refresh", refresh.Path);
            StringAssert.Contains(refresh.Headers["Cookie"], "folioRefreshToken=refresh-tok1");
            Assert.AreEqual("tok2", connection.GetToken());
        }
    }
}
