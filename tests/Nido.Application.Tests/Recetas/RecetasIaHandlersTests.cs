using Nido.Application.Common.OpenAi;
using Nido.Application.Recetas;

namespace Nido.Application.Tests.Recetas;

public sealed class RecetasIaHandlersTests
{
    [Fact]
    public async Task Asistente_NonCulinaryQuestion_ReturnsOffTopicMessageWithoutCallingOpenAi()
    {
        var openAi = new FakeOpenAiChatClient(_ => throw new InvalidOperationException("Should not call OpenAI"));
        var handler = new AsistenteRecetasHandler(openAi);

        var result = await handler.Handle(
            new AsistenteRecetasCommand("¿Quién ganó el mundial de fútbol?", null, null, null),
            CancellationToken.None);

        Assert.Contains("fuera de mi especialidad", result.Respuesta);
        Assert.Equal(0, openAi.CallCount);
    }

    [Fact]
    public async Task Asistente_CulinaryQuestion_CallsOpenAiWithContextAndReturnsTrimmedResponse()
    {
        OpenAiChatRequest? captured = null;
        var openAi = new FakeOpenAiChatClient(req =>
        {
            captured = req;
            return "  Podés usar crema de leche o queso crema.  ";
        });
        var handler = new AsistenteRecetasHandler(openAi);

        var historial = Enumerable.Range(1, 10)
            .Select(i => new AsistenteRecetasMensaje("user", $"msg-{i:D2}"))
            .ToList();

        var result = await handler.Handle(
            new AsistenteRecetasCommand(
                "¿Cómo puedo reemplazar la leche en esta receta?",
                new AsistenteRecetasRecetaContext(Guid.NewGuid(), "Flan casero", ["Huevo", "Leche"], ["Leche"]),
                ["Huevo", "Azúcar"],
                historial),
            CancellationToken.None);

        Assert.Equal("Podés usar crema de leche o queso crema.", result.Respuesta);
        Assert.NotNull(captured);
        Assert.Equal(0.4, captured!.Temperature, precision: 3);
        Assert.False(captured.JsonMode);
        Assert.False(captured.UseVisionModel);
        var userMsg = captured.Messages[1].Content;
        Assert.Contains("Flan casero", userMsg);
        Assert.Contains("Huevo, Azúcar", userMsg);
        Assert.DoesNotContain("msg-01", userMsg);
        Assert.DoesNotContain("msg-02", userMsg);
        Assert.Contains("msg-03", userMsg);
        Assert.Contains("msg-10", userMsg);
    }

    [Fact]
    public async Task Asistente_EmptyOpenAiResponse_ThrowsOpenAiInvalidResponseException()
    {
        var openAi = new FakeOpenAiChatClient(_ => "   ");
        var handler = new AsistenteRecetasHandler(openAi);

        await Assert.ThrowsAsync<OpenAiInvalidResponseException>(() =>
            handler.Handle(
                new AsistenteRecetasCommand("¿Qué puedo cocinar con pollo?", null, null, null),
                CancellationToken.None));
    }

    [Fact]
    public async Task Recomendar_SingleWordWithoutObjectiveOrRestrictions_MatchesLocallyWithoutOpenAi()
    {
        var openAi = new FakeOpenAiChatClient(_ => throw new InvalidOperationException("Should not call OpenAI"));
        var repo = new FakeRecetaRepository([
            CreateReceta("Tarta de ricota"),
            CreateReceta("Milanesas de pollo")
        ]);
        var handler = new RecomendarRecetasHandler(repo, openAi);

        var result = await handler.Handle(
            new RecomendarRecetasQuery(Guid.NewGuid(), Guid.NewGuid(), "ricota", null),
            CancellationToken.None);

        var match = Assert.Single(result);
        Assert.Equal("Tarta de ricota", match.Nombre);
        Assert.Equal(0, openAi.CallCount);
    }

