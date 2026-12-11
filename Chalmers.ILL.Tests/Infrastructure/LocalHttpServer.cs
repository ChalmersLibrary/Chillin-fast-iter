using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Chalmers.ILL.Tests.Infrastructure
{
    // A real HTTP server on 127.0.0.1 for testing the outgoing integrations (FOLIO, PDB, Solr)
    // through whatever HTTP stack the code uses - the tests check what goes over the wire.
    public sealed class LocalHttpServer : IDisposable
    {
        public sealed class Request
        {
            public string Method;
            public string RawUrl;
            public string Path;
            public System.Collections.Specialized.NameValueCollection Query;
            public System.Collections.Specialized.NameValueCollection Headers;
            public string Body;
        }

        public sealed class Response
        {
            public int Status = 200;
            public string Body = "{}";
            public string ContentType = "application/json";
            public string[] SetCookies = Array.Empty<string>();
        }

        private readonly HttpListener _listener = new HttpListener();
        private readonly Func<Request, Response> _respond;

        public ConcurrentQueue<Request> Requests { get; } = new ConcurrentQueue<Request>();
        public string BaseAddress { get; }

        public LocalHttpServer(Func<Request, Response> respond)
        {
            _respond = respond;
            var port = FreePort();
            BaseAddress = "http://127.0.0.1:" + port;
            _listener.Prefixes.Add(BaseAddress + "/");
            _listener.Start();
            Task.Run(Loop);
        }

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(() => Handle(context));
            }
        }

        private void Handle(HttpListenerContext context)
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                body = reader.ReadToEnd();
            var request = new Request
            {
                Method = context.Request.HttpMethod,
                RawUrl = context.Request.RawUrl,
                Path = context.Request.Url.AbsolutePath,
                Query = context.Request.QueryString,
                Headers = context.Request.Headers,
                Body = body,
            };
            Requests.Enqueue(request);

            Response response;
            try { response = _respond(request); }
            catch (Exception e) { response = new Response { Status = 500, Body = e.Message }; }

            context.Response.StatusCode = response.Status;
            context.Response.ContentType = response.ContentType;
            foreach (var cookie in response.SetCookies)
                context.Response.Headers.Add("Set-Cookie", cookie);
            var bytes = Encoding.UTF8.GetBytes(response.Body ?? "");
            context.Response.ContentLength64 = bytes.Length;
            context.Response.OutputStream.Write(bytes, 0, bytes.Length);
            context.Response.Close();
        }

        public void Dispose()
        {
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }
}
