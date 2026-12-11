using Chalmers.ILL.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;

namespace Chalmers.ILL.Connections
{
    // FOLIO's login: an access token and a refresh token, both as cookies. A singleton - the token
    // is shared by every FOLIO call. Renewal is serialized: callers arriving together while the
    // token is missing or expired share one login instead of each starting their own.
    public class FolioConnection : IFolioConnection
    {
        private readonly HttpClient _httpClient;
        private readonly string _folioApiBaseAddress;
        private readonly string _tenant;
        private readonly string _username;
        private readonly string _password;
        private readonly object _renewLock = new object();

        // Replaced as a whole, so a reader never sees a token with another token's expiry.
        private sealed class Tokens
        {
            public string Access;
            public DateTime AccessExpiration;
            public string Refresh;
            public DateTime RefreshExpiration;
        }
        private volatile Tokens _tokens = new Tokens();
        private volatile bool _cleared = true;

        public FolioConnection(IChillinConfiguration config, HttpClient httpClient = null)
        {
            _httpClient = httpClient ?? new HttpClient();
            _folioApiBaseAddress = config.FolioApiBaseAddress;
            _tenant = config.FolioXOkapiTenant;
            _username = config.FolioUsername;
            _password = config.FolioPassword;
        }

        // After a 401 or "invalid token": the next call renews (the refresh token is kept).
        public void ClearToken()
        {
            _cleared = true;
        }

        public bool NeedNewToken()
        {
            var tokens = _tokens;
            return _cleared || string.IsNullOrEmpty(tokens.Access) || tokens.AccessExpiration <= DateTime.UtcNow;
        }

        public bool IsRefreshTokenOk()
        {
            var tokens = _tokens;
            return !(string.IsNullOrEmpty(tokens.Refresh) || tokens.RefreshExpiration <= DateTime.UtcNow);
        }

        public void SetToken()
        {
            lock (_renewLock)
            {
                // Someone else renewed it while this caller waited.
                if (!NeedNewToken())
                    return;

                if (IsRefreshTokenOk())
                {
                    try
                    {
                        Renew("/authn/refresh", null, "folioRefreshToken=" + _tokens.Refresh);
                        return;
                    }
                    catch (Exception)
                    {
                        // The refresh token didn't work - log in instead.
                    }
                }

                var credentials = JsonConvert.SerializeObject(new { username = _username, password = _password });
                Renew("/authn/login-with-expiry", credentials, null);
            }
        }

        private void Renew(string path, string body, string cookie)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _folioApiBaseAddress + path)
            {
                Content = new StringContent(body ?? "", Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Add("x-okapi-tenant", _tenant);
            if (cookie != null)
                request.Headers.Add("Cookie", cookie);

            using var response = _httpClient.Send(request);
            response.EnsureSuccessStatusCode();

            var cookies = new CookieContainer();
            var uri = new Uri(_folioApiBaseAddress + path);
            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var setCookie in setCookies)
                    cookies.SetCookies(uri, setCookie);
            }
            var all = cookies.GetAllCookies().Cast<Cookie>().ToList();
            var access = all.FirstOrDefault(c => c.Name == "folioAccessToken")?.Value
                ?? throw new InvalidOperationException("FOLIO " + path + " answered without an access token.");
            var refresh = all.FirstOrDefault(c => c.Name == "folioRefreshToken")?.Value;

            var content = JObject.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            _tokens = new Tokens
            {
                Access = access,
                AccessExpiration = content.Value<DateTime>("accessTokenExpiration").ToUniversalTime(),
                Refresh = refresh,
                RefreshExpiration = content.Value<DateTime>("refreshTokenExpiration").ToUniversalTime(),
            };
            _cleared = false;
        }

        public string GetToken()
        {
            return _tokens.Access;
        }

        public string GetTenant()
        {
            return _tenant;
        }

        public string GetFolioApiBaseAddress()
        {
            return _folioApiBaseAddress;
        }
    }
}
