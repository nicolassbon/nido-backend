namespace Nido.Api.Contracts.Recetas;

public sealed record RecetaListItemResponse(
    Guid Id,
    string Nombre,
    int? TiempoCoccionMin,
    string? Dificultad,
    string? ImagenUrl,
    decimal? Calorias,
    decimal? Proteinas,
    decimal? Carbohidratos,
    decimal? Grasas,
    IReadOnlyList<RecetaListIngredienteResponse> Ingredientes,
    IReadOnlyList<RecetaElectrodomesticoResponse> Electrodomesticos,
    int VecesCocinada,
    decimal CalificacionPromedio,
    int CalificacionTotal,
    bool TieneProductosPorVencer,
    string? FechaVencimientoMasProxima,
    int? DiasHastaVencimiento,
    IReadOnlyList<RecetaProductoPorVencerResponse> ProductosPorVencer,
    bool Guardada);

public sealed record RecetaListIngredienteResponse(
    string Nombre,
    string? ProductoNombre,
    bool EnStock,
    IReadOnlyList<string> Alergenos);
