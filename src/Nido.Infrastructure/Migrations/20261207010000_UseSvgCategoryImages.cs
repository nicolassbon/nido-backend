using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nido.Infrastructure.Persistence;

#nullable disable

namespace Nido.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(NidoDbContext))]
    [Migration("20261207010000_UseSvgCategoryImages")]
    public partial class UseSvgCategoryImages : Migration
    {
        // The category photos (categorias/*.jpg|jpeg|png) lived only in the retired DigitalOcean
        // Spaces bucket. The frontend ships SVG artwork for every category except Farmacia and
        // Galletas; those SVGs are uploaded to the image bucket under categorias/<name>.svg.
        // Categories without artwork get no key, so clients fall back instead of requesting a
        // missing file.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE categorias_producto
                SET icono = regexp_replace(icono, '\.(jpe?g|png)$', '.svg')
                WHERE icono LIKE 'categorias/%' AND nombre NOT IN ('Farmacia', 'Galletas');
                UPDATE categorias_producto SET icono = NULL WHERE nombre IN ('Farmacia', 'Galletas');
            """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE categorias_producto
                SET icono = regexp_replace(icono, '\.svg$', '.jpg')
                WHERE icono LIKE 'categorias/%.svg';
                UPDATE categorias_producto SET icono = 'categorias/azucar-endulzantes.png' WHERE nombre = 'Azúcar y Endulzantes';
                UPDATE categorias_producto SET icono = 'categorias/bebidas-alcoholicas.jpeg' WHERE nombre = 'Bebidas Alcohólicas';
                UPDATE categorias_producto SET icono = 'categorias/mascotas.jpeg' WHERE nombre = 'Mascotas';
                UPDATE categorias_producto SET icono = 'categorias/verduras.jpeg' WHERE nombre = 'Verduras';
                UPDATE categorias_producto SET icono = 'categorias/farmacia.png' WHERE nombre = 'Farmacia';
                UPDATE categorias_producto SET icono = 'categorias/galletas.jpg' WHERE nombre = 'Galletas';
            """);
        }
    }
}
