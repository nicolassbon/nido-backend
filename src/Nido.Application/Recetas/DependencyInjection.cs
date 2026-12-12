using Microsoft.Extensions.DependencyInjection;
using Nido.Application.Recetas.UploadRecipeImage;

namespace Nido.Application.Recetas;

public static class DependencyInjection
{
    public static IServiceCollection AddRecetasModule(this IServiceCollection services)
    {
        services.AddScoped<GetRecetasHandler>();
        services.AddScoped<GetRecetasListHandler>();
        services.AddScoped<GetRecetasGuardadasHandler>();
        services.AddScoped<SaveRecetaHandler>();
        services.AddScoped<UnsaveRecetaHandler>();
        services.AddScoped<GetRecetaByIdHandler>();
        services.AddScoped<CocinarRecetaHandler>();
        services.AddScoped<UpsertResenaHandler>();
        services.AddScoped<GetResenasByRecetaHandler>();
        services.AddScoped<DeleteResenaHandler>();
        services.AddScoped<AddNotaRecetaHandler>();
        services.AddScoped<DeleteNotaRecetaHandler>();
        services.AddScoped<GetNotasByRecetaHandler>();
        services.AddScoped<UploadRecipeImageHandler>();
        services.AddScoped<AsistenteRecetasHandler>();
        services.AddScoped<RecomendarRecetasHandler>();
        return services;
    }
}
