using Chalmers.ILL.Connections;
using Chalmers.ILL.Models;
using System.Net.Http;

namespace Chalmers.ILL.Repositories
{
    public class FolioRepository : IFolioRepository
    {
        private readonly IFolioConnection _folioConnection;
        private readonly HttpClient _httpClient;

        public FolioRepository(IFolioConnection folioConnection, HttpClient httpClient)
        {
            _folioConnection = folioConnection;
            _httpClient = httpClient;
        }

        public string ByQuery(string path) =>
            FolioHttp.Send(_httpClient, _folioConnection, new FolioRequest(path));

        public string Post(string path, string body) =>
            FolioHttp.Send(_httpClient, _folioConnection, new FolioRequest(path, "POST", body));

        public string Put(string path, string body) =>
            FolioHttp.Send(_httpClient, _folioConnection, new FolioRequest(path, "PUT", body, "text/plain"));
    }
}