    [Fact]
    public async Task Recomendar_MultiWordWithObjectiveAndRestrictions_CallsOpenAiAndNormalizesRecommendations()
    {
        OpenAiChatRequest? captured = null;
        var openAi = new FakeOpenAiChatClient(req =>
        {
            captured = req;
            return """{"recetas":[{"nombre":"Pollo al horno"},"Ensalada proteica"]}""";
        });
        var repo = new FakeRecetaRepository([
            CreateReceta("Pollo al horno"),
            CreateReceta("Ensalada proteica"),
            CreateReceta("Fideos con tuco")
        ]);
        var handler = new RecomendarRecetasHandler(repo, openAi);

        var result = await handler.Handle(
            new RecomendarRecetasQuery(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "algo rapido con pollo",
                "alta-proteina",
                ["sin tacc"]),
            CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, r => r.Nombre == "Pollo al horno");
        Assert.Contains(result, r => r.Nombre == "Ensalada proteica");
        Assert.NotNull(captured);
        Assert.Equal(0.1, captured!.Temperature, precision: 3);
        Assert.True(captured.JsonMode);
        Assert.Contains("altas en proteínas", captured.Messages[0].Content);
        Assert.Contains("con gluten", captured.Messages[0].Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Recomendar_ImperfectNamesFromOpenAi_DropsUnknownAndMatchesCaseAndAccentVariants()
    {
        var openAi = new FakeOpenAiChatClient(_ =>
            """{"recetas":[{"nombre":"Receta Inventada"},{"nombre":"pollo al horno "},{"nombre":"Guiso de Lentejas"}]}""");
        var repo = new FakeRecetaRepository([CreateReceta("Pollo al horno"), CreateReceta("Guiso de lentejas"), CreateReceta("Tarta de verdura")]);
        var handler = new RecomendarRecetasHandler(repo, openAi);

        var result = await handler.Handle(
            new RecomendarRecetasQuery(Guid.NewGuid(), Guid.NewGuid(), "cena saludable rapida", null),
            CancellationToken.None);

        Assert.Equal(["Guiso de lentejas", "Pollo al horno"], result.Select(r => r.Nombre).Order().ToArray());
    }

    [Fact]
    public async Task Recomendar_OnlyUnknownNamesFromOpenAi_ReturnsEmpty()
    {
        var openAi = new FakeOpenAiChatClient(_ => """{"recetas":[{"nombre":"Receta Inventada"}]}""");
        var repo = new FakeRecetaRepository([CreateReceta("Pollo al horno")]);
        var handler = new RecomendarRecetasHandler(repo, openAi);

        var result = await handler.Handle(
            new RecomendarRecetasQuery(Guid.NewGuid(), Guid.NewGuid(), "cena saludable rapida", null),
            CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Recomendar_EmptyHouseholdCatalog_ReturnsEmptyWithoutCallingOpenAi()
    {
        var openAi = new FakeOpenAiChatClient(_ => throw new InvalidOperationException("Should not call OpenAI"));
        var repo = new FakeRecetaRepository([]);
        var handler = new RecomendarRecetasHandler(repo, openAi);

        var result = await handler.Handle(
            new RecomendarRecetasQuery(Guid.NewGuid(), Guid.NewGuid(), "cena rapida", "alta-proteina"),
            CancellationToken.None);

        Assert.Empty(result);
        Assert.Equal(0, openAi.CallCount);
    }

    private static RecetaResult CreateReceta(string nombre) =>
        new(
            Id: Guid.NewGuid(),
            Nombre: nombre,
            Descripcion: "Desc",
            TiempoCoccionMin: 30,
            Dificultad: "Facil",
            Porciones: 2,
            FuenteId: null,
            ImagenUrl: null,
            Calorias: 300,
            Proteinas: 25,
            Carbohidratos: 20,
            Grasas: 10,
            Ingredientes: [],
            Pasos: [],
            Electrodomesticos: [],
            VecesCocinada: 0,
            CalificacionPromedio: 0,
            CalificacionTotal: 0,
            TieneProductosPorVencer: false,
            FechaVencimientoMasProxima: null,
            DiasHastaVencimiento: null,
            ProductosPorVencer: []);

    private sealed class FakeOpenAiChatClient : IOpenAiChatClient
    {
        private readonly Func<OpenAiChatRequest, string> _responder;
        public int CallCount { get; private set; }

        public FakeOpenAiChatClient(Func<OpenAiChatRequest, string> responder)
        {
            _responder = responder;
        }

        public Task<string> CompleteChatAsync(OpenAiChatRequest request, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class FakeRecetaRepository : IRecetaRepository
    {
        private readonly IReadOnlyList<RecetaResult> _recetas;

        public FakeRecetaRepository(IReadOnlyList<RecetaResult> recetas)
        {
            _recetas = recetas;
        }

        public Task<IReadOnlyList<RecetaResult>> GetAllAsync(Guid hogarId, Guid usuarioId, CancellationToken ct)
            => Task.FromResult(_recetas);

        public Task<IReadOnlyList<RecetaListItemResult>> GetListAsync(Guid hogarId, Guid usuarioId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<RecetaListItemResult>>([]);

        public Task<RecetaResult?> GetByIdAsync(Guid id, Guid hogarId, Guid usuarioId, CancellationToken ct)
            => Task.FromResult<RecetaResult?>(null);

        public Task<CocinarRecetaResult?> CocinarAsync(CocinarRecetaCommand command, CancellationToken ct)
            => Task.FromResult<CocinarRecetaResult?>(null);
    }
}
