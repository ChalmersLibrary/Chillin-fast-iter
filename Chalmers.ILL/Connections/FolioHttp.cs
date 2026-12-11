using System;
using System.Net;
using System.Net.Http;
using System.Text;
using Chalmers.ILL.Exceptions;
using Chalmers.ILL.Models;

namespace Chalmers.ILL.Connections
{
    // One FOLIO request with the token handling every FOLIO call shares: the token is renewed
    // first if needed, and on 401, an "invalid token" answer or a failed connection it is cleared,
    // renewed and the request sent once more. Anything else that isn't 2xx is a
    // FolioRequestException carrying the status.
    public static class FolioHttp
    {
        private static readonly log4net.ILog _log = log4net.LogManager.GetLogger(typeof(FolioHttp));

        public static string Send(HttpClient httpClient, IFolioConnection connection, FolioRequest folioRequest)
        {
            for (var attempt = 1; ; attempt++)
            {
                var last = attempt == 2;
                string retryReason;
                try
                {
                    if (connection.NeedNewToken())
                        connection.SetToken();

                    using var request = new HttpRequestMessage(new HttpMethod(folioRequest.Method), connection.GetFolioApiBaseAddress() + folioRequest.Path);
                    request.Headers.Accept.ParseAdd(folioRequest.Accept);
                    request.Headers.Add("x-okapi-tenant", connection.GetTenant());
                    request.Headers.TryAddWithoutValidation("x-okapi-token", connection.GetToken());
                    if (!string.IsNullOrEmpty(folioRequest.Body))
                        request.Content = new StringContent(folioRequest.Body, Encoding.UTF8, "application/json");

                    using var response = httpClient.Send(request);
                    var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    var invalidToken = body.IndexOf("invalid token", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (response.IsSuccessStatusCode && !invalidToken)
                        return body;
                    if (response.StatusCode != HttpStatusCode.Unauthorized && !invalidToken)
                        throw new FolioRequestException(folioRequest.Method + " " + folioRequest.Path + " answered " + (int)response.StatusCode + ": " + Shorten(body), (int)response.StatusCode);

                    retryReason = "the token was not accepted (" + (int)response.StatusCode + ")";
                    if (last)
                        throw new FolioRequestException(folioRequest.Method + " " + folioRequest.Path + ": " + retryReason + " twice.", (int)response.StatusCode);
                }
                catch (HttpRequestException e) when (!last)
                {
                    retryReason = "the connection failed (" + e.Message + ")";
                }
                catch (HttpRequestException e)
                {
                    throw new FolioRequestException(folioRequest.Method + " " + folioRequest.Path + " failed: " + e.Message, 0, e);
                }

                _log.Info("FOLIO " + folioRequest.Method + " " + folioRequest.Path + ": " + retryReason + " - renewing the token and trying again.");
                connection.ClearToken();
            }
        }

        private static string Shorten(string body) =>
            body == null ? "" : body.Length <= 300 ? body : body.Substring(0, 300) + "...";
    }
}
