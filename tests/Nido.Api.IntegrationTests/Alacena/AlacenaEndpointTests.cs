using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nido.Api.IntegrationTests.Auth;
using Nido.Infrastructure.Persistence;
using Nido.Infrastructure.Persistence.Entities;

namespace Nido.Api.IntegrationTests.Alacena;

public sealed class AlacenaEndpointTests : IClassFixture<NidoTestWebAppFactory>
{
    private readonly HttpClient _client;
    private readonly NidoTestWebAppFactory _factory;

    public AlacenaEndpointTests(NidoTestWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task GetProductos_WhenAnonymous_Returns401()
    {
        using var anonymousClient = _factory.CreateClient();

        var response = await anonymousClient.GetAsync("/api/alacena/productos");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetCategorias_ReturnsSplitCategoriesWithoutCombinedNames()
    {
        await RegisterAndAuthenticateAsync(_client, "alacena-categorias");

        var response = await _client.GetAsync("/api/alacena/categorias");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var categorias = await response.Content.ReadFromJsonAsync<List<CategoriaBody>>();
        Assert.NotNull(categorias);

        var nombres = categorias!.Select(c => c.Nombre).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Lácteos", nombres);
        Assert.Contains("Arroz", nombres);
        Assert.Contains("Pastas", nombres);
        Assert.Contains("Verduras", nombres);
        Assert.Contains("Farmacia", nombres);
        Assert.Contains("Galletas", nombres);
        Assert.DoesNotContain("Almacén", nombres);
        Assert.DoesNotContain("Baño", nombres);
        Assert.DoesNotContain("Carnes", nombres);
        Assert.DoesNotContain("Arroces y pastas", nombres);
        Assert.DoesNotContain("Aceites y condimentos", nombres);

        var arroz = categorias!.Single(c => c.Nombre == "Arroz");
        Assert.NotNull(arroz.Icono);
        Assert.StartsWith("https://", arroz.Icono, StringComparison.Ordinal);
        Assert.EndsWith("categorias/arroz.svg", arroz.Icono, StringComparison.Ordinal);
        Assert.Equal("arroz.svg", arroz.IconoSvg);

        // No SVG artwork exists for these two: no image key, so clients never request a missing file.
        Assert.Null(categorias.Single(c => c.Nombre == "Farmacia").Icono);
        Assert.Null(categorias.Single(c => c.Nombre == "Galletas").Icono);
    }

    [Fact]
    public async Task GetUnidadesMedida_ReturnsReferenceCookingUnits()
    {
        await RegisterAndAuthenticateAsync(_client, "alacena-unidades");

        var response = await _client.GetAsync("/api/alacena/unidades-medida");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var unidades = await response.Content.ReadFromJsonAsync<List<UnidadMedidaBody>>();
        Assert.NotNull(unidades);

        var codigos = unidades!.Select(u => u.Codigo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("g", codigos);
        Assert.Contains("kg", codigos);
        Assert.Contains("ml", codigos);
        Assert.Contains("lt", codigos);
        Assert.Contains("cdita", codigos);
        Assert.Contains("cda", codigos);
        Assert.Contains("taza", codigos);
        Assert.Contains("vaso", codigos);
        Assert.Contains("pizca", codigos);
        Assert.Contains("1/2_cdita", codigos);
        Assert.Contains("1/2_cda", codigos);
        Assert.Contains("1/4_taza", codigos);
        Assert.Contains("1/2_taza", codigos);
        Assert.Contains("3/4_taza", codigos);
    }

    [Fact]
    public async Task CrudProductoStock_PreservesHttpContract()
    {
        var email = $"alacena-{Guid.NewGuid():N}@test.com";
        using var registerContent = RegisterMultipartRequest.Create("Test User", email, "Password123!", "U");
        var register = await _client.PostAsync("/api/auth/register", registerContent);
        var regBody = await register.Content.ReadFromJsonAsync<RegisterBody>();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", regBody!.AccessToken);

        var createResponse = await _client.PostAsJsonAsync("/api/alacena/productos", new
        {
            nombre = "Yerba",
            codigoBarras = "779999",
            imagen = "https://img.test/yerba.png",
            ubicacion = "Alacena",
            cantidad = 1,
            fechaVencimiento = "2026-12-01",
            estaAbierto = false,
            porcentajeConsumido = 0,
            cantidadEnvases = 3
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<StockItemBody>();
        Assert.NotNull(created);
        Assert.Equal(3, created!.CantidadEnvases);

        var getResponse = await _client.GetAsync($"/api/alacena/productos/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        var fetched = await getResponse.Content.ReadFromJsonAsync<StockItemBody>();
        Assert.NotNull(fetched);
        Assert.Equal(3, fetched!.CantidadEnvases);
        Assert.Equal(1m, fetched.CantidadCompraEstandar);
        Assert.Equal("unidad", fetched.UnidadCompraEstandar);

        var listResponse = await _client.GetAsync("/api/alacena/productos");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var list = await listResponse.Content.ReadFromJsonAsync<List<StockItemBody>>();
        Assert.NotNull(list);
        var listed = Assert.Single(list!, item => item.Id == created.Id);
        Assert.Equal(3, listed.CantidadEnvases);

        var patchResponse = await _client.PatchAsJsonAsync($"/api/alacena/productos/{created.Id}", new
        {
            nombre = "Yerba editada",
            cantidad = 2,
            ubicacion = "Heladera",
            unidadMedida = "kg",
            fechaVencimiento = "2026-12-02",
            estaAbierto = true,
            porcentajeConsumido = 25,
            cantidadEnvases = 4
        });
        Assert.Equal(HttpStatusCode.OK, patchResponse.StatusCode);
        var patched = await patchResponse.Content.ReadFromJsonAsync<StockItemBody>();
        Assert.NotNull(patched);
        Assert.Equal("Yerba editada", patched!.Nombre);
        Assert.Equal("kg", patched.UnidadMedida);
        Assert.Equal(4, patched.CantidadEnvases);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            var persisted = await db.StockHogars.SingleAsync(item => item.Id == created.Id);
            Assert.Equal(4, persisted.CantidadEnvases);
        }

        var deleteResponse = await _client.DeleteAsync($"/api/alacena/productos/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
    }

    [Fact]
    public async Task CreateProducto_WhenBarcodeMatchesExistingProduct_ReusesExistingProductAndPersistsHouseholdScopedStock()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-manual-create");
        var existingProductId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto
            {
                Id = existingProductId,
                Nombre = "Yerba catalogada",
                CodigoBarras = "779999000111",
                ImagenUrl = null
            });
            await db.SaveChangesAsync();
        }

        var createResponse = await _client.PostAsJsonAsync("/api/alacena/productos", new
        {
            nombre = "Yerba manual",
            codigoBarras = "779999000111",
            imagen = "https://img.test/yerba.png",
            ubicacion = "Alacena",
            cantidad = 1.5m,
            unidadMedida = "kg",
            fechaVencimiento = "2026-12-01",
            estaAbierto = false,
            porcentajeConsumido = 0m
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var stock = await verifyDb.StockHogars.SingleAsync(x => x.HogarId == user.HogarId);
        Assert.Equal(existingProductId, stock.ProductoId);
        Assert.Equal(1.5m, stock.CantidadActual);

        var product = await verifyDb.Productos.SingleAsync(x => x.Id == existingProductId);
        Assert.Equal("https://img.test/yerba.png", product.ImagenUrl);
        Assert.Equal(1.5m, product.CantidadCompraEstandar);
        Assert.Equal("kg", product.UnidadCompraEstandar);
    }

    [Fact]
    public async Task CreateProducto_WhenNameMatchesExistingProduct_ReusesExistingProductAndPreservesUnit()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-name-create");
        var existingProductId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto
            {
                Id = existingProductId,
                Nombre = "Harina premium"
            });
            await db.SaveChangesAsync();
        }

        var createResponse = await _client.PostAsJsonAsync("/api/alacena/productos", new
        {
            nombre = "Harina premium",
            codigoBarras = (string?)null,
            imagen = (string?)null,
            ubicacion = "Alacena",
            cantidad = 1m,
            unidadMedida = "kg",
            fechaVencimiento = (string?)null,
            estaAbierto = false,
            porcentajeConsumido = 0m
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var stock = await verifyDb.StockHogars.SingleAsync(x => x.HogarId == user.HogarId);
        Assert.Equal(existingProductId, stock.ProductoId);
        Assert.Equal("kg", stock.UnidadMedida);
        Assert.Equal(1m, stock.CantidadActual);

        var product = await verifyDb.Productos.SingleAsync(x => x.Id == existingProductId);
        Assert.Equal(1m, product.CantidadCompraEstandar);
        Assert.Equal("kg", product.UnidadCompraEstandar);
    }

    [Fact]
    public async Task CreateProducto_WhenExistingProductHasLegacyCategory_UpdatesToRequestedCategory()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-existing-category");
        var legacyCategoryId = Guid.NewGuid();
        var requestedCategoryId = Guid.NewGuid();
        var existingProductId = Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.CategoriasProductos.AddRange(
                new CategoriasProducto
                {
                    Id = legacyCategoryId,
                    Nombre = $"Categoria legacy test {suffix}",
                    IconoSvg = "carnes.svg"
                },
                new CategoriasProducto
                {
                    Id = requestedCategoryId,
                    Nombre = $"Categoria solicitada test {suffix}",
                    IconoSvg = "carnes-vacunas.svg"
                });
            db.Productos.Add(new Producto
            {
                Id = existingProductId,
                Nombre = "Carne",
                CategoriaId = legacyCategoryId
            });
            await db.SaveChangesAsync();
        }

        var createResponse = await _client.PostAsJsonAsync("/api/alacena/productos", new
        {
            nombre = "Carne",
            categoriaId = requestedCategoryId,
            codigoBarras = (string?)null,
            imagen = (string?)null,
            ubicacion = "Alacena",
            cantidad = 1m,
            unidadMedida = "kg",
            fechaVencimiento = (string?)null,
            estaAbierto = false,
            porcentajeConsumido = 0m
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var stock = await verifyDb.StockHogars.SingleAsync(x => x.HogarId == user.HogarId);
        Assert.Equal(existingProductId, stock.ProductoId);

        var product = await verifyDb.Productos.SingleAsync(x => x.Id == existingProductId);
        Assert.Equal(requestedCategoryId, product.CategoriaId);
    }

    [Fact]
    public async Task CreateProducto_WhenCategoryIsMissing_InfersCategoryFromProductName()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-infer-category");

        var createResponse = await _client.PostAsJsonAsync("/api/alacena/productos", new
        {
            nombre = "Verduras picadas",
            categoriaId = (Guid?)null,
            codigoBarras = (string?)null,
            imagen = (string?)null,
            ubicacion = "Alacena",
            cantidad = 240m,
            unidadMedida = "ml",
            fechaVencimiento = (string?)null,
            estaAbierto = false,
            porcentajeConsumido = 0m
        });

        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var stock = await verifyDb.StockHogars
            .Include(x => x.Producto)
            .ThenInclude(x => x.Categoria)
            .SingleAsync(x => x.HogarId == user.HogarId);

        Assert.Equal("Verduras", stock.Producto.Categoria?.Nombre);
        Assert.Equal("verduras.svg", stock.Producto.Categoria?.IconoSvg);
    }

    [Fact]
    public async Task GetProductos_WhenProductStoresSpacesKey_ReturnsResolvedPublicImageUrl()
    {
        var email = $"alacena-image-{Guid.NewGuid():N}@test.com";
        using var registerContent = RegisterMultipartRequest.Create("Image User", email, "Password123!", "U");
        var register = await _client.PostAsync("/api/auth/register", registerContent);
        var regBody = await register.Content.ReadFromJsonAsync<RegisterBody>();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", regBody!.AccessToken);

        var productId = Guid.NewGuid();
        var stockId = Guid.NewGuid();
        const string imageKey = "products/test-image.webp";

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto
            {
                Id = productId,
                Nombre = "Yerba con foto",
                ImagenUrl = imageKey
            });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = regBody.HogarId,
                ProductoId = productId,
                CargadoPor = regBody.UsuarioId,
                UpdatedBy = regBody.UsuarioId,
                CreatedAt = DateTime.UtcNow,
                Ubicacion = "Alacena",
                EstaAbierto = false,
                PorcentajeConsumido = 0
            });
            await db.SaveChangesAsync();
        }

