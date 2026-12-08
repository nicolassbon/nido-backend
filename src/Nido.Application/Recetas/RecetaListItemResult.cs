namespace Nido.Application.Recetas;

/// <summary>Slim projection of a recipe for the list endpoint (no steps, description, servings or quantities).</summary>
public sealed record RecetaListItemResult(
    Guid Id,
    string Nombre,
    int? TiempoCoccionMin,
    string? Dificultad,
    string? ImagenUrl,
    decimal? Calorias,
    decimal? Proteinas,
    decimal? Carbohidratos,
    decimal? Grasas,
    IReadOnlyList<RecetaListIngredienteResult> Ingredientes,
    IReadOnlyList<RecetaElectrodomesticoResult> Electrodomesticos,
    int VecesCocinada,
    decimal CalificacionPromedio,
    int CalificacionTotal,
    bool TieneProductosPorVencer,
    string? FechaVencimientoMasProxima,
    int? DiasHastaVencimiento,
    IReadOnlyList<RecetaProductoPorVencerResult> ProductosPorVencer,
    bool Guardada);

public sealed record RecetaListIngredienteResult(
    string Nombre,
    string? ProductoNombre,
    bool EnStock,
    IReadOnlyList<string> Alergenos);
