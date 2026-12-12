namespace Nido.Application.Common.OpenAi;

public interface IOpenAiChatClient
{
    Task<string> CompleteChatAsync(OpenAiChatRequest request, CancellationToken ct);
}
