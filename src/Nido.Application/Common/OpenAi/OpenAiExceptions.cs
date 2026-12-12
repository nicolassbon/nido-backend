using Nido.Domain.Exceptions;

namespace Nido.Application.Common.OpenAi;

public sealed class OpenAiUnavailableException : NidoException
{
    public OpenAiUnavailableException(string message)
        : base("AI_SERVICE_UNAVAILABLE", message)
    {
    }

    public OpenAiUnavailableException(string message, Exception inner)
        : base("AI_SERVICE_UNAVAILABLE", message, inner)
    {
    }
}

public sealed class OpenAiInvalidResponseException : NidoException
{
    public OpenAiInvalidResponseException(string message)
        : base("AI_INVALID_RESPONSE", message)
    {
    }

    public OpenAiInvalidResponseException(string message, Exception inner)
        : base("AI_INVALID_RESPONSE", message, inner)
    {
    }
}
