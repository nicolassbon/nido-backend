namespace Nido.Application.Common.OpenAi;

public sealed record OpenAiChatRequest(
    IReadOnlyList<OpenAiChatMessage> Messages,
    double Temperature = 0.2,
    bool JsonMode = false,
    bool UseVisionModel = false,
    int? MaxTokens = null);

public sealed record OpenAiChatMessage(
    string Role,
    string Content,
    OpenAiImageInput? Image = null)
{
    public static OpenAiChatMessage System(string content) => new("system", content);

    public static OpenAiChatMessage User(string content) => new("user", content);

    public static OpenAiChatMessage UserWithImage(string content, byte[] imageBytes, string contentType) =>
        new("user", content, new OpenAiImageInput(imageBytes, contentType));
}

public sealed record OpenAiImageInput(
    byte[] Content,
    string ContentType);
