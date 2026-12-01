namespace ProyectAPI.Services;

public sealed class ChatOperationException(string code, string message, int statusCode = 400, int? retryAfterSeconds = null) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}
