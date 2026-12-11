using System;

namespace Chalmers.ILL.Exceptions
{
    // A FOLIO request that failed. StatusCode is the HTTP status, 0 when there was no answer.
    public class FolioRequestException : Exception
    {
        public int StatusCode { get; }

        public FolioRequestException() { }

        public FolioRequestException(string message, int statusCode, Exception inner = null) : base(message, inner)
        {
            StatusCode = statusCode;
        }
    }
}