        var listResponse = await _client.GetAsync("/api/alacena/productos");

        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);

        var list = await listResponse.Content.ReadFromJsonAsync<List<StockItemBody>>();
        var item = Assert.Single(list!, x => x.Id == stockId);
        Assert.NotNull(item.Imagen);
        Assert.StartsWith("https://", item.Imagen, StringComparison.Ordinal);
        Assert.EndsWith(imageKey, item.Imagen, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetProducto_WhenProductHasNutrition_ReturnsNutritionInDetailAndList()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-nutrition-detail");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var nutritionId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto
            {
                Id = productId,
                Nombre = "Yogur con nutricion"
            });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = user.HogarId,
                ProductoId = productId,
                CargadoPor = user.UsuarioId,
                UpdatedBy = user.UsuarioId,
                CantidadActual = 1m,
                UnidadMedida = "unidad",
                Ubicacion = "Heladera",
                EstaAbierto = false,
                PorcentajeConsumido = 0m
            });
            db.InfoNutricionalProductos.Add(new InfoNutricionalProducto
            {
                Id = nutritionId,
                ProductoId = productId,
                Calorias = 117m,
                Proteinas = 6.1m,
                Carbohidratos = 9.6m,
                Grasas = 6m,
                Porcion = "Porcion 200 ml",
                Base = "Por porcion",
                Detalles =
                {
                    new InfoNutricionalProductoDetalle
                    {
                        Id = Guid.NewGuid(),
                        Nombre = "Carbohidratos",
                        Valor = 9.6m,
                        Unidad = "g",
                        PorcentajeDiario = 3m,
                        Orden = 1
                    },
                    new InfoNutricionalProductoDetalle
                    {
                        Id = Guid.NewGuid(),
                        Nombre = "Proteinas",
                        Valor = 6.1m,
                        Unidad = "g",
                        PorcentajeDiario = 8m,
                        Orden = 2
                    },
                    new InfoNutricionalProductoDetalle
                    {
                        Id = Guid.NewGuid(),
                        Nombre = "Grasas",
                        Valor = 6m,
                        Unidad = "g",
                        PorcentajeDiario = 11m,
                        Orden = 3
                    }
                }
            });
            await db.SaveChangesAsync();
        }

        var detailResponse = await _client.GetAsync($"/api/alacena/productos/{stockId}");

        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        var detail = await detailResponse.Content.ReadFromJsonAsync<StockItemBody>();
        Assert.NotNull(detail?.InformacionNutricional);
        Assert.Equal("Por porcion", detail!.InformacionNutricional!.Base);
        Assert.Contains(detail.InformacionNutricional.Items, item => item.Nombre == "Carbohidratos" && item.Valor == 9.6m);
        Assert.Contains(detail.InformacionNutricional.Items, item => item.Nombre == "Proteinas" && item.Valor == 6.1m);

        var listResponse = await _client.GetAsync("/api/alacena/productos");

        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var list = await listResponse.Content.ReadFromJsonAsync<List<StockItemBody>>();
        var listed = Assert.Single(list!, item => item.Id == stockId);
        Assert.NotNull(listed.InformacionNutricional);
        Assert.Contains(listed.InformacionNutricional!.Items, item => item.Nombre == "Grasas" && item.Valor == 6m);
    }

    [Fact]
    public async Task CreateProducto_WhenDateIsInvalid_ReturnsBadRequest()
    {
        await RegisterAndAuthenticateAsync(_client, "alacena-invalid-date");

        var response = await _client.PostAsJsonAsync("/api/alacena/productos", new
        {
            nombre = "Yerba",
            codigoBarras = "779999",
            ubicacion = "Alacena",
            cantidad = 1,
            fechaVencimiento = "31/12/2026",
            estaAbierto = false,
            porcentajeConsumido = 0
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(400, problem!.Status);
        Assert.Equal("INVALID_STOCK_ITEM_DATE", problem.Title);
    }

    [Fact]
    public async Task GetProducto_WhenStockBelongsToAnotherHousehold_ReturnsNotFound()
    {
        var owner = await RegisterAndAuthenticateAsync(_client, "alacena-get-owner");
        using var outsiderClient = _factory.CreateClient();
        _ = await RegisterAndAuthenticateAsync(outsiderClient, "alacena-get-outsider");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto { Id = productId, Nombre = "Queso" });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = owner.HogarId,
                ProductoId = productId,
                CargadoPor = owner.UsuarioId,
                UpdatedBy = owner.UsuarioId,
                CantidadActual = 1m,
                UnidadMedida = "kg",
                Ubicacion = "Heladera",
                EstaAbierto = false,
                PorcentajeConsumido = 0m
            });
            await db.SaveChangesAsync();
        }

        var response = await outsiderClient.GetAsync($"/api/alacena/productos/{stockId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task UpdateProducto_WhenDateIsInvalid_ReturnsBadRequest()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-update-invalid-date");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto { Id = productId, Nombre = "Manteca" });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = user.HogarId,
                ProductoId = productId,
                CargadoPor = user.UsuarioId,
                UpdatedBy = user.UsuarioId,
                CantidadActual = 1m,
                UnidadMedida = "kg",
                Ubicacion = "Heladera",
                EstaAbierto = false,
                PorcentajeConsumido = 0m
            });
            await db.SaveChangesAsync();
        }

        var response = await _client.PatchAsJsonAsync($"/api/alacena/productos/{stockId}", new
        {
            nombre = "Manteca",
            cantidad = 1m,
            ubicacion = "Heladera",
            unidadMedida = "kg",
            fechaVencimiento = "31/12/2026",
            estaAbierto = false,
            porcentajeConsumido = 0m
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetailsBody>();
        Assert.NotNull(problem);
        Assert.Equal(400, problem!.Status);
        Assert.Equal("INVALID_STOCK_ITEM_DATE", problem.Title);
    }

    [Fact]
    public async Task UpdateProducto_WhenStockBelongsToAnotherHousehold_ReturnsNotFoundAndDoesNotModifyTarget()
    {
        var owner = await RegisterAndAuthenticateAsync(_client, "alacena-update-owner");
        using var outsiderClient = _factory.CreateClient();
        _ = await RegisterAndAuthenticateAsync(outsiderClient, "alacena-update-outsider");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto { Id = productId, Nombre = "Leche" });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = owner.HogarId,
                ProductoId = productId,
                CargadoPor = owner.UsuarioId,
                UpdatedBy = owner.UsuarioId,
                CantidadActual = 1m,
                UnidadMedida = "lt",
                Ubicacion = "Heladera",
                EstaAbierto = false,
                PorcentajeConsumido = 0m
            });
            await db.SaveChangesAsync();
        }

        var response = await outsiderClient.PatchAsJsonAsync($"/api/alacena/productos/{stockId}", new
        {
            nombre = "Leche editada",
            cantidad = 5m,
            ubicacion = "Freezer",
            unidadMedida = "lt",
            estaAbierto = true,
            porcentajeConsumido = 20m
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var stock = await verifyDb.StockHogars.SingleAsync(x => x.Id == stockId);
        Assert.Equal(owner.HogarId, stock.HogarId);
        Assert.Equal(1m, stock.CantidadActual);
        Assert.Equal("Heladera", stock.Ubicacion);
        Assert.False(stock.EstaAbierto);
    }

    [Fact]
    public async Task DeleteProducto_WhenStockBelongsToAnotherHousehold_ReturnsNotFoundAndDoesNotRemoveTarget()
    {
        var owner = await RegisterAndAuthenticateAsync(_client, "alacena-delete-owner");
        using var outsiderClient = _factory.CreateClient();
        _ = await RegisterAndAuthenticateAsync(outsiderClient, "alacena-delete-outsider");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto { Id = productId, Nombre = "Pan" });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = owner.HogarId,
                ProductoId = productId,
                CargadoPor = owner.UsuarioId,
                UpdatedBy = owner.UsuarioId,
                CantidadActual = 1m,
                UnidadMedida = "unidad",
                Ubicacion = "Alacena",
                EstaAbierto = false,
                PorcentajeConsumido = 0m
            });
            await db.SaveChangesAsync();
        }

        var response = await outsiderClient.DeleteAsync($"/api/alacena/productos/{stockId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        Assert.True(await verifyDb.StockHogars.AnyAsync(x => x.Id == stockId && x.HogarId == owner.HogarId));
    }

    [Fact]
    public async Task DeleteProducto_WhenOwnStockDeleted_RegistersConsumoWithExpectedPayload()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-delete-consumo");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto { Id = productId, Nombre = "Fideos" });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = user.HogarId,
                ProductoId = productId,
                CargadoPor = user.UsuarioId,
                UpdatedBy = user.UsuarioId,
                CantidadActual = 3m,
                UnidadMedida = "paquetes",
                Ubicacion = "Alacena",
                EstaAbierto = false,
                PorcentajeConsumido = 0m,
                FechaVencimiento = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2))
            });
            await db.SaveChangesAsync();
        }

        var response = await _client.DeleteAsync($"/api/alacena/productos/{stockId}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        Assert.False(await verifyDb.StockHogars.AnyAsync(x => x.Id == stockId && x.HogarId == user.HogarId));

        var consumo = await verifyDb.ConsumosProducto.SingleAsync(x =>
            x.HogarId == user.HogarId &&
            x.ProductoId == productId &&
            x.ProductoNombre == "Fideos");

        Assert.Equal(3m, consumo.Cantidad);
        Assert.Equal("paquetes", consumo.UnidadMedida);
        Assert.Equal("Consumido", consumo.Motivo);
        Assert.Equal(user.UsuarioId, consumo.UsuarioId);
    }

    [Theory]
    [InlineData("consumido", "Consumido")]
    [InlineData("descartado", "Descartado")]
    [InlineData("vencido", "Vencido")]
    [InlineData("terminado", "Consumido")]
    public async Task DeleteProducto_WhenMotivoIsProvided_RegistersMappedConsumoMotivo(string motivo, string expected)
    {
        var user = await RegisterAndAuthenticateAsync(_client, $"alacena-delete-{motivo}");
        var stockId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Productos.Add(new Producto { Id = productId, Nombre = $"Producto {motivo}" });
            db.StockHogars.Add(new StockHogar
            {
                Id = stockId,
                HogarId = user.HogarId,
                ProductoId = productId,
                CargadoPor = user.UsuarioId,
                UpdatedBy = user.UsuarioId,
                CantidadActual = 2m,
                UnidadMedida = "unidad",
                Ubicacion = "Alacena",
                EstaAbierto = false,
                PorcentajeConsumido = 0m,
                FechaVencimiento = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10))
            });
            await db.SaveChangesAsync();
        }

        var response = await _client.DeleteAsync($"/api/alacena/productos/{stockId}?motivo={motivo}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        using var verifyScope = _factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<NidoDbContext>();
        var consumo = await verifyDb.ConsumosProducto.SingleAsync(x =>
            x.HogarId == user.HogarId &&
            x.ProductoId == productId);

        Assert.Equal(expected, consumo.Motivo);
    }

    [Fact]
    public async Task DeleteProducto_WhenMotivoIsInvalid_ReturnsBadRequest()
    {
        await RegisterAndAuthenticateAsync(_client, "alacena-delete-invalid-motivo");

        var response = await _client.DeleteAsync($"/api/alacena/productos/{Guid.NewGuid()}?motivo=invalido");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetMovimientos_ReturnsHouseholdMovementsWithFilters()
    {
        var user = await RegisterAndAuthenticateAsync(_client, "alacena-movimientos");
        var otherHogarId = Guid.NewGuid();
        var arrozId = Guid.NewGuid();
        var lecheId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NidoDbContext>();
            db.Hogares.Add(new Hogare
            {
                Id = otherHogarId,
                Nombre = "Otro hogar",
                CreatedAt = DateTime.UtcNow,
                ModoAhorro = false
            });
            db.Productos.AddRange(
                new Producto
                {
                    Id = arrozId,
                    Nombre = "Arroz"
                },
                new Producto
                {
                    Id = lecheId,
                    Nombre = "Leche"
                });
            db.ConsumosProducto.AddRange(
                new ConsumoProducto
                {
                    Id = Guid.NewGuid(),
                    HogarId = user.HogarId,
                    ProductoId = arrozId,
                    ProductoNombre = "Arroz",
                    Cantidad = 1m,
                    UnidadMedida = "kg",
                    Motivo = "Consumido",
                    FechaConsumo = DateTime.UtcNow.AddDays(-1),
                    UsuarioId = user.UsuarioId
                },
                new ConsumoProducto
                {
                    Id = Guid.NewGuid(),
                    HogarId = user.HogarId,
                    ProductoId = lecheId,
                    ProductoNombre = "Leche",
                    Cantidad = 2m,
                    UnidadMedida = "lt",
                    Motivo = "Descartado",
                    FechaConsumo = DateTime.UtcNow.AddDays(-2),
                    UsuarioId = user.UsuarioId
                },
                new ConsumoProducto
                {
                    Id = Guid.NewGuid(),
                    HogarId = otherHogarId,
                    ProductoId = null,
                    ProductoNombre = "Otro hogar",
                    Cantidad = 1m,
                    UnidadMedida = "unidad",
                    Motivo = "Consumido",
                    FechaConsumo = DateTime.UtcNow,
                    UsuarioId = null
                });
            await db.SaveChangesAsync();
        }

        var response = await _client.GetAsync("/api/alacena/movimientos?motivo=descartado&q=lech&limit=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var movimientos = await response.Content.ReadFromJsonAsync<List<StockMovementBody>>();
        var movimiento = Assert.Single(movimientos!);
        Assert.Equal(lecheId, movimiento.ProductoId);
        Assert.Equal("Leche", movimiento.ProductoNombre);
        Assert.Equal(2m, movimiento.Cantidad);
        Assert.Equal("lt", movimiento.UnidadMedida);
        Assert.Equal("Descartado", movimiento.Motivo);
        Assert.Equal(user.UsuarioId, movimiento.UsuarioId);
    }

    private async Task<AuthenticatedUser> RegisterAndAuthenticateAsync(HttpClient client, string prefix)
    {
        var email = $"{prefix}-{Guid.NewGuid():N}@test.com";
        using var registerContent = RegisterMultipartRequest.Create("Test User", email, "Password123!", "U");
        var register = await client.PostAsync("/api/auth/register", registerContent);
        var body = await register.Content.ReadFromJsonAsync<RegisterBody>();
        Assert.NotNull(body);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body!.AccessToken);

        return new AuthenticatedUser(body.UsuarioId, body.HogarId, body.AccessToken);
    }

    private sealed record RegisterBody(Guid UsuarioId, Guid HogarId, string AccessToken);
    private sealed record AuthenticatedUser(Guid UsuarioId, Guid HogarId, string AccessToken);
    private sealed record ProblemDetailsBody(int Status, string? Title, string? Detail);
    private sealed record CategoriaBody(Guid Id, string Nombre, int? TtlDias, string? IconoSvg, string? Icono);
    private sealed record UnidadMedidaBody(Guid Id, string Codigo, string Nombre);
    private sealed record StockItemBody(
        Guid Id,
        Guid ProductoId,
        string Nombre,
        string? Imagen,
        string? CodigoBarras,
        string Ubicacion,
        decimal Cantidad,
        string? UnidadMedida,
        string? FechaVencimiento,
        bool EstaAbierto,
        decimal PorcentajeConsumido,
        int CantidadEnvases,
        decimal? CantidadCompraEstandar,
        string? UnidadCompraEstandar,
        NutritionInfoBody? InformacionNutricional = null);
    private sealed record NutritionInfoBody(
        decimal? Calorias,
        decimal? Proteinas,
        decimal? Carbohidratos,
        decimal? Grasas,
        string? Porcion,
        string? Base,
        IReadOnlyList<NutritionInfoItemBody> Items);
    private sealed record NutritionInfoItemBody(
        string Nombre,
        decimal? Valor,
        string? Unidad,
        decimal? PorcentajeDiario,
        int Orden);
    private sealed record StockMovementBody(Guid Id, Guid? ProductoId, string ProductoNombre, decimal Cantidad, string? UnidadMedida, string Motivo, DateTime FechaConsumo, Guid? UsuarioId);
}
