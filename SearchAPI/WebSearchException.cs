using System.Net;

namespace LetheAISharp.SearchAPI
{
    /// <summary>
    /// Exception thrown when a web search provider encounters an API, authentication, quota, or connectivity error.
    /// </summary>
    public class WebSearchException : Exception
    {
        /// <summary>HTTP status code returned by the search provider, if available.</summary>
        public HttpStatusCode? StatusCode { get; }

        /// <summary>True when the failure indicates a missing, malformed, unauthorized, or rejected API key.</summary>
        public bool IsAuthenticationError { get; }

        /// <summary>True when the failure indicates a rate limit or quota error (HTTP 429).</summary>
        public bool IsRateLimitError { get; }

        /// <summary>
        /// Creates a new <see cref="WebSearchException"/>.
        /// </summary>
        public WebSearchException(
            string message,
            HttpStatusCode? statusCode = null,
            bool isAuthenticationError = false,
            bool isRateLimitError = false,
            Exception? innerException = null)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            IsAuthenticationError = isAuthenticationError;
            IsRateLimitError = isRateLimitError;
        }
    }
}
