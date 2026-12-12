using System.Text;
using System.Text.Json;
using Nido.Application.Common.OpenAi;

namespace Nido.Application.Recetas;

public sealed record RecomendarRecetasQuery(
    Guid HogarId,
    Guid UsuarioId,
    string? Busqueda,
    string? Objetivo,
    IReadOnlyList<string>? Restricciones = null);

public sealed class RecomendarRecetasHandler
{
    private readonly IRecetaRepository _recetaRepository;
    private readonly IOpenAiChatClient _openAiClient;

    public RecomendarRecetasHandler(
        IRecetaRepository recetaRepository,
        IOpenAiChatClient openAiClient)
    {
        _recetaRepository = recetaRepository;
        _openAiClient = openAiClient;
    }

    public async Task<IReadOnlyList<RecetaResult>> Handle(RecomendarRecetasQuery query, CancellationToken ct)
    {
        var mensajeUsuario = (query.Busqueda ?? string.Empty).Trim();
        var objetivoNutricional = (query.Objetivo ?? string.Empty).Trim();
        var restricciones = (query.Restricciones ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .ToArray();

        var todasLasRecetas = await _recetaRepository.GetAllAsync(query.HogarId, query.UsuarioId, ct);
        if (todasLasRecetas.Count == 0)
        {
            return [];
        }

        var palabrasUsuario = mensajeUsuario.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        // Modo buscador simple (1 sola palabra, sin objetivo ni restricciones): evita llamada a OpenAI
        if (palabrasUsuario.Length == 1 &&
            string.IsNullOrEmpty(objetivoNutricional) &&
            restricciones.Length == 0)
        {
            var palabraClave = NormalizarTexto(palabrasUsuario[0]);
            return todasLasRecetas
                .Where(receta => NormalizarTexto(receta.Nombre).Contains(palabraClave, StringComparison.Ordinal))
                .ToList();
        }

        var nombresEnBd = todasLasRecetas.Select(r => r.Nombre).ToArray();
        var listaRecetasTxt = string.Join("\n", nombresEnBd.Select(nombre => $"- {nombre}"));

        var filtroNutricionalTxt = objetivoNutricional switch
        {
            "alta-proteina" => "6. REGLA NUTRICIONAL CRÍTICA: Filtrá ÚNICAMENTE recetas altas en proteínas.\n",
            "bajo-calorias" => "6. REGLA NUTRICIONAL CRÍTICA: Filtrá ÚNICAMENTE recetas bajas en calorías.\n",
            "vegetariano" => "6. REGLA NUTRICIONAL CRÍTICA: Excluí recetas con carne.\n",
            _ => string.Empty
        };

        var reglasRestricciones = new List<string>();
        var restriccionesNormalizadas = restricciones
            .Select(r => r.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

        if (restriccionesNormalizadas.Contains("sin tacc") || restriccionesNormalizadas.Contains("sin gluten"))
        {
            reglasRestricciones.Add("Excluí recetas con gluten, harina de trigo, pan común, pasta común, masa común o avena no certificada.");
        }

        if (restriccionesNormalizadas.Contains("vegetariano"))
        {
            reglasRestricciones.Add("Excluí recetas con carne, pollo, pescado o mariscos.");
        }

        if (restriccionesNormalizadas.Contains("vegano"))
        {
            reglasRestricciones.Add("Excluí recetas con carne, pollo, pescado, mariscos, lácteos, huevo o miel.");
        }

        if (restriccionesNormalizadas.Contains("sin lactosa"))
        {
            reglasRestricciones.Add("Excluí recetas con leche, queso, crema, manteca, yogur, ricota o dulce de leche.");
        }

        var filtroRestriccionesTxt = reglasRestricciones.Count > 0
            ? $"7. RESTRICCIONES DEL HOGAR: {string.Join(" ", reglasRestricciones)}\n"
            : string.Empty;

        var instruccionesSistema = new StringBuilder()
            .Append("Sos el motor de recomendación de la app Nido, una app de cocina argentina. ")
            .Append("Tu único objetivo es seleccionar los nombres de las recetas que cumplan con el criterio del usuario, ")
            .Append("priorizando recetas típicas argentinas o con ingredientes accesibles en Argentina cuando haya empate.\n\n")
            .Append("REGLAS:\n")
            .Append("1. Responde ÚNICAMENTE con un objeto JSON: {\"recetas\": [{\"nombre\": \"Nombre Exacto\"}]}\n")
            .Append("2. Usa los nombres EXACTOS de la lista.\n")
            .Append("3. Si no hay coincidencias, responde: {\"recetas\": []}\n")
            .Append(filtroNutricionalTxt)
            .Append(filtroRestriccionesTxt)
            .ToString();

        var promptUsuario = $"Lista de recetas:\n{listaRecetasTxt}\n\nPedido: '{mensajeUsuario}'\n\nJSON:";

        var respuestaRaw = await _openAiClient.CompleteChatAsync(
            new OpenAiChatRequest(
                [
                    OpenAiChatMessage.System(instruccionesSistema),
                    OpenAiChatMessage.User(promptUsuario)
                ],
                Temperature: 0.1,
                JsonMode: true),
            ct);

        var nombresSugeridos = NormalizeRecommendations(respuestaRaw, nombresEnBd);
        if (nombresSugeridos.Count == 0)
        {
            return [];
        }

        var nombresNormalizados = nombresSugeridos.Select(NormalizarTexto).ToArray();
        return todasLasRecetas
            .Where(receta =>
            {
                var recetaNorm = NormalizarTexto(receta.Nombre);
                return nombresNormalizados.Any(sugerido =>
                    recetaNorm.Contains(sugerido, StringComparison.Ordinal) ||
                    sugerido.Contains(recetaNorm, StringComparison.Ordinal));
            })
            .ToList();
    }

    public static IReadOnlyList<string> NormalizeRecommendations(string raw, IEnumerable<string> allowedNames)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(raw);
        }
        catch (JsonException ex)
        {
            throw new OpenAiInvalidResponseException("La IA devolvió una recomendación inválida.", ex);
        }

        using (doc)
        {
            JsonElement recommendationsElement;
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!doc.RootElement.TryGetProperty("recetas", out recommendationsElement))
                {
                    throw new OpenAiInvalidResponseException("La IA devolvió una recomendación inválida.");
                }
            }
            else
            {
                recommendationsElement = doc.RootElement;
            }

