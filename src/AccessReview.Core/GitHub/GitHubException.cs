using System.Net;

namespace AccessReview.Core.GitHub;

/// <summary>A GitHub call that failed in a way the sync should stop on. Messages never include tokens.</summary>
public sealed class GitHubException : Exception
{
    public GitHubException()
    {
    }

    public GitHubException(string message)
        : base(message)
    {
    }

    public GitHubException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public GitHubException(string message, HttpStatusCode status)
        : base(message) => Status = status;

    public HttpStatusCode? Status { get; }
}