            if (recommendationsElement.ValueKind != JsonValueKind.Array)
            {
                throw new OpenAiInvalidResponseException("La IA devolvió una recomendación inválida.");
            }

            var allowed = allowedNames.ToHashSet(StringComparer.Ordinal);
            var normalized = new List<string>();

            foreach (var recommendation in recommendationsElement.EnumerateArray())
            {
                string? name;
                if (recommendation.ValueKind == JsonValueKind.String)
                {
                    name = recommendation.GetString();
                }
                else if (recommendation.ValueKind == JsonValueKind.Object &&
                         recommendation.TryGetProperty("nombre", out var nombreElement) &&
                         nombreElement.ValueKind == JsonValueKind.String)
                {
                    name = nombreElement.GetString();
                }
                else
                {
                    throw new OpenAiInvalidResponseException("La IA devolvió una recomendación inválida.");
                }

                if (string.IsNullOrWhiteSpace(name) || !allowed.Contains(name))
                {
                    throw new OpenAiInvalidResponseException("La IA devolvió una recomendación inválida.");
                }

                normalized.Add(name);
            }

            return normalized;
        }
    }

    private static string NormalizarTexto(string texto)
    {
        return texto
            .ToLowerInvariant()
            .Trim()
            .Replace("\n", string.Empty)
            .Replace("\r", string.Empty)
            .Replace("á", "a")
            .Replace("é", "e")
            .Replace("í", "i")
            .Replace("ó", "o")
            .Replace("ú", "u");
    }
}
